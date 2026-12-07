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
    private string _profilesDirectory = string.Empty;
    private string _configPath = string.Empty;
    private SshTarget? _target;
    private RemoteHost? _host;
    private List<RemoteProfileRow> _rows = [];
    private string? _collectedDirectory;
    private bool _isBusy;

    public event EventHandler? OpenSshConfigRequested;
    public event EventHandler<string>? StatusChanged;

    public RemoteView()
    {
        InitializeComponent();
        // Hosts may have been edited in the SSH Config tab since the last visit.
        IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) ReloadHosts(); };
    }

    public void Initialize(string dataDirectory, ISshRunner? ssh = null)
    {
        _sshConfig = new SshConfigService(dataDirectory);
        _remote = new RemoteCollectionService(dataDirectory, ssh ?? new SshRunner());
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
            ConnectionText.Text = $"Connected to {alias}: {host.Description}";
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
            ConnectionText.Text = $"Connected to {target.Alias}: {host.Description}";
            StatusChanged?.Invoke(this, $"Collected {saved.Sum(snapshot => snapshot.FileCount)} files from {target.Alias}.");
        });
    }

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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException
            or InvalidDataException or System.ComponentModel.Win32Exception)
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
