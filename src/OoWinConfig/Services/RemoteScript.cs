using System.Text;
using OoWinConfig.Models;

namespace OoWinConfig.Services;

/// <summary>
/// Builds the POSIX sh script sent to a Linux host. It only reads user files; collected copies go to a
/// private temporary directory that is removed on exit. Output is a marker line followed by either the
/// report (probe) or a tar of the report and the files (collect). Items are identified by their index.
/// </summary>
public static class RemoteScript
{
    public const string Marker = "OOWC1\n";
    public const int MaximumFileBytes = 8 * 1024 * 1024;

    private const string Prelude = """
        {
        set -u
        umask 077
        stage=$(mktemp -d) || exit 1
        trap 'rm -rf "$stage"' EXIT
        trap 'exit 1' HUP INT TERM
        mkdir "$stage/files"
        : > "$stage/report"
        cd "$HOME" || exit 1

        note() { printf '%s\t%s\t%s\t%s\n' "$1" "$2" "$3" "$4" >> "$stage/report"; }

        # index, name inside the item, source path
        take() {
          if ! [ -r "$3" ]; then note error "$1" "$2" "not readable"; return; fi
          size=$(($(wc -c < "$3")))
          if [ "$size" -gt "$MAX" ]; then note large "$1" "$2" "$size"; return; fi
          if [ "$MODE" = collect ]; then
            out="$stage/files/$1/$2"
            if ! { mkdir -p "${out%/*}" && cp -p "$3" "$out"; }; then note error "$1" "$2" "copy failed"; return; fi
          fi
          note file "$1" "$2" "$size"
        }

        collect_file() {
          if [ -f "$2" ]; then take "$1" _file "$2"; fi
        }

        # index, directory, excluded names...
        collect_dir() {
          index=$1
          root=$2
          shift 2
          [ -d "$root" ] || return 0
          count=$#
          set -- "$@" -name .git
          while [ "$count" -gt 0 ]; do
            set -- "$@" -o -name "$1"
            shift
            count=$((count - 1))
          done
          find -H "$root" -mindepth 1 \( "$@" \) -prune -o \( -type f -o -type l \) -print > "$stage/list" 2>/dev/null
          while IFS= read -r path; do
            name=${path#"$root"/}
            if [ -f "$path" ]; then take "$index" "$name" "$path"
            elif [ -L "$path" ]; then note link "$index" "$name" "$(readlink "$path")"
            fi
          done < "$stage/list"
        }

        collect_command() {
          sh -c "$2" > "$stage/output" 2>/dev/null < /dev/null
          status=$?
          if [ "$status" -eq 0 ]; then
            if [ -s "$stage/output" ]; then take "$1" _file "$stage/output"; fi
          elif [ "$status" -ne 127 ]; then note error "$1" _file "command exited with $status"
          fi
        }

        note meta 0 os "$( (. /etc/os-release && printf '%s' "$PRETTY_NAME") 2>/dev/null )"
        note meta 0 hostname "$(uname -n)"
        """;

    public static string Build(IReadOnlyList<RemoteConfigItem> items, bool collect)
    {
        var script = new StringBuilder();
        script.Append("MODE=").Append(collect ? "collect" : "probe").Append('\n');
        script.Append("MAX=").Append(MaximumFileBytes).Append('\n');
        script.Append(Prelude).Append('\n');

        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            var function = item.Kind switch
            {
                "file" => "collect_file",
                "directory" => "collect_dir",
                "command" => "collect_command",
                _ => throw new ArgumentException($"Unknown remote item kind '{item.Kind}' in '{item.Id}'.")
            };
            script.Append(function).Append(' ').Append(index).Append(' ').Append(Quote(item.Source));
            if (item.Kind == "directory")
            {
                foreach (var name in item.Exclude)
                {
                    script.Append(' ').Append(Quote(name));
                }
            }

            script.Append('\n');
        }

        script.Append("printf 'OOWC1\\n'\n");
        script.Append(collect ? "tar -C \"$stage\" -cf - report files\n" : "cat \"$stage/report\"\n");
        script.Append("exit\n}\n");

        // The source file may be checked out with CRLF; sh needs LF.
        return script.ToString().Replace("\r\n", "\n");
    }

    public static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";
}
