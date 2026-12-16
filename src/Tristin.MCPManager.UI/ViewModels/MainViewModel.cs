using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tristin.MCPManager.Core.Mcp;
using Tristin.MCPManager.Core.Models;
using Tristin.MCPManager.Unity;

namespace Tristin.MCPManager.UI.ViewModels;

/// <summary>
/// Coordinates Unity discovery, Coplay package injection, and the Hub endpoints.
/// </summary>
public partial class MainViewModel : ObservableObject
{
    private static readonly Uri CoplayEndpoint = new("http://127.0.0.1:8080/");
    private static readonly Uri HubEndpoint    = new("http://127.0.0.1:9000/");

    private readonly UnityProcessDetector  _detector;
    private readonly UnityPackageConnector _connector;
    private readonly CoplayPackageCache    _packageCache;
    private readonly CoplayMcpServer       _coplayServer;
    private readonly CoplayMcpClient       _coplayClient;
    private readonly HttpMcpReverseProxy   _mcpProxy;
    private readonly CancellationTokenSource _cts = new();
    private int _shutdownStarted;

    [ObservableProperty]
    private ObservableCollection<EditorInstance> _editorInstances = [];

    [ObservableProperty]
    private EditorInstance? _selectedEditor;

    public string McpEndpoint => new Uri(HubEndpoint, "mcp").AbsoluteUri;

    [ObservableProperty]
    private string _logText = "Select a Unity Editor to see its Coplay activity.";

    [ObservableProperty]
    private bool _isActivityOpen;

    [ObservableProperty]
    private bool _closeToTray;

    private CoplayActivityLog? _activity;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private int _activityFilter;

    [ObservableProperty]
    private IReadOnlyList<ActivityEntry> _visibleEntries = [];

    partial void OnSearchTextChanged(string value) => FilterActivity();
    partial void OnActivityFilterChanged(int value) => FilterActivity();

    private void FilterActivity()
    {
        if (_activity == null || _activity.Entries.Count == 0)
            return;
        VisibleEntries = _activity.Entries.Where(entry =>
            (ActivityFilter == 0 || ActivityFilter == 1 && entry.IsChange || ActivityFilter == 2 && entry.Failed)
            && (entry.Summary.Contains(SearchText, StringComparison.OrdinalIgnoreCase)
                || entry.Details.Contains(SearchText, StringComparison.OrdinalIgnoreCase))).ToArray();
        LogText = VisibleEntries.Count == 0 ? "No matching activity." : string.Empty;
    }

    [ObservableProperty]
    private string? _startupError;

    private readonly Dictionary<string, Task> _operations = new(StringComparer.OrdinalIgnoreCase);
    private Task _monitor = Task.CompletedTask;
    private Task _activityMonitor = Task.CompletedTask;
    private Task _restart = Task.CompletedTask;
    private DateTime _nextRestart;
    private bool _ready;
    private Task _startup = Task.CompletedTask;

    [ObservableProperty]
    private string _serviceStatus = "Starting services…";

    [ObservableProperty]
    private bool _isScanning;

    public AsyncRelayCommand ScanEditorsCommand { get; }
    public AsyncRelayCommand ConnectCommand     { get; }
    public AsyncRelayCommand DisconnectCommand  { get; }

    public MainViewModel()
    {
        _detector     = new UnityProcessDetector();
        _packageCache = new CoplayPackageCache();
        _connector    = new UnityPackageConnector(_packageCache, new InjectionRecoveryStore());
        _coplayServer = new CoplayMcpServer(CoplayEndpoint, line => AppendLog($"[Coplay] {line}"));
        _coplayClient = new CoplayMcpClient(CoplayEndpoint);
        _mcpProxy     = new HttpMcpReverseProxy();

        ScanEditorsCommand = new AsyncRelayCommand(ScanEditorsAsync, () => !IsScanning && _shutdownStarted == 0);
        ConnectCommand = new AsyncRelayCommand(() => ChangeConnectionAsync(true), CanConnect,
            AsyncRelayCommandOptions.AllowConcurrentExecutions);
        DisconnectCommand = new AsyncRelayCommand(() => ChangeConnectionAsync(false), CanDisconnect,
            AsyncRelayCommandOptions.AllowConcurrentExecutions);
    }

    public Task StartAsync() => _startup = InitializeAsync();

    private async Task InitializeAsync()
    {
        _activityMonitor = WatchActivityAsync(_cts.Token);
        try
        {
            foreach (var projectPath in await _connector.RecoverPendingAsync(_cts.Token))
                AppendLog($"[Recovery] Restored package state after an unclean shutdown: {projectPath}");

            AppendLog("[Info] Starting official Coplay MCP server ...");
            await _coplayServer.StartAsync(_cts.Token);
            _cts.Token.ThrowIfCancellationRequested();
            await _mcpProxy.StartAsync(HubEndpoint, CoplayEndpoint, _cts.Token);
            AppendLog($"[Info] Unity MCP Hub ready at {McpEndpoint}");
        }
        catch (Exception ex)
        {
            StartupError = $"Startup failed: {ex.Message}";
            AppendLog($"[Error] Startup failed: {ex.Message}");
        }

        if (!_cts.IsCancellationRequested)
            _monitor = MonitorAsync(_cts.Token);
    }

    private async Task MonitorAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        try
        {
            do
            {
                await ScanEditorsAsync();
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    partial void OnSelectedEditorChanged(EditorInstance? value)
    {
        _activity = value == null ? null : new CoplayActivityLog(value.ProjectPath);
        VisibleEntries = [];
        LogText = value == null
            ? "Select a Unity Editor to see its Coplay activity."
            : $"Reading Coplay activity for {value.ProjectName}…";
        ConnectCommand.NotifyCanExecuteChanged();
        DisconnectCommand.NotifyCanExecuteChanged();
    }

    private void RefreshCommands()
    {
        ConnectCommand.NotifyCanExecuteChanged();
        DisconnectCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsScanningChanged(bool value) => ScanEditorsCommand.NotifyCanExecuteChanged();

    private bool CanConnect()
        => _shutdownStarted == 0 && _ready
           && SelectedEditor is { } editor
           && !_operations.ContainsKey(editor.ProjectPath)
           && (editor.State == EditorState.Available
               || editor.State == EditorState.Error && !UnityManifestManager.HasBackup(editor.ProjectPath));

    private bool CanDisconnect()
        => _shutdownStarted == 0
           && SelectedEditor is { State: EditorState.Connected or EditorState.WaitingForCoplay or EditorState.Error } editor
           && !_operations.ContainsKey(editor.ProjectPath)
           && UnityManifestManager.HasBackup(editor.ProjectPath);

    private async Task ScanEditorsAsync()
    {
        if (IsScanning || _shutdownStarted != 0)
            return;

        try
        {
            IsScanning = true;
            var token = _cts.Token;
            var detected = await Task.Run(() => _detector.DetectAsync(token), token);
            token.ThrowIfCancellationRequested();
            var selected = SelectedEditor;
            foreach (var previous in EditorInstances.ToArray())
            {
                if (!_operations.ContainsKey(previous.ProjectPath) &&
                    !detected.Any(item => item.ProcessId == previous.ProcessId && item.ProjectPath == previous.ProjectPath))
                    EditorInstances.Remove(previous);
            }
            foreach (var editor in detected)
            {
                if (!EditorInstances.Any(item => string.Equals(item.ProjectPath, editor.ProjectPath, StringComparison.OrdinalIgnoreCase)))
                    EditorInstances.Add(editor);
            }
            SelectedEditor = EditorInstances.FirstOrDefault(item => item.ProjectPath == selected?.ProjectPath)
                ?? EditorInstances.FirstOrDefault();

            await UpdateConnectionStatesAsync();
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppendLog($"[Error] Scan failed: {ex.Message}");
        }
        finally
        {
            IsScanning = false;
        }
    }

    private async Task ChangeConnectionAsync(bool connect)
    {
        if (SelectedEditor is not { } target || _operations.ContainsKey(target.ProjectPath))
            return;

        target.State = connect ? EditorState.Connecting : EditorState.Disconnecting;
        target.ErrorMessage = null;
        var progress = new Progress<(int percent, string message)>(update =>
        {
            if (target.State == EditorState.Connecting)
                target.Progress = update.message;
        });
        var operation = connect
            ? _connector.ConnectAsync(target, progress, _cts.Token)
            : _connector.DisconnectAsync(target, _cts.Token);
        _operations.Add(target.ProjectPath, operation);
        RefreshCommands();
        try
        {
            if (!await operation)
            {
                target.State = EditorState.Error;
                return;
            }
            target.State = connect ? EditorState.WaitingForCoplay : EditorState.Available;
            if (!connect)
                UnityWindowActivator.ActivateUnityWindow(target.ProcessId);
        }
        finally
        {
            _operations.Remove(target.ProjectPath);
            target.Progress = null;
            RefreshCommands();
        }
    }

    private async Task UpdateConnectionStatesAsync()
    {
        IReadOnlyList<CoplayUnityInstance> connected;
        try
        {
            connected = await _coplayClient.ListInstancesAsync(_cts.Token);
            _ready = StartupError == null;
            ServiceStatus = StartupError == null ? "Hub online · Coplay online" : "Hub unavailable";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            _ready = false;
            ServiceStatus = "Coplay unavailable · retrying";
            if (!_cts.IsCancellationRequested && StartupError == null && _restart.IsCompleted && DateTime.UtcNow >= _nextRestart)
                _restart = RestartServerAsync(_cts.Token);
            connected = [];
        }

        foreach (var editor in EditorInstances)
        {
            if (_operations.ContainsKey(editor.ProjectPath) || editor.State == EditorState.Error)
                continue;
            if (!UnityManifestManager.HasBackup(editor.ProjectPath))
            {
                editor.State = EditorState.Available;
                continue;
            }
            editor.State = connected.Any(instance => instance.Matches(editor, EditorInstances))
                ? EditorState.Connected
                : EditorState.WaitingForCoplay;
        }
        RefreshCommands();
    }

    private async Task RestartServerAsync(CancellationToken token)
    {
        try
        {
            await _coplayServer.StartAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppendLog($"[Recovery] {ex.Message}");
        }
        finally { _nextRestart = DateTime.UtcNow.AddSeconds(15); }
    }

    private static void AppendLog(string line) => Trace.WriteLine(line);

    private async Task WatchActivityAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                if (!IsActivityOpen || SelectedEditor is not { } editor)
                    continue;

                var reader = _activity;
                if (reader == null)
                    continue;
                try
                {
                    var changed = await reader.RefreshAsync(cancellationToken);
                    if (_activity != reader || cancellationToken.IsCancellationRequested)
                        continue;
                    if (reader.Entries.Count == 0)
                    {
                        VisibleEntries = [];
                        LogText = $"No activity for {editor.ProjectName}. Enable Log Record in Unity under Coplay → Advanced, then run an MCP tool.";
                    }
                    else if (changed || VisibleEntries.Count == 0)
                        FilterActivity();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (_activity == reader)
                    {
                        VisibleEntries = [];
                        LogText = $"Could not read activity for {editor.ProjectName}. {ex.Message}";
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    /// <summary>
    /// Restores injected projects and stops all Hub-owned processes and listeners.
    /// </summary>
    public async Task ShutdownAsync()
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0)
            return;

        _cts.Cancel();
        RefreshCommands();
        await _startup;
        await _monitor;
        await _restart;
        await _activityMonitor;
        if (ScanEditorsCommand.ExecutionTask is { } scan)
            await scan;
        await Task.WhenAll(_operations.Values.ToArray());
        foreach (var editor in EditorInstances.Where(editor => UnityManifestManager.HasBackup(editor.ProjectPath)))
        {
            try
            {
                await _connector.DisconnectAsync(editor);
                UnityWindowActivator.ActivateUnityWindow(editor.ProcessId);
            }
            catch (Exception ex)
            {
                AppendLog($"[Error] Failed to restore {editor.ProjectName}: {ex.Message}");
            }
        }

        try { await _connector.RecoverPendingAsync(); }
        catch (Exception ex) { AppendLog($"[Recovery] {ex.Message}"); }
        _coplayClient.Dispose();
        _packageCache.Dispose();
        await _mcpProxy.DisposeAsync();
        await _coplayServer.DisposeAsync();
        _cts.Dispose();
    }
}
