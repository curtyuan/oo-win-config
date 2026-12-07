using OoWinConfig.Models;

namespace OoWinConfig.ViewModels;

public sealed class RemoteProfileRow : ViewModelBase
{
    private bool _isSelected;

    public RemoteProfileRow(RemoteProfile profile, IReadOnlyDictionary<RemoteConfigItem, RemoteItemState> states)
    {
        Profile = profile;
        Items = profile.ConfigItems.Select(item => new RemoteItemRow(item, states[item])).ToList();
        _isSelected = FileCount > 0;
    }

    public RemoteProfile Profile { get; }
    public IReadOnlyList<RemoteItemRow> Items { get; }
    public string Name => Profile.Name;
    public int FileCount => Items.Sum(item => item.State.FileCount);
    public bool IsFound => FileCount > 0;
    public string Summary => IsFound ? $"{FileCount} files / {RemoteItemRow.FormatSize(Items.Sum(item => item.State.Size))}" : "Nothing found";

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class RemoteItemRow : ViewModelBase
{
    private bool _isSelected;

    public RemoteItemRow(RemoteConfigItem item, RemoteItemState state)
    {
        Item = item;
        State = state;
        _isSelected = state.IsFound;
    }

    public RemoteConfigItem Item { get; }
    public RemoteItemState State { get; }
    public string Name => Item.Name;
    public bool IsFound => State.IsFound;
    public string StatusIcon => IsFound ? "✓" : "✕";
    public string Status => !IsFound ? "Missing" : Item.Kind == "directory" ? $"{State.FileCount} files, {FormatSize(State.Size)}" : $"Found, {FormatSize(State.Size)}";
    public string Source => Item.Kind == "command" ? $"$ {Item.Source}" : $"~/{Item.Source}";
    public string NotesText => string.Join(Environment.NewLine, State.Notes);
    public bool HasNotes => State.Notes.Count > 0;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public static string FormatSize(long bytes) =>
        bytes < 1024 ? $"{bytes} B" : bytes < 1024 * 1024 ? $"{bytes / 1024.0:F1} KB" : $"{bytes / (1024.0 * 1024.0):F1} MB";
}

public sealed class RestoreItemRow : ViewModelBase
{
    private bool _isSelected;

    public RestoreItemRow(RemoteConfigItem item, IReadOnlyList<RestoreChange> changes)
    {
        Item = item;
        Changes = changes;
        _isSelected = CanRestore;
    }

    public RemoteConfigItem Item { get; }
    public IReadOnlyList<RestoreChange> Changes { get; }
    public string Name => Item.Name;
    public bool CanRestore => Changes.Any(change => change.WillWrite);

    public string Summary => string.Join(", ", Changes
        .GroupBy(change => change.State)
        .OrderBy(group => group.Key)
        .Select(group => $"{group.Count()} {group.Key.ToString().ToLowerInvariant()}"));

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}
