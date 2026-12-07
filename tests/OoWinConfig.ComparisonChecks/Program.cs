using System.Text;
using System.Text.Json;
using OoWinConfig.Models;
using OoWinConfig.Services;

var root = Path.Combine(Path.GetTempPath(), "oo-win-config-comparison-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var service = new ConfigComparisonService();
    var left = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var right = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    string Write(string path, string content)
    {
        var full = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, new UTF8Encoding(false));
        return full;
    }
    void Check(bool condition, string description)
    {
        if (!condition) throw new Exception(description);
        Console.WriteLine("PASS: " + description);
    }
    left["same.conf"] = Write("left/same.conf", "same");
    right["same.conf"] = Write("right/same.conf", "same");
    left["edit.conf"] = Write("left/edit.conf", "alpha\nbeta\ngamma");
    right["edit.conf"] = Write("right/edit.conf", "alpha\ninserted\nbeta\nupdated");
    left["removed.conf"] = Write("left/removed.conf", "removed");
    right["added.conf"] = Write("right/added.conf", "新增檔案");
    left["missing.conf"] = Path.Combine(root, "nonexistent.conf");
    var result = service.Compare(new ComparisonSide("Left", left), new ComparisonSide("Right", right));
    Check(result.Files.Single(file => file.RelativePath == "same.conf").Status == "Unchanged", "identical content");
    Check(result.Files.Single(file => file.RelativePath == "edit.conf").Status == "Modified", "modified file");
    Check(result.Files.Single(file => file.RelativePath == "removed.conf").Status == "Removed", "removed file");
    Check(result.Files.Single(file => file.RelativePath == "added.conf").Status == "Added", "added file");
    Check(result.Files.Single(file => file.RelativePath == "missing.conf").Status == "Error", "missing snapshot payload reported as error");
    var diff = service.ReadDiff(result.Files.Single(file => file.RelativePath == "edit.conf"));
    Check(diff.Lines.Any(line => line.LeftNumber is null && line.RightText == "inserted"), "insertion aligns a blank on the left");
    Check(diff.Lines.Any(line => line.LeftText == "beta" && line.RightText == "beta" && line.Kind == "Equal"), "unchanged lines stay aligned after insertion");
    Check(diff.Lines.Any(line => line.LeftText == "gamma" && line.RightText == "updated" && line.Kind == "Changed"), "replacement highlights both sides");
    Check(service.ReadDiff(result.Files.Single(file => file.RelativePath == "added.conf")).Lines.Any(line => line.RightText == "新增檔案"), "Unicode content preview");

    var binary = Path.Combine(root, "binary");
    File.WriteAllBytes(binary, [0, 1, 2, 3]);
    Check(service.ReadDiff(new ComparedFile("binary", binary, null, "Removed")).Message is not null, "binary summary instead of text");
    var large = Write("large", new string('x', 1024 * 1024 + 1));
    Check(service.ReadDiff(new ComparedFile("large", large, null, "Removed")).Message is not null, "large file preview bounded");
    var utf16 = Path.Combine(root, "utf16");
    File.WriteAllText(utf16, "中文設定", Encoding.Unicode);
    Check(service.ReadDiff(new ComparedFile("utf16", utf16, null, "Removed")).Lines[0].LeftText == "中文設定", "UTF-16 BOM support");
    var crlf = Write("crlf", "a\r\nb\r\n");
    var lf = Write("lf", "a\nb\n");
    var endings = service.ReadDiff(new ComparedFile("endings", crlf, lf, "Modified"));
    Check(endings.Message is not null && endings.Lines.All(line => line.Kind == "Equal"), "line ending differences explained");

    var random = new Random(42);
    for (var iteration = 0; iteration < 150; iteration++)
    {
        var a = Enumerable.Range(0, random.Next(12)).Select(_ => random.Next(5).ToString()).ToArray();
        var b = Enumerable.Range(0, random.Next(12)).Select(_ => random.Next(5).ToString()).ToArray();
        var aligned = ConfigComparisonService.AlignLines(a, b);
        if (!aligned.Where(line => line.LeftNumber.HasValue).Select(line => line.LeftText).SequenceEqual(a)
            || !aligned.Where(line => line.RightNumber.HasValue).Select(line => line.RightText).SequenceEqual(b)
            || aligned.Any(line => line.Kind == "Equal" && line.LeftText != line.RightText))
            throw new Exception("Diff lost or reordered source lines");
    }
    Check(true, "150 repeated-line and empty-input cases reconstruct both inputs");
    Check(ConfigComparisonService.AlignLines(Enumerable.Repeat("a", 1500).ToArray(), Enumerable.Repeat("b", 1500).ToArray()).Count == 1500,
        "large line matrix uses bounded fallback");

    string Snapshot(string folder, string label, DateTime timestamp, string content)
    {
        Write(folder + "/settings.conf", content);
        return Write(folder + "/manifest.json", JsonSerializer.Serialize(new BackupManifest
        {
            SoftwareId = "test", ProfileName = "Test profile", SnapshotId = folder, Label = label, CreatedAtUtc = timestamp,
            Files = [new BackupFileEntry { ConfigItemId = "config", BackupPath = "settings.conf" }]
        }));
    }
    var older = Snapshot("older", "Before", DateTime.UtcNow.AddHours(-1), "before");
    var newer = Snapshot("newer", "After", DateTime.UtcNow, "after");
    var pair = service.CompareSnapshots(newer, older);
    Check(pair.LeftLabel.Contains("Before") && pair.RightLabel.Contains("After"), "snapshot order determined by creation time, not click order");
    var item = new ConfigItem { Id = "config", Kind = "file", BackupPath = "settings.conf" };
    var live = Write("live/settings.conf", "current");
    var liveResult = service.CompareCurrent(older, [item], _ => live);
    Check(liveResult.Files.Single().Status == "Modified" && liveResult.RightLabel == "Current config", "snapshot vs resolved live config");
    Check(service.CompareCurrent(older, [item], _ => Path.Combine(root, "not-found")).Files.Single().Status == "Removed", "missing live config");
    Write("dir/a.conf", "current");
    Write("dir/sub/new.conf", "new");
    var directoryItem = new ConfigItem { Id = "config", Kind = "directory", BackupPath = "folder" };
    var directoryResult = service.CompareCurrent(older, [directoryItem], _ => Path.Combine(root, "dir"));
    Check(directoryResult.Files.Any(file => file.RelativePath == "folder/sub/new.conf" && file.Status == "Added"), "recursive directory additions use logical backup paths");
    var unsafeManifest = Write("unsafe/manifest.json", JsonSerializer.Serialize(new BackupManifest
    {
        Files = [new BackupFileEntry { BackupPath = "../live/settings.conf" }]
    }));
    try
    {
        service.CompareSnapshots(unsafeManifest, older);
        throw new Exception("Unsafe snapshot path accepted");
    }
    catch (InvalidDataException) { Check(true, "snapshot paths remain within snapshot directory"); }
    Console.WriteLine("All comparison checks passed.");
}
finally { Directory.Delete(root, recursive: true); }
