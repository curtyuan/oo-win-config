namespace OoWinConfig.Models;

public sealed class RemoteProfile
{
    public int SchemaVersion { get; set; }
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Os { get; set; } = string.Empty;

    /// <summary>What the user has to do on the host for restored settings to take effect.</summary>
    public string? RestoreNote { get; set; }
    public RemoteConfigItem[] ConfigItems { get; set; } = [];
}

public sealed class RemoteConfigItem
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    /// <summary>"file", "directory", or "command" (the command's output becomes the file).</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Path relative to the remote home directory, or the command to run.</summary>
    public string Source { get; set; } = string.Empty;

    public string BackupPath { get; set; } = string.Empty;

    /// <summary>File or directory names (shell globs) skipped inside a directory item.</summary>
    public string[] Exclude { get; set; } = [];

    /// <summary>For command items: reads the saved output on stdin and applies it. Absent means not restorable.</summary>
    public string? RestoreCommand { get; set; }
}
