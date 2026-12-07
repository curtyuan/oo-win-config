using System.Formats.Tar;
using System.Text;
using System.Text.Json;
using OoWinConfig.Models;
using OoWinConfig.Services;

var root = Path.Combine(Path.GetTempPath(), "oo-win-config-remote-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    void Check(bool condition, string description)
    {
        if (!condition) throw new Exception(description);
        Console.WriteLine("PASS: " + description);
    }

    var target = new SshTarget("unused", "box");
    static SshResult Reply(int code, string output = "", string error = "") => new(code, Encoding.UTF8.GetBytes(output), error);
    RemoteCollectionService Service(Func<string, SshResult> reply) => new(root, new FakeSsh(reply));
    async Task<string> Failure(Func<string, SshResult> reply)
    {
        try { await Service(reply).ConnectAsync(target); }
        catch (IOException ex) { return ex.Message; }
        throw new Exception("Connection unexpectedly succeeded");
    }

    var linux = await Service(command => command == "uname -s" ? Reply(0, "Linux\n")
        : Reply(0, "startup noise\nOOWC1\nmeta\t0\tos\tKali GNU/Linux Rolling\nmeta\t0\thostname\tkali\n")).ConnectAsync(target);
    Check(linux is { Os: RemoteOs.Linux, Description: "Kali GNU/Linux Rolling", HostName: "kali" }, "Linux detected, shell startup output ignored");
    var windows = await Service(command => command == "uname -s" ? Reply(1, "", "'uname' is not recognized")
        : Reply(0, "\r\nMicrosoft Windows [Version 10.0.26100.1]\r\n")).ConnectAsync(target);
    Check(windows.Os == RemoteOs.Windows && windows.Description.StartsWith("Microsoft Windows"), "Windows detected through cmd");
    Check((await Service(_ => Reply(0, "MINGW64_NT-10.0\n")).ConnectAsync(target)).Os == RemoteOs.Windows, "Windows with Git tools detected");
    Check((await Failure(command => command == "uname -s" ? Reply(0, "Darwin\n") : Reply(127))).Contains("Darwin"), "other systems rejected");
    Check((await Failure(_ => Reply(255, "", "Host key verification failed."))).Contains("not trusted"), "untrusted host key explained");
    Check((await Failure(_ => Reply(255, "", "kali@box: Permission denied (publickey,password)."))).Contains("key or ssh-agent"), "password-only login explained");

    Check(RemoteCollectionService.ConnectableAlias("web web.local") == "web", "first alias of a Host line");
    Check(RemoteCollectionService.ConnectableAlias("*") is null && RemoteCollectionService.ConnectableAlias("-oProxyCommand=x") is null,
        "wildcard and option-like aliases not offered");

    var profiles = RemoteCollectionService.LoadProfiles(Path.Combine(AppContext.BaseDirectory, "remote-profiles"));
    var items = profiles.SelectMany(profile => profile.ConfigItems).ToList();
    Check(profiles.Count == 5 && profiles.All(profile => profile.Os == "linux"), "five Linux profiles load");
    Check(profiles.Select(profile => profile.Id).Distinct().Count() == profiles.Count
        && profiles.All(profile => profile.ConfigItems.Select(item => item.BackupPath).Distinct().Count() == profile.ConfigItems.Length),
        "profile ids and backup paths are unique");
    var script = RemoteScript.Build(items, collect: true);
    Check(!script.Contains('\r') && script.EndsWith("exit\n}\n"), "script uses LF and is fully read before running");
    Check(RemoteScript.Quote("a'b $(x)") == "'a'\\''b $(x)'", "shell values are single-quoted");

    // A hand-made archive stands in for the remote reply, including names Windows cannot store.
    var directoryItem = new RemoteConfigItem { Id = "dir", Kind = "directory", Source = ".config/x", BackupPath = "home/x" };
    var fileItem = new RemoteConfigItem { Id = "file", Kind = "file", Source = ".rc", BackupPath = "home/.rc" };
    var missingItem = new RemoteConfigItem { Id = "none", Kind = "file", Source = ".none", BackupPath = "home/.none" };
    byte[] Archive()
    {
        var stream = new MemoryStream();
        stream.Write(Encoding.ASCII.GetBytes(RemoteScript.Marker));
        using (var writer = new TarWriter(stream, TarEntryFormat.Gnu, leaveOpen: true))
        {
            void Add(string name, string content) => writer.WriteEntry(new GnuTarEntry(TarEntryType.RegularFile, name)
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content))
            });
            Add("report", "link\t0\tbookmark\t/home/me/Downloads\nlarge\t0\tbig.bin\t99999999\n");
            Add("files/0/ok.conf", "ok");
            Add("files/0/Same", "upper");
            Add("files/0/same", "lower");
            Add("files/0/../../escape", "bad");
            Add("files/0/a:b", "bad");
            Add("files/0/aux.conf", "bad");
            Add("files/1/_file", "rc");
            Add("files/9/_file", "unknown item");
        }
        return stream.ToArray();
    }
    var collector = Service(_ => new SshResult(0, Archive(), ""));
    var results = await collector.CollectAsync(target, linux,
    [
        new RemoteSelection(new RemoteProfile { Id = "p1", Name = "One" }, [directoryItem, fileItem]),
        new RemoteSelection(new RemoteProfile { Id = "p2", Name = "Two" }, [missingItem])
    ]);
    var saved = results[0];
    var manifest = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(Path.Combine(saved.Directory, "manifest.json")))!;
    Check(saved.FileCount == 3 && manifest.Files.Select(file => file.BackupPath).SequenceEqual(["home/x/Same", "home/x/ok.conf", "home/.rc"]),
        "safe files saved under their backup paths");
    Check(saved.Notes.Count(note => note.StartsWith("Skipped (name not usable")) == 4
        && !Directory.EnumerateFiles(root, "escape", SearchOption.AllDirectories).Any(), "traversal, reserved and case-colliding names skipped");
    Check(saved.Notes.Any(note => note.Contains("~/.config/x/bookmark -> /home/me/Downloads")) && saved.Notes.Any(note => note.Contains("larger than")),
        "symlinks and oversized files reported");
    Check(manifest is { HostAlias: "box", Category: "remote" }
        && File.ReadAllLines(Path.Combine(saved.Directory, "comment.txt")) is ["kali", "SSH host: box", "Kali GNU/Linux Rolling"],
        "manifest records the host; the comment starts with the machine name");
    Check(manifest.Links is [{ BackupPath: "home/x/bookmark", Target: "/home/me/Downloads" }] && manifest.Files.All(file => file.UnixMode is not null),
        "symlinks and permission bits recorded for restore");
    Check(results[1] is { FileCount: 0, Directory: "" } && !Directory.Exists(Path.Combine(root, "backups", "_remote", "box", "p2")),
        "no empty snapshot is created");
    var again = await collector.CollectAsync(target, linux, [new RemoteSelection(new RemoteProfile { Id = "p1", Name = "One" }, [directoryItem, fileItem])]);
    Check(again[0].Directory != saved.Directory, "a second collection never overwrites the first");

    // Restore: the host's reply is faked; the archive that would be sent is inspected.
    var restoreProfile = new RemoteProfile
    {
        Id = "p1", Name = "One",
        ConfigItems = [directoryItem, fileItem]
    };
    var fake = new FakeSsh(_ => Reply(0, "OOWC1\nnew\t0\t\nchanged\t1\t\nunchanged\t2\t\nkept\t3\texists\n"));
    var restore = new RemoteRestoreService(fake);
    var snapshot = collector.LoadSnapshots("p1").Last();
    var changes = await restore.RunAsync(target, restoreProfile, snapshot, ["dir", "file"], apply: false);
    Check(changes.Select(change => change.State).SequenceEqual([RestoreState.New, RestoreState.Changed, RestoreState.Unchanged, RestoreState.Kept])
        && changes[0].Destination == "~/.config/x/Same" && changes[2].Destination == "~/.rc", "restore preview maps results to remote paths");
    string SentScript()
    {
        using var reader = new TarReader(new MemoryStream(fake.LastInput!));
        var entry = reader.GetNextEntry()!;
        return new StreamReader(entry.DataStream!).ReadToEnd();
    }
    var preview = SentScript();
    Check(preview.StartsWith("APPLY=0\n") && !preview.Contains('\r') && preview.Contains("put_link 3 '.config/x/bookmark' '/home/me/Downloads'"),
        "preview never applies; links are restored from the manifest");
    await restore.RunAsync(target, restoreProfile, snapshot, ["file"], apply: true);
    var applied = SentScript();
    Check(applied.StartsWith("APPLY=1\n") && applied.Contains("put_file 0 '.rc'") && !applied.Contains("put_file 1 "), "only checked items are written");
    var tampered = snapshot with { Manifest = new BackupManifest { Files = [new BackupFileEntry { ConfigItemId = "dir", BackupPath = "home/x/../x/ok.conf" }] } };
    try
    {
        await restore.RunAsync(target, restoreProfile, tampered, ["dir"], apply: true);
        throw new Exception("Unsafe restore path accepted");
    }
    catch (InvalidDataException) { Check(true, "a tampered manifest cannot write outside its item"); }
    Check(profiles.SelectMany(profile => profile.ConfigItems).Where(item => item.Kind == "command").All(item => item.RestoreCommand is not null)
        && profiles.All(profile => profile.RestoreNote is not null), "every profile can be restored and says how to apply it");

    Console.WriteLine("All remote checks passed.");
}
finally { Directory.Delete(root, recursive: true); }

internal sealed class FakeSsh(Func<string, SshResult> reply) : ISshRunner
{
    public byte[]? LastInput { get; private set; }

    public Task<SshResult> RunAsync(SshTarget target, string command, byte[]? input, TimeSpan timeout)
    {
        LastInput = input;
        return Task.FromResult(reply(command));
    }
}
