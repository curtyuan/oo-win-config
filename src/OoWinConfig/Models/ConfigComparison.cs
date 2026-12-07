namespace OoWinConfig.Models;

public sealed record ComparisonSide(string Label, IReadOnlyDictionary<string, string> Files);

public sealed record ComparedFile(string RelativePath, string? LeftPath, string? RightPath, string Status, string? Error = null)
{
    public string DisplayName => $"{Status}  {RelativePath}";
}

public sealed record ConfigComparison(string LeftLabel, string RightLabel, IReadOnlyList<ComparedFile> Files);

public sealed record DiffLine(int? LeftNumber, string LeftText, int? RightNumber, string RightText, string Kind);

public sealed record FileDiff(IReadOnlyList<DiffLine> Lines, string? Message = null);
