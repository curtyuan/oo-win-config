namespace OoWinConfig.Models;

public enum RemoteOs
{
    Linux,
    Windows
}

public sealed record SshTarget(string ConfigPath, string Alias);

public sealed record SshResult(int ExitCode, byte[] Output, string Error);

public sealed record RemoteHost(RemoteOs Os, string Description, string HostName);

public sealed record RemoteItemState(int FileCount, long Size, IReadOnlyList<string> Notes)
{
    public bool IsFound => FileCount > 0;
}

public sealed record RemoteSelection(RemoteProfile Profile, IReadOnlyList<RemoteConfigItem> Items);

public sealed record CollectedSnapshot(string ProfileName, string Directory, int FileCount, IReadOnlyList<string> Notes);

public sealed record RemoteSnapshot(string ManifestPath, BackupManifest Manifest)
{
    public bool IsPreRestore => Manifest.Comment == PreRestoreComment;

    public string DisplayName =>
        $"{Manifest.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}  {Manifest.HostAlias}{(IsPreRestore ? "  (before restore)" : "")}";

    public const string PreRestoreComment = "Before restore";

    public override string ToString() => DisplayName;
}

public enum RestoreState
{
    New,
    Changed,
    Unchanged,
    Kept,
    Error
}

public sealed record RestoreChange(string ItemId, string BackupPath, string Destination, RestoreState State, string? Message = null)
{
    public bool WillWrite => State is RestoreState.New or RestoreState.Changed;
}
