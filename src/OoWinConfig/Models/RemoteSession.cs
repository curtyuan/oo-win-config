namespace OoWinConfig.Models;

public enum RemoteOs
{
    Linux,
    Windows
}

public sealed record SshTarget(string ConfigPath, string Alias);

public sealed record SshResult(int ExitCode, byte[] Output, string Error);

public sealed record RemoteHost(RemoteOs Os, string Description);

public sealed record RemoteItemState(int FileCount, long Size, IReadOnlyList<string> Notes)
{
    public bool IsFound => FileCount > 0;
}

public sealed record RemoteSelection(RemoteProfile Profile, IReadOnlyList<RemoteConfigItem> Items);

public sealed record CollectedSnapshot(string ProfileName, string Directory, int FileCount, IReadOnlyList<string> Notes);
