using System.Formats.Tar;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OoWinConfig.Models;

namespace OoWinConfig.Services;

public sealed class RemoteCollectionService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CollectTimeout = TimeSpan.FromMinutes(5);

    private readonly ISshRunner _ssh;
    private readonly string _remoteBackupsDirectory;

    public RemoteCollectionService(string dataDirectory, ISshRunner ssh)
    {
        _ssh = ssh;
        // Inside data/backups so release packaging and updates already treat it as user data.
        _remoteBackupsDirectory = Path.Combine(dataDirectory, "backups", "_remote");
    }

    public static IReadOnlyList<RemoteProfile> LoadProfiles(string directory)
    {
        if (!Directory.Exists(directory)) return [];
        return Directory.EnumerateFiles(directory, "*.json")
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(path => JsonSerializer.Deserialize<RemoteProfile>(File.ReadAllText(path), JsonOptions)
                ?? throw new InvalidDataException($"Remote profile is empty: {path}"))
            .ToList();
    }

    /// <summary>First usable alias of a Host line; wildcard and negated patterns are not connectable.</summary>
    public static string? ConnectableAlias(string hostLine) => hostLine
        .Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
        .Select(alias => alias.Trim('"'))
        .FirstOrDefault(alias => alias.Length > 0 && alias[0] != '-' && alias.IndexOfAny(['*', '?', '!', '#']) < 0);

    public async Task<RemoteHost> ConnectAsync(SshTarget target)
    {
        var uname = await _ssh.RunAsync(target, "uname -s", null, ConnectTimeout);
        // 255 is ssh itself failing; anything else came from the remote shell.
        if (uname.ExitCode == 255) throw new IOException(DescribeFailure(target, uname));

        var system = Text(uname.Output).Trim();
        if (uname.ExitCode == 0 && system == "Linux")
        {
            var report = await RunScriptAsync(target, [], collect: false);
            var meta = ParseReport(Text(report)).Where(line => line.Kind == "meta").ToDictionary(line => line.Name, line => line.Value);
            var hostName = meta.GetValueOrDefault("hostname", target.Alias);
            return new RemoteHost(RemoteOs.Linux, meta.GetValueOrDefault("os", "Linux"), hostName);
        }

        if (system.StartsWith("MINGW", StringComparison.Ordinal) || system.StartsWith("MSYS", StringComparison.Ordinal) || system.StartsWith("CYGWIN", StringComparison.Ordinal))
        {
            return new RemoteHost(RemoteOs.Windows, "Windows", target.Alias);
        }

        // cmd and PowerShell have no uname; "cmd /c ver" works under both.
        var ver = await _ssh.RunAsync(target, "cmd /c ver", null, ConnectTimeout);
        if (ver.ExitCode == 255) throw new IOException(DescribeFailure(target, ver));
        var version = Text(ver.Output).Trim();
        if (ver.ExitCode == 0 && version.Contains("Windows", StringComparison.OrdinalIgnoreCase))
        {
            return new RemoteHost(RemoteOs.Windows, version, target.Alias);
        }

        throw new IOException($"Unsupported remote system{(system.Length > 0 ? $": {system}" : "")}. Only Linux and Windows are recognised.");
    }

    public async Task<IReadOnlyDictionary<RemoteConfigItem, RemoteItemState>> ProbeAsync(SshTarget target, IEnumerable<RemoteProfile> profiles)
    {
        var items = profiles.SelectMany(profile => profile.ConfigItems).ToList();
        var report = ParseReport(Text(await RunScriptAsync(target, items, collect: false)));
        return items.Select((item, index) =>
        {
            var lines = report.Where(line => line.Index == index && line.Kind != "meta").ToList();
            var files = lines.Where(line => line.Kind == "file").ToList();
            return (item, state: new RemoteItemState(files.Count, files.Sum(line => long.TryParse(line.Value, out var size) ? size : 0), Notes(item, lines)));
        }).ToDictionary(pair => pair.item, pair => pair.state);
    }

    /// <summary>Snapshots of one profile collected from any host, newest first.</summary>
    public IReadOnlyList<RemoteSnapshot> LoadSnapshots(string profileId)
    {
        if (!Directory.Exists(_remoteBackupsDirectory)) return [];
        return Directory.EnumerateDirectories(_remoteBackupsDirectory)
            .Select(host => Path.Combine(host, SafeName(profileId)))
            .Where(Directory.Exists)
            .SelectMany(directory => Directory.EnumerateFiles(directory, "manifest.json", SearchOption.AllDirectories))
            .Select(path => new RemoteSnapshot(path, JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(path), JsonOptions)
                ?? throw new InvalidDataException($"Snapshot manifest is empty: {path}")))
            .OrderByDescending(snapshot => snapshot.Manifest.CreatedAtUtc)
            .ToList();
    }

    public async Task<IReadOnlyList<CollectedSnapshot>> CollectAsync(SshTarget target, RemoteHost host, IReadOnlyList<RemoteSelection> selections, string comment = "")
    {
        var items = selections.SelectMany(selection => selection.Items).ToList();
        var archive = await RunScriptAsync(target, items, collect: true);
        return await Task.Run(() => Save(target.Alias, host, selections, items, archive, comment));
    }

    private IReadOnlyList<CollectedSnapshot> Save(string alias, RemoteHost host, IReadOnlyList<RemoteSelection> selections,
        IReadOnlyList<RemoteConfigItem> items, byte[] archive, string comment)
    {
        var report = new List<ReportLine>();
        var contents = new Dictionary<(int Index, string Name), (byte[] Bytes, DateTime LastWriteTimeUtc, string UnixMode)>();
        using (var reader = new TarReader(new MemoryStream(archive)))
        {
            while (reader.GetNextEntry() is { } entry)
            {
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)) continue;
                using var buffer = new MemoryStream();
                entry.DataStream?.CopyTo(buffer);
                if (entry.Name == "report")
                {
                    report = ParseReport(Text(buffer.ToArray()));
                    continue;
                }

                var parts = entry.Name.Split('/', 3);
                if (parts.Length == 3 && parts[0] == "files" && int.TryParse(parts[1], out var index) && index >= 0 && index < items.Count)
                {
                    contents[(index, parts[2])] = (buffer.ToArray(), entry.ModificationTime.UtcDateTime, Convert.ToString((int)entry.Mode & 0x1FF, 8));
                }
            }
        }

        var createdAtUtc = DateTime.UtcNow;
        var stamp = createdAtUtc.ToLocalTime().ToString("yyyyMMdd-HHmmss");
        var results = new List<CollectedSnapshot>();
        var firstIndex = 0;
        foreach (var selection in selections)
        {
            var indexes = Enumerable.Range(firstIndex, selection.Items.Count).ToList();
            firstIndex += selection.Items.Count;

            var notes = indexes.SelectMany(index => Notes(items[index], report.Where(line => line.Index == index && line.Kind != "meta"))).ToList();
            var files = contents.Where(pair => indexes.Contains(pair.Key.Index))
                .OrderBy(pair => pair.Key.Index).ThenBy(pair => pair.Key.Name, StringComparer.Ordinal).ToList();
            if (files.Count == 0)
            {
                results.Add(new CollectedSnapshot(selection.Profile.Name, string.Empty, 0, notes));
                continue;
            }

            var profileDirectory = Path.Combine(_remoteBackupsDirectory, SafeName(alias), SafeName(selection.Profile.Id));
            var snapshotId = stamp;
            for (var suffix = 1; Directory.Exists(Path.Combine(profileDirectory, snapshotId)); suffix++)
            {
                snapshotId = $"{stamp}-{suffix}";
            }

            var directory = Path.Combine(profileDirectory, snapshotId);
            Directory.CreateDirectory(directory);
            var manifest = new BackupManifest
            {
                SnapshotId = snapshotId,
                SoftwareId = selection.Profile.Id,
                ProfileName = selection.Profile.Name,
                Category = "remote",
                Label = $"{alias}-{snapshotId}",
                Comment = comment,
                CreatedAtUtc = createdAtUtc,
                HostAlias = alias,
                RemoteOs = host.Description
            };

            // Linux names that differ only by case would overwrite each other on Windows.
            var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ((index, name), content) in files)
            {
                var item = items[index];
                var relative = item.Kind == "directory" ? $"{item.BackupPath}/{name}" : item.BackupPath;
                var display = item.Kind == "command" ? item.Source : item.Kind == "directory" ? $"~/{item.Source}/{name}" : $"~/{item.Source}";
                if (!IsSafeRelativePath(relative) || !written.Add(relative))
                {
                    notes.Add($"Skipped (name not usable on Windows): {display}");
                    continue;
                }

                try
                {
                    var path = Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllBytes(path, content.Bytes);
                    File.SetLastWriteTimeUtc(path, content.LastWriteTimeUtc);
                    manifest.Files.Add(new BackupFileEntry
                    {
                        ConfigItemId = item.Id,
                        SourcePath = item.Kind == "command" ? $"{alias}: {item.Source}" : $"{alias}:{display}",
                        BackupPath = relative,
                        Size = content.Bytes.Length,
                        LastWriteTimeUtc = content.LastWriteTimeUtc,
                        Sha256 = Convert.ToHexString(SHA256.HashData(content.Bytes)),
                        UnixMode = item.Kind == "command" ? null : content.UnixMode
                    });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Includes files that antivirus software refuses to let through.
                    notes.Add($"Could not save {display}: {ex.Message}");
                }
            }

            var links = indexes.Where(index => items[index].Kind == "directory")
                .SelectMany(index => report.Where(line => line.Index == index && line.Kind == "link")
                    .Select(line => new BackupLinkEntry { ConfigItemId = items[index].Id, BackupPath = $"{items[index].BackupPath}/{line.Name}", Target = line.Value }))
                .ToList();
            manifest.Links = links.Count > 0 ? links : null;
            manifest.FileCount = manifest.Files.Count;
            manifest.TotalSize = manifest.Files.Sum(file => file.Size);
            File.WriteAllText(Path.Combine(directory, "manifest.json"), JsonSerializer.Serialize(manifest, JsonOptions));
            // Same shape as a local backup comment: the machine name first.
            new SnapshotCommentService().Save(directory, string.Join(Environment.NewLine,
                new[] { host.HostName, $"SSH host: {alias}", host.Description, comment }.Where(line => line.Length > 0)));
            if (notes.Count > 0)
            {
                File.WriteAllLines(Path.Combine(directory, "collection-notes.txt"), notes);
            }

            results.Add(new CollectedSnapshot(selection.Profile.Name, directory, manifest.FileCount, notes));
        }

        return results;
    }

    private async Task<byte[]> RunScriptAsync(SshTarget target, IReadOnlyList<RemoteConfigItem> items, bool collect)
    {
        var result = await _ssh.RunAsync(target, "sh -s", Encoding.UTF8.GetBytes(RemoteScript.Build(items, collect)), collect ? CollectTimeout : ConnectTimeout);
        if (result.ExitCode != 0) throw new IOException(DescribeFailure(target, result));

        // Skip anything a remote shell startup file printed before the script ran.
        var marker = Encoding.ASCII.GetBytes(RemoteScript.Marker);
        var start = result.Output.AsSpan().IndexOf(marker);
        if (start < 0) throw new IOException("The remote host returned an unexpected response.");
        return result.Output[(start + marker.Length)..];
    }

    internal static string DescribeFailure(SshTarget target, SshResult result)
    {
        var error = result.Error.Trim();
        if (error.Contains("Host key verification failed", StringComparison.OrdinalIgnoreCase))
            return $"The host key for '{target.Alias}' is not trusted or has changed. Run 'ssh {target.Alias}' in a terminal to check it first.";
        if (error.Contains("Permission denied (", StringComparison.OrdinalIgnoreCase))
            return $"SSH authentication failed for '{target.Alias}'. Only key or ssh-agent login is supported, not password prompts.";
        var lastLines = string.Join(Environment.NewLine, error.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(3));
        return lastLines.Length > 0 ? lastLines : $"ssh exited with code {result.ExitCode}.";
    }

    private static IReadOnlyList<string> Notes(RemoteConfigItem item, IEnumerable<ReportLine> lines) => lines
        .Where(line => line.Kind is "link" or "large" or "error")
        .Select(line =>
        {
            var path = item.Kind == "command" ? item.Source : line.Name == "_file" ? $"~/{item.Source}" : $"~/{item.Source}/{line.Name}";
            return line.Kind switch
            {
                "link" => $"Symlink recorded, not followed: {path} -> {line.Value}",
                "large" => $"Skipped, larger than {RemoteScript.MaximumFileBytes / (1024 * 1024)} MB: {path}",
                _ => $"Error: {path}: {line.Value}"
            };
        })
        .ToList();

    private static List<ReportLine> ParseReport(string report) => report
        .Split('\n', StringSplitOptions.RemoveEmptyEntries)
        .Select(line => line.Split('\t', 4))
        .Where(parts => parts.Length == 4 && int.TryParse(parts[1], out _))
        .Select(parts => new ReportLine(parts[0], int.Parse(parts[1]), parts[2], parts[3]))
        .ToList();

    private static bool IsSafeRelativePath(string path) => path.Split('/').All(segment =>
        segment.Length > 0
        && segment is not "." and not ".."
        && segment.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && !segment.EndsWith('.') && !segment.EndsWith(' ')
        && !IsDeviceName(segment));

    private static bool IsDeviceName(string segment)
    {
        var stem = segment.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL"
            || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3]));
    }

    private static string SafeName(string name)
    {
        var safe = string.Concat(name.Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character)).Trim(' ', '.');
        return safe.Length == 0 ? "_" : safe;
    }

    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    private sealed record ReportLine(string Kind, int Index, string Name, string Value);
}
