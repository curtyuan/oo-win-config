using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using OoWinConfig.Models;
using OoWinConfig.Services;
using OoWinConfig.ViewModels;

namespace OoWinConfig;

public partial class MainWindow
{
    private readonly ConfigComparisonService _comparisonService = new();
    private List<(ConfigItem Item, string Source)> _compareCurrentItems = [];
    private bool _syncingCompareScroll;
    private int _comparisonRequest;
    private int _diffRequest;

    private void CompareToStoredConfig_OnClick(object sender, RoutedEventArgs e)
    {
        if (BackupView.ProfilesList.SelectedItem is not SoftwareProfileRow profile) return;
        var items = BackupView.ConfigItemsList.ItemsSource?.Cast<ConfigItemRow>().Where(item => item.IsSelected).ToList() ?? [];
        if (items.Count == 0)
        {
            MessageBox.Show(this, "Check at least one config item to compare.", "Compare");
            return;
        }
        try
        {
            var snapshots = _backupService.LoadBackups(profile.Id);
            if (snapshots.Count == 0)
            {
                MessageBox.Show(this, "This profile has no stored snapshots. Create a backup first.", "Compare");
                return;
            }
            _compareCurrentItems = items.Select(item => (item.Item, item.SourcePath)).ToList();
            OpenComparison($"{profile.Name}: stored vs current");
            CompareStoredSelectorPanel.Visibility = Visibility.Visible;
            CompareStoredSelector.ItemsSource = snapshots;
            CompareStoredSelector.SelectedIndex = 0;
        }
        catch (Exception ex) when (IsComparisonError(ex)) { ShowComparisonError(ex); }
    }

    private async void SnapshotMapCompare_OnClick(object sender, RoutedEventArgs e)
    {
        var paths = BackupView.GetSelectedSnapshotManifestPaths();
        if (paths.Count != 2) return;
        OpenComparison("Compare snapshots");
        await LoadComparisonAsync(() => _comparisonService.CompareSnapshots(paths[0], paths[1]));
    }

    private void OpenComparison(string title)
    {
        _comparisonRequest++;
        _diffRequest++;
        CompareOverlayTitle.Text = title;
        CompareOverlay.Visibility = Visibility.Visible;
        CompareStoredSelectorPanel.Visibility = Visibility.Collapsed;
        CompareStoredSelector.ItemsSource = null;
        CompareFilesList.ItemsSource = null;
        CompareSummaryText.Text = "Loading comparison...";
        CompareLeftText.Text = "";
        CompareRightText.Text = "";
        CompareLeftGroup.Header = "Stored / older";
        CompareRightGroup.Header = "Current / newer";
    }

    private async void CompareStoredSelector_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CompareStoredSelector.SelectedItem is not BackupSnapshotRow snapshot) return;
        var sources = _compareCurrentItems.ToDictionary(pair => pair.Item, pair => pair.Source);
        await LoadComparisonAsync(() => _comparisonService.CompareCurrent(snapshot.ManifestPath, sources.Keys, item => sources[item]));
    }

    private async Task LoadComparisonAsync(Func<ConfigComparison> load)
    {
        var request = ++_comparisonRequest;
        _diffRequest++;
        CompareFilesList.ItemsSource = null;
        CompareLeftText.Text = "";
        CompareRightText.Text = "";
        CompareSummaryText.Text = "Comparing files...";
        try
        {
            var result = await Task.Run(load);
            if (request != _comparisonRequest) return;
            CompareLeftGroup.Header = new TextBlock { Text = result.LeftLabel, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = result.LeftLabel };
            CompareRightGroup.Header = new TextBlock { Text = result.RightLabel, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = result.RightLabel };
            var counts = result.Files.GroupBy(file => file.Status).Select(group => $"{group.Count()} {group.Key.ToLowerInvariant()}");
            CompareSummaryText.Text = result.Files.Count == 0 ? "No files in this comparison." : string.Join(" · ", counts) + " | Changes are relative to the left side.";
            CompareFilesList.ItemsSource = result.Files;
            CompareFilesList.SelectedItem = result.Files.FirstOrDefault(file => file.Status != "Unchanged") ?? result.Files.FirstOrDefault();
        }
        catch (Exception ex) when (IsComparisonError(ex))
        {
            if (request == _comparisonRequest) ShowComparisonError(ex);
        }
    }

    private async void CompareFilesList_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var request = ++_diffRequest;
        if (CompareFilesList.SelectedItem is not ComparedFile file) return;
        CompareLeftText.Text = "Loading...";
        CompareRightText.Text = "Loading...";
        var diff = await Task.Run(() => _comparisonService.ReadDiff(file));
        if (request != _diffRequest) return;
        CompareLeftText.Inlines.Clear();
        CompareRightText.Inlines.Clear();
        if (diff.Message is not null)
        {
            CompareLeftText.Inlines.Add(new Run(diff.Message + "\n") { Foreground = (Brush)FindResource("MutedTextBrush") });
            CompareRightText.Inlines.Add(new Run(diff.Message + "\n") { Foreground = (Brush)FindResource("MutedTextBrush") });
        }
        foreach (var line in diff.Lines)
        {
            AddDiffLine(CompareLeftText, line.LeftNumber, line.LeftText, line.Kind != "Equal", true);
            AddDiffLine(CompareRightText, line.RightNumber, line.RightText, line.Kind != "Equal", false);
        }
        CompareLeftScroll.ScrollToHome();
        CompareRightScroll.ScrollToHome();
    }

    private static void AddDiffLine(TextBlock block, int? number, string text, bool changed, bool left)
    {
        block.Inlines.Add(new Run(number?.ToString().PadLeft(4) ?? "    ") { Foreground = Brushes.SlateGray });
        var hasChange = changed && number.HasValue;
        var marker = hasChange ? (left ? "-" : "+") : " ";
        var run = new Run($" {marker} {text}\n");
        if (hasChange)
        {
            run.Background = new SolidColorBrush(left ? Color.FromRgb(76, 35, 43) : Color.FromRgb(25, 64, 44));
            run.Foreground = new SolidColorBrush(left ? Color.FromRgb(255, 174, 174) : Color.FromRgb(160, 235, 183));
        }
        block.Inlines.Add(run);
    }

    private void CloseCompare_OnClick(object sender, RoutedEventArgs e)
    {
        _comparisonRequest++;
        _diffRequest++;
        CompareOverlay.Visibility = Visibility.Collapsed;
    }

    private void LinkScroll_OnClick(object sender, RoutedEventArgs e)
    {
        _isCompareScrollLinked = !_isCompareScrollLinked;
        LinkScrollButton.Content = _isCompareScrollLinked ? "Unlink scroll" : "Link scroll";
        if (_isCompareScrollLinked) SyncCompareScroll(CompareLeftScroll, CompareRightScroll);
    }

    private void CompareScroll_OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!_isCompareScrollLinked || _syncingCompareScroll || e.OriginalSource != sender || sender is not ScrollViewer source) return;
        if (e.VerticalChange == 0 && e.HorizontalChange == 0) return;
        SyncCompareScroll(source, source == CompareLeftScroll ? CompareRightScroll : CompareLeftScroll);
    }

    private void SyncCompareScroll(ScrollViewer source, ScrollViewer destination)
    {
        _syncingCompareScroll = true;
        try
        {
            destination.ScrollToVerticalOffset(source.VerticalOffset);
            destination.ScrollToHorizontalOffset(source.HorizontalOffset);
        }
        finally { _syncingCompareScroll = false; }
    }

    private static bool IsComparisonError(Exception ex) => ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException;

    private void ShowComparisonError(Exception ex)
    {
        CompareSummaryText.Text = $"Could not compare: {ex.Message}";
        StatusText.Text = CompareSummaryText.Text;
    }
}
