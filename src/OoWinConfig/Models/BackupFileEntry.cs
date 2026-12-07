using System.Text.Json.Serialization;

namespace OoWinConfig.Models;

public sealed class BackupFileEntry
{
    public string ConfigItemId { get; set; } = string.Empty;
    public string SourcePath { get; set; } = string.Empty;
    public string BackupPath { get; set; } = string.Empty;
    public long Size { get; set; }
    public DateTime LastWriteTimeUtc { get; set; }
    public string Sha256 { get; set; } = string.Empty;

    /// <summary>Octal permission bits of a file collected from Linux, so a restore keeps it executable.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UnixMode { get; set; }
}

/// <summary>A symlink to a directory (or a broken one) that was recorded instead of followed.</summary>
public sealed class BackupLinkEntry
{
    public string ConfigItemId { get; set; } = string.Empty;
    public string BackupPath { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
}
