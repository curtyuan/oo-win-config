using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using OoWinConfig.Models;
using OoWinConfig.Services;
using OoWinConfig.ViewModels;

namespace OoWinConfig.Views;

public partial class RemoteView : UserControl
{
    private SshConfigService? _sshConfig;
    private RemoteCollectionService? _remote;
    private RemoteRestoreService? _restore;
    private int _previewRequest;
    private string _profilesDirectory = string.Empty;
    private string _configPath = string.Empty;
    private SshTarget? _target;
    private RemoteHost? _host;
    private List<RemoteProfileRow> _rows = [];
    private string? _collectedDirectory;
    private bool _isBusy;

    public event EventHandler? OpenSshConfigRequested;
    public event EventHandler<string>? StatusChanged;

    /// <summary>Yes = back up then restore, No = restore without backup, Cancel = abort.</summary>
    public Func<string, MessageBoxResult> ConfirmRestore { get; set; } = message =>
        MessageBox.Show(message, "Restore to remote host", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);

    public RemoteView()
    {
        InitializeComponent();
        // Hosts may have been edited in the SSH Config tab since the last visit.
        IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) ReloadHosts(); };
    }

    public void Initialize(string dataDirectory, ISshRunner? ssh = null)
    {
        _sshConfig = new SshConfigService(dataDirectory);
        ssh ??= new SshRunner();
        _remote = new RemoteCollectionService(dataDirectory, ssh);
        _restore = new RemoteRestoreService(ssh);
        _profilesDirectory = Path.Combine(dataDirectory, "remote-profiles");
        ReloadHosts();
    }

    private void ReloadHosts()
    {
        if (_sshConfig is null || _isBusy) return;
        var previous = HostSelector.SelectedItem as string;
        var previousConfig = _configPath;
        try
        {
            var settings = _sshConfig.LoadSourceSettings();
            var source = settings.Sources.FirstOrDefault(item => item.Id == settings.SelectedSourceId) ?? settings.Sources[0];
            _configPath = SshConfigService.ExpandHome(source.Path);
            var hosts = _sshConfig.LoadDocument(source).HostBlocks
                .Select(block => RemoteCollectionService.ConnectableAlias(block.HostAlias))
                .OfType<string>()
                .Distinct()
                .ToList();

            if (_configPath != previousConfig || !hosts.SequenceEqual(HostSelector.Items.Cast<string>()))
            {
                HostSelector.ItemsSource = hosts;
                HostSelector.SelectedItem = previous is not null && hosts.Contains(previous) ? previous : hosts.FirstOrDefault();
                if (_configPath != previousConfig) Disconnect();
            }

            ConnectButton.IsEnabled = HostSelector.SelectedItem is not null;
            if (_target is null)
            {
                ConnectionText.Text = $"Hosts from {_configPath}";
                PlaceholderText.Text = hosts.Count == 0
                    ? "No hosts in the selected SSH config. Add one in the SSH Config tab."
                    : "Choose a host and connect to find its settings. Login must work with an SSH key or agent.";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ConnectionText.Text = $"Could not read SSH config: {ex.Message}";
        }
    }

    private void Disconnect()
    {
        _target = null;
        _host = null;
        _rows = [];
        _collectedDirectory = null;
        RemoteProfilesList.ItemsSource = null;
        RemoteItemsList.ItemsSource = null;
        ConnectedPanel.Visibility = Visibility.Collapsed;
        PlaceholderText.Visibility = Visibility.Visible;
        ResultText.Visibility = Visibility.Collapsed;
        OpenFolderButton.IsEnabled = false;
        HideRestore();
    }

    private void HostSelector_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_target is not null && !Equals(HostSelector.SelectedItem, _target.Alias))
        {
            Disconnect();
            ConnectionText.Text = "Host changed. Connect to continue.";
            PlaceholderText.Text = "Choose a host and connect to find its settings.";
        }

        ConnectButton.IsEnabled = HostSelector.SelectedItem is not null;
    }

    private async void Connect_OnClick(object sender, RoutedEventArgs e)
    {
        if (_remote is null || HostSelector.SelectedItem is not string alias) return;
        var target = new SshTarget(_configPath, alias);
        Disconnect();
        await RunBusyAsync($"Connecting to {alias}...", async () =>
        {
            var host = await _remote.ConnectAsync(target);
            var profiles = RemoteCollectionService.LoadProfiles(_profilesDirectory)
                .Where(profile => profile.Os.Equals(host.Os.ToString(), StringComparison.OrdinalIgnoreCase))
                .ToList();
            _target = target;
            _host = host;
            ConnectionText.Text = Connected(target, host);
            if (profiles.Count == 0)
            {
                PlaceholderText.Text = $"This is a {host.Os} host. Collecting {host.Os} settings is not supported yet.";
                return;
            }

            var states = await _remote.ProbeAsync(target, profiles);
            _rows = profiles.Select(profile => new RemoteProfileRow(profile, states)).ToList();
            RemoteProfilesList.ItemsSource = _rows;
            RemoteProfilesList.SelectedIndex = 0;
            PlaceholderText.Visibility = Visibility.Collapsed;
            ConnectedPanel.Visibility = Visibility.Visible;
            StatusChanged?.Invoke(this, $"Connected to {alias}: found settings for {_rows.Count(row => row.IsFound)} of {_rows.Count} profiles.");
        });
    }

    private async void Collect_OnClick(object sender, RoutedEventArgs e)
    {
        if (_remote is null || _target is null || _host is null) return;
        var selections = _rows
            .Where(row => row.IsSelected)
            .Select(row => new RemoteSelection(row.Profile, row.Items.Where(item => item.IsSelected).Select(item => item.Item).ToList()))
            .Where(selection => selection.Items.Count > 0)
            .ToList();
        if (selections.Count == 0)
        {
            ShowResult("Check at least one profile with a checked config item.");
            return;
        }

        var target = _target;
        var host = _host;
        await RunBusyAsync($"Collecting from {target.Alias}...", async () =>
        {
            var snapshots = await _remote.CollectAsync(target, host, selections);
            var saved = snapshots.Where(snapshot => snapshot.FileCount > 0).ToList();
            // Snapshot layout is <host>/<profile>/<snapshot>; open the host folder.
            _collectedDirectory = saved.Count > 0 ? Directory.GetParent(saved[0].Directory)?.Parent?.FullName : null;
            var lines = snapshots.SelectMany(snapshot => snapshot.Notes.Select(note => $"    {note}")
                .Prepend($"{snapshot.ProfileName}: {(snapshot.FileCount > 0 ? $"{snapshot.FileCount} files" : "nothing collected")}"));
            ShowResult(string.Join(Environment.NewLine, lines));
            ConnectionText.Text = Connected(target, host);
            StatusChanged?.Invoke(this, $"Collected {saved.Sum(snapshot => snapshot.FileCount)} files from {target.Alias}.");
        });
    }

    private static string Connected(SshTarget target, RemoteHost host) => $"Connected to {target.Alias}: {host.Description} ({host.HostName})";

    private void ShowRestore_OnClick(object sender, RoutedEventArgs e)
    {
        if (_remote is null || _target is null || RemoteProfilesList.SelectedItem is not RemoteProfileRow row) return;
        try
        {
            var snapshots = _remote.LoadSnapshots(row.Profile.Id);
            if (snapshots.Count == 0)
            {
                ShowResult($"No collected snapshot of {row.Name} yet. Collect one first.");
                return;
            }

            CollectPanel.Visibility = Visibility.Collapsed;
            RestorePanel.Visibility = Visibility.Visible;
            ItemsGroup.Header = $"Restore {row.Name} to {_target.Alias}";
            RestoreSnapshotSelector.ItemsSource = snapshots;
            // Prefer this host's own latest collection over a safety copy made before an earlier restore.
            RestoreSnapshotSelector.SelectedItem = snapshots.FirstOrDefault(item => !item.IsPreRestore && item.Manifest.HostAlias == _target.Alias)
                ?? snapshots.FirstOrDefault(item => !item.IsPreRestore) ?? snapshots[0];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            ShowResult($"Could not read snapshots: {ex.Message}");
        }
    }

    private void CloseRestore_OnClick(object sender, RoutedEventArgs e) => HideRestore();

    private void HideRestore()
    {
        _previewRequest++;
        RestorePanel.Visibility = Visibility.Collapsed;
        CollectPanel.Visibility = Visibility.Visible;
        ItemsGroup.Header = "Config items";
        RestoreSnapshotSelector.ItemsSource = null;
        RestoreItemsList.ItemsSource = null;
        RestoreButton.IsEnabled = false;
    }

    private async void RestoreSnapshotSelector_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RestoreSnapshotSelector.SelectedItem is not RemoteSnapshot) return;
        await PreviewRestoreAsync();
    }

    private async Task PreviewRestoreAsync(string? previousResult = null)
    {
        if (_restore is null || _target is null || RemoteProfilesList.SelectedItem is not RemoteProfileRow row
            || RestoreSnapshotSelector.SelectedItem is not RemoteSnapshot snapshot) return;
        var request = ++_previewRequest;
        var target = _target;
        RestoreItemsList.ItemsSource = null;
        RestoreButton.IsEnabled = false;
        RestoreSnapshotSelector.IsEnabled = false;
        RestoreDetailText.Text = $"Comparing the snapshot with {target.Alias}...";
        try
        {
            var changes = await _restore.RunAsync(target, row.Profile, snapshot, row.Profile.ConfigItems.Select(item => item.Id).ToList(), apply: false);
            if (request != _previewRequest) return;
            var rows = row.Profile.ConfigItems
                .Select(item => new RestoreItemRow(item, changes.Where(change => change.ItemId == item.Id).ToList()))
                .Where(item => item.Changes.Count > 0)
                .ToList();
            RestoreItemsList.ItemsSource = rows;
            var pending = changes.Where(change => change.State != RestoreState.Unchanged).Select(Describe).ToList();
            var preview = pending.Count == 0
                ? "The host already matches this snapshot."
                : "Restoring would change:" + Environment.NewLine + string.Join(Environment.NewLine, pending);
            RestoreDetailText.Text = previousResult is null ? preview : previousResult + Environment.NewLine + Environment.NewLine + preview;
            RestoreButton.IsEnabled = rows.Any(item => item.IsSelected);
        }
        catch (Exception ex) when (IsRemoteError(ex))
        {
            if (request == _previewRequest) RestoreDetailText.Text = $"Could not compare: {ex.Message}";
        }
        finally
        {
            if (request == _previewRequest) RestoreSnapshotSelector.IsEnabled = true;
        }
    }

    private void RestoreSelection_OnChanged(object sender, RoutedEventArgs e) =>
        RestoreButton.IsEnabled = RestoreItemsList.Items.Cast<RestoreItemRow>().Any(item => item.IsSelected);

    private async void Restore_OnClick(object sender, RoutedEventArgs e)
    {
        if (_remote is null || _restore is null || _target is null || _host is null
            || RemoteProfilesList.SelectedItem is not RemoteProfileRow row
            || RestoreSnapshotSelector.SelectedItem is not RemoteSnapshot snapshot) return;
        var selected = RestoreItemsList.Items.Cast<RestoreItemRow>().Where(item => item.IsSelected).ToList();
        if (selected.Count == 0) return;

        var target = _target;
        var host = _host;
        var writes = selected.SelectMany(item => item.Changes).Where(change => change.WillWrite).ToList();
        var answer = ConfirmRestore(
            $"Write {writes.Count} change(s) to {target.Alias} ({host.HostName})?\n\n" +
            $"From: {snapshot.DisplayName}\n\n" +
            "Back up the current remote settings first?\n\n" +
            "Yes = back up then restore\nNo = restore without backup\nCancel = abort");
        if (answer is not (MessageBoxResult.Yes or MessageBoxResult.No)) return;

        await RunBusyAsync($"Restoring {row.Name} to {target.Alias}...", async () =>
        {
            var items = selected.Select(item => item.Item).ToList();
            var ids = items.Select(item => item.Id).ToList();
            if (answer == MessageBoxResult.Yes)
            {
                var backups = await _remote.CollectAsync(target, host, [new RemoteSelection(row.Profile, items)], RemoteSnapshot.PreRestoreComment);
                EnsureBackedUp(backups[0], writes);
            }

            var results = await _restore.RunAsync(target, row.Profile, snapshot, ids, apply: true);
            var failed = results.Where(change => change.State == RestoreState.Error).ToList();
            var summary = $"Restored {results.Count(change => change.WillWrite)} change(s) to {target.Alias}"
                + (failed.Count > 0 ? $", {failed.Count} failed:{Environment.NewLine}{string.Join(Environment.NewLine, failed.Select(Describe))}" : ".")
                + (row.Profile.RestoreNote is { } note ? Environment.NewLine + note : "");
            ConnectionText.Text = Connected(target, host);
            StatusChanged?.Invoke(this, summary.Split('\n')[0].Trim());
            await PreviewRestoreAsync(summary);
        });
    }

    /// <summary>Stops the restore if any file about to be overwritten is not in the safety copy.</summary>
    private static void EnsureBackedUp(CollectedSnapshot backup, IReadOnlyList<RestoreChange> writes)
    {
        var overwritten = writes.Where(change => change.State == RestoreState.Changed).ToList();
        var saved = backup.FileCount == 0 ? [] : JsonSerializer.Deserialize<BackupManifest>(
            File.ReadAllText(Path.Combine(backup.Directory, "manifest.json")))!.Files
            .Select(file => (file.ConfigItemId, file.BackupPath)).ToHashSet();
        var missing = overwritten.Where(change => !saved.Contains((change.ItemId, change.BackupPath))).ToList();
        if (missing.Count > 0)
        {
            throw new IOException($"Nothing was written: {missing.Count} file(s) could not be backed up first, e.g. {missing[0].Destination}.");
        }
    }

    private static string Describe(RestoreChange change) =>
        $"{change.State.ToString().ToLowerInvariant(),-8} {change.Destination}{(change.Message is null ? "" : $"  ({change.Message})")}";

    private static bool IsRemoteError(Exception ex) => ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException
        or InvalidDataException or System.ComponentModel.Win32Exception;

    private async Task RunBusyAsync(string message, Func<Task> action)
    {
        _isBusy = true;
        ConnectButton.IsEnabled = false;
        HostSelector.IsEnabled = false;
        ConnectedPanel.IsEnabled = false;
        ConnectionText.Text = message;
        StatusChanged?.Invoke(this, message);
        try
        {
            await action();
        }
        catch (Exception ex) when (IsRemoteError(ex))
        {
            ConnectionText.Text = ex.Message;
            StatusChanged?.Invoke(this, $"Remote action failed: {ex.Message}");
        }
        finally
        {
            _isBusy = false;
            ConnectButton.IsEnabled = HostSelector.SelectedItem is not null;
            HostSelector.IsEnabled = true;
            ConnectedPanel.IsEnabled = true;
            OpenFolderButton.IsEnabled = _collectedDirectory is not null;
        }
    }

    private void ShowResult(string text)
    {
        ResultText.Text = text;
        ResultText.Visibility = Visibility.Visible;
    }

    private void RemoteProfilesList_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        HideRestore();
        RemoteItemsList.ItemsSource = (RemoteProfilesList.SelectedItem as RemoteProfileRow)?.Items;
    }

    private void OpenFolder_OnClick(object sender, RoutedEventArgs e)
    {
        if (_collectedDirectory is null || !Directory.Exists(_collectedDirectory)) return;
        Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{_collectedDirectory}\"", UseShellExecute = true });
    }

    private void OpenSshConfig_OnClick(object sender, RoutedEventArgs e)
    {
        OpenSshConfigRequested?.Invoke(this, EventArgs.Empty);
    }
}
