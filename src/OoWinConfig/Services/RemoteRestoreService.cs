using System.Formats.Tar;
using System.IO;
using System.Text;
using System.Text.Json;
using OoWinConfig.Models;

namespace OoWinConfig.Services;

/// <summary>
/// Writes a collected snapshot back to a Linux host. It adds and overwrites; it never deletes files that
/// exist only on the host (such as plugins that were not collected). The same script previews and applies.
/// </summary>
public sealed class RemoteRestoreService
{
    // The archive arrives on stdin, so the script has to be inside it. No single quotes in here.
    private const string Bootstrap =
        "sh -c 'd=$(mktemp -d) || exit 1; trap \"rm -rf \\\"$d\\\"\" EXIT; tar -xf - -C \"$d\" || exit 1; sh \"$d/restore.sh\" \"$d\"'";

    private const string Prelude = """
        set -u
        stage=$1
        files=$stage/files
        cd "$HOME" || exit 1

        # Settings tools need the session bus of the logged-in user.
        if [ -z "${DBUS_SESSION_BUS_ADDRESS:-}" ] && [ -S "/run/user/$(id -u)/bus" ]; then
          export DBUS_SESSION_BUS_ADDRESS="unix:path=/run/user/$(id -u)/bus"
        fi

        say() { printf '%s\t%s\t%s\n' "$1" "$2" "${3:-}"; }

        # number, destination, octal mode or empty
        put_file() {
          if [ -d "$2" ]; then say error "$1" "a directory is in the way"; return; fi
          state=new
          if [ -e "$2" ]; then
            if cmp -s "$files/$1" "$2"; then say unchanged "$1"; return; fi
            state=changed
          fi
          if [ "$APPLY" = 1 ]; then
            mode=$3
            if [ -z "$mode" ] && [ "$state" = new ]; then
              case "$(head -c 4 "$files/$1" | tr -d '\0')" in '#!'*|?ELF) mode=755 ;; *) mode=644 ;; esac
            fi
            parent=$(dirname -- "$2")
            if ! failure=$( { mkdir -p -- "$parent" && cp -- "$files/$1" "$2"; } 2>&1 ); then say error "$1" "$failure"; return; fi
            if [ -n "$mode" ]; then chmod "$mode" "$2" 2>/dev/null; fi
          fi
          say "$state" "$1"
        }

        # number, destination, target
        put_link() {
          if [ -L "$2" ] && [ "$(readlink "$2")" = "$3" ]; then say unchanged "$1"; return; fi
          if [ -e "$2" ] || [ -L "$2" ]; then say kept "$1" "something else already exists there"; return; fi
          if [ "$APPLY" = 1 ]; then
            parent=$(dirname -- "$2")
            if ! failure=$( { mkdir -p -- "$parent" && ln -s -- "$3" "$2"; } 2>&1 ); then say error "$1" "$failure"; return; fi
          fi
          say new "$1"
        }

        # number, command that reads the current value, command that applies stdin
        put_command() {
          sh -c "$2" > "$stage/current" 2>/dev/null < /dev/null
          if cmp -s "$files/$1" "$stage/current"; then say unchanged "$1"; return; fi
          state=changed
          [ -s "$stage/current" ] || state=new
          if [ "$APPLY" = 1 ]; then
            # Output goes to a file, never a pipe: services started on a temporary bus outlive the
            # command and would otherwise hold the SSH connection open.
            if [ -n "${DBUS_SESSION_BUS_ADDRESS:-}" ]; then
              sh -c "$3" < "$files/$1" > "$stage/log" 2>&1
            else
              GIO_USE_VFS=local dbus-run-session -- sh -c "$3" < "$files/$1" > "$stage/log" 2>&1
            fi || { say error "$1" "$(tail -n 1 "$stage/log")"; return; }
          fi
          say "$state" "$1"
        }

        printf 'OOWC1\n'
        """;

    private readonly ISshRunner _ssh;

    public RemoteRestoreService(ISshRunner ssh) => _ssh = ssh;

    /// <param name="apply">False only reports what a restore would do.</param>
    public async Task<IReadOnlyList<RestoreChange>> RunAsync(SshTarget target, RemoteProfile profile, RemoteSnapshot snapshot,
        IReadOnlyCollection<string> itemIds, bool apply)
    {
        var (archive, planned) = await Task.Run(() => BuildArchive(profile, snapshot, itemIds, apply));
        if (planned.Count == 0) return [];

        var result = await _ssh.RunAsync(target, Bootstrap, archive, TimeSpan.FromMinutes(5));
        if (result.ExitCode != 0) throw new IOException(RemoteCollectionService.DescribeFailure(target, result));
        var output = Encoding.UTF8.GetString(result.Output);
        var start = output.IndexOf(RemoteScript.Marker, StringComparison.Ordinal);
        if (start < 0) throw new IOException("The remote host returned an unexpected response.");

        var states = output[(start + RemoteScript.Marker.Length)..]
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\t', 3))
            .Where(parts => parts.Length == 3 && int.TryParse(parts[1], out _) && Enum.TryParse<RestoreState>(parts[0], true, out _))
            .ToDictionary(parts => int.Parse(parts[1]), parts => (State: Enum.Parse<RestoreState>(parts[0], true), Message: parts[2]));

        return planned.Select((change, number) => states.TryGetValue(number, out var state)
            ? change with { State = state.State, Message = state.Message.Length > 0 ? state.Message : null }
            : change with { State = RestoreState.Error, Message = "No result from the host." }).ToList();
    }

    private static (byte[] Archive, List<RestoreChange> Planned) BuildArchive(RemoteProfile profile, RemoteSnapshot snapshot,
        IReadOnlyCollection<string> itemIds, bool apply)
    {
        var root = Path.GetFullPath(Path.GetDirectoryName(snapshot.ManifestPath)!);
        var items = profile.ConfigItems.Where(item => itemIds.Contains(item.Id)).ToDictionary(item => item.Id);
        var script = new StringBuilder("APPLY=").Append(apply ? '1' : '0').Append('\n').Append(Prelude).Append('\n');
        var planned = new List<RestoreChange>();
        var payloads = new List<byte[]>();

        void Plan(RemoteConfigItem item, string backupPath, string destination, byte[] payload, string line)
        {
            script.Append(line).Append('\n');
            planned.Add(new RestoreChange(item.Id, backupPath, destination, RestoreState.Error));
            payloads.Add(payload);
        }

        foreach (var file in snapshot.Manifest.Files)
        {
            if (!items.TryGetValue(file.ConfigItemId, out var item)) continue;
            var path = Path.GetFullPath(Path.Combine(root, file.BackupPath));
            if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Snapshot file path is outside its directory.");
            var number = planned.Count;
            if (item.Kind == "command")
            {
                if (item.RestoreCommand is null) continue;
                Plan(item, file.BackupPath, item.Name, File.ReadAllBytes(path),
                    $"put_command {number} {RemoteScript.Quote(item.Source)} {RemoteScript.Quote(item.RestoreCommand)}");
                continue;
            }

            var destination = Destination(item, file.BackupPath);
            var mode = file.UnixMode is { Length: 3 } value && value.All(digit => digit is >= '0' and <= '7') ? value : "";
            Plan(item, file.BackupPath, "~/" + destination, File.ReadAllBytes(path),
                $"put_file {number} {RemoteScript.Quote(destination)} {RemoteScript.Quote(mode)}");
        }

        foreach (var link in snapshot.Manifest.Links ?? [])
        {
            if (!items.TryGetValue(link.ConfigItemId, out var item)) continue;
            var destination = Destination(item, link.BackupPath);
            Plan(item, link.BackupPath, "~/" + destination, [],
                $"put_link {planned.Count} {RemoteScript.Quote(destination)} {RemoteScript.Quote(link.Target)}");
        }

        using var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, TarEntryFormat.Gnu, leaveOpen: true))
        {
            void Add(string name, byte[] content) => writer.WriteEntry(new GnuTarEntry(TarEntryType.RegularFile, name)
            {
                DataStream = new MemoryStream(content)
            });

            Add("restore.sh", Encoding.UTF8.GetBytes(script.ToString().Replace("\r\n", "\n")));
            for (var number = 0; number < payloads.Count; number++) Add($"files/{number}", payloads[number]);
        }

        return (stream.ToArray(), planned);
    }

    /// <summary>The destination comes from the profile; the snapshot only names files inside a directory item.</summary>
    private static string Destination(RemoteConfigItem item, string backupPath)
    {
        var isDirectory = item.Kind == "directory";
        if (!isDirectory && backupPath == item.BackupPath) return item.Source;
        var prefix = item.BackupPath + "/";
        if (isDirectory && backupPath.StartsWith(prefix, StringComparison.Ordinal))
        {
            var relative = backupPath[prefix.Length..];
            if (relative.Split('/').All(segment => segment.Length > 0 && segment is not "." and not "..") && !relative.Any(char.IsControl))
                return $"{item.Source}/{relative}";
        }

        throw new InvalidDataException($"Snapshot entry does not belong to '{item.Name}': {backupPath}");
    }
}
