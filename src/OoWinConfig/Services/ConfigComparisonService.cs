using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OoWinConfig.Models;

namespace OoWinConfig.Services;

public sealed class ConfigComparisonService
{
    private const int MaximumTextBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public ConfigComparison CompareSnapshots(string firstManifest, string secondManifest)
    {
        var first = LoadManifest(firstManifest);
        var second = LoadManifest(secondManifest);
        return first.CreatedAtUtc <= second.CreatedAtUtc
            ? Compare(SnapshotSide(firstManifest, first), SnapshotSide(secondManifest, second))
            : Compare(SnapshotSide(secondManifest, second), SnapshotSide(firstManifest, first));
    }

    public ConfigComparison CompareCurrent(string manifestPath, IEnumerable<ConfigItem> items, Func<ConfigItem, string> resolveSource)
    {
        var selectedItems = items.ToList();
        var ids = selectedItems.Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var manifest = LoadManifest(manifestPath);
        var snapshot = SnapshotSide(manifestPath, manifest, ids);
        var current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in selectedItems)
        {
            var path = resolveSource(item);
            if (item.Kind.Equals("directory", StringComparison.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(path)) continue;
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    current.Add(Normalize(Path.Combine(item.BackupPath, Path.GetRelativePath(path, file))), file);
                }
            }
            else if (File.Exists(path))
            {
                current.Add(Normalize(item.BackupPath), path);
            }
        }
        return Compare(snapshot, new ComparisonSide("Current config", current));
    }

    public ConfigComparison Compare(ComparisonSide left, ComparisonSide right)
    {
        var files = new List<ComparedFile>();
        foreach (var key in left.Files.Keys.Union(right.Files.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            left.Files.TryGetValue(key, out var leftPath);
            right.Files.TryGetValue(key, out var rightPath);
            try
            {
                // Read even one-sided entries: a missing snapshot payload is an error, not a deletion.
                var leftHash = leftPath is null ? null : Hash(leftPath);
                var rightHash = rightPath is null ? null : Hash(rightPath);
                var status = leftPath is null ? "Added" : rightPath is null ? "Removed" : leftHash == rightHash ? "Unchanged" : "Modified";
                files.Add(new ComparedFile(key, leftPath, rightPath, status));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                files.Add(new ComparedFile(key, leftPath, rightPath, "Error", ex.Message));
            }
        }
        return new ConfigComparison(left.Label, right.Label, files);
    }

    public FileDiff ReadDiff(ComparedFile file)
    {
        if (file.Error is not null) return new FileDiff([], file.Error);
        try
        {
            var left = ReadText(file.LeftPath);
            var right = ReadText(file.RightPath);
            if (left is null || right is null)
                return new FileDiff([], $"{file.Status}: binary, unsupported encoding, or larger than 1 MiB. Text preview unavailable.");
            var leftLines = SplitLines(left);
            var rightLines = SplitLines(right);
            if (leftLines.Length + rightLines.Length > 8000)
                return new FileDiff([], $"{file.Status}: text preview limited to 8,000 combined lines.");
            var lines = AlignLines(leftLines, rightLines);
            return lines.Count == 0
                ? new FileDiff([], $"{file.Status}: empty file.")
                : new FileDiff(lines, file.Status == "Modified" && lines.All(line => line.Kind == "Equal")
                    ? "Bytes differ, but text lines match (for example encoding or line endings)."
                    : (long)leftLines.Length * rightLines.Length > 2_000_000
                        ? "Large text: aligned by line position to keep the preview responsive." : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new FileDiff([], ex.Message);
        }
    }

    private static BackupManifest LoadManifest(string path)
    {
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<BackupManifest>(stream, JsonOptions)
            ?? throw new InvalidDataException("Snapshot manifest is empty.");
    }

    private static ComparisonSide SnapshotSide(string manifestPath, BackupManifest manifest, HashSet<string>? ids = null)
    {
        var root = Path.GetFullPath(Path.GetDirectoryName(manifestPath)!);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manifest.Files.Where(entry => ids is null || ids.Contains(entry.ConfigItemId)))
        {
            var fullPath = Path.GetFullPath(Path.Combine(root, entry.BackupPath));
            if (!fullPath.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Snapshot file path is outside its directory.");
            files.Add(Normalize(entry.BackupPath), fullPath);
        }
        var label = string.IsNullOrWhiteSpace(manifest.Label) ? manifest.SnapshotId : manifest.Label;
        return new ComparisonSide($"{manifest.ProfileName} / {label}", files);
    }

    private static string Normalize(string path) => path.Replace('\\', '/');

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string? ReadText(string? path)
    {
        if (path is null) return string.Empty;
        if (new FileInfo(path).Length > MaximumTextBytes) return null;
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length > MaximumTextBytes) return null;
        try
        {
            // StreamReader recognizes UTF-8/UTF-16/UTF-32 BOMs; otherwise require valid UTF-8.
            using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false, true), true);
            var text = reader.ReadToEnd();
            return text.Any(character => char.IsControl(character) && character is not '\r' and not '\n' and not '\t') ? null : text;
        }
        catch (DecoderFallbackException) { return null; }
    }

    private static string[] SplitLines(string text) => text.Length == 0 ? [] : text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    public static IReadOnlyList<DiffLine> AlignLines(string[] left, string[] right)
    {
        // Bound memory and rendering work for generated configs and very long files.
        if (left.Length + right.Length > 8000)
            return [new DiffLine(null, "Text preview limited to 8,000 combined lines.", null, "Text preview limited to 8,000 combined lines.", "Equal")];

        var rows = new List<DiffLine>();
        if ((long)left.Length * right.Length > 2_000_000)
        {
            // A positional fallback keeps comparison responsive without a quadratic allocation.
            for (var index = 0; index < Math.Max(left.Length, right.Length); index++)
                rows.Add(new DiffLine(index < left.Length ? index + 1 : null, index < left.Length ? left[index] : "",
                    index < right.Length ? index + 1 : null, index < right.Length ? right[index] : "",
                    index < left.Length && index < right.Length && left[index] == right[index] ? "Equal" : "Changed"));
            return rows;
        }

        var lengths = new int[left.Length + 1, right.Length + 1];
        for (var i = left.Length - 1; i >= 0; i--)
            for (var j = right.Length - 1; j >= 0; j--)
                lengths[i, j] = left[i] == right[j] ? lengths[i + 1, j + 1] + 1 : Math.Max(lengths[i + 1, j], lengths[i, j + 1]);

        var a = 0;
        var b = 0;
        while (a < left.Length || b < right.Length)
        {
            if (a < left.Length && b < right.Length && left[a] == right[b])
            {
                rows.Add(new DiffLine(a + 1, left[a++], b + 1, right[b++], "Equal"));
                continue;
            }
            var removed = new List<int>();
            var added = new List<int>();
            while (a < left.Length || b < right.Length)
            {
                if (a < left.Length && b < right.Length && left[a] == right[b]) break;
                if (a < left.Length && (b == right.Length || lengths[a + 1, b] >= lengths[a, b + 1])) removed.Add(a++);
                else added.Add(b++);
            }
            for (var k = 0; k < Math.Max(removed.Count, added.Count); k++)
            {
                int? li = k < removed.Count ? removed[k] : null;
                int? ri = k < added.Count ? added[k] : null;
                rows.Add(new DiffLine(li + 1, li.HasValue ? left[li.Value] : "", ri + 1, ri.HasValue ? right[ri.Value] : "", "Changed"));
            }
        }
        return rows;
    }
}
