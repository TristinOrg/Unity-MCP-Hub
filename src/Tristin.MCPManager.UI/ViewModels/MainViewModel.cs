using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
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
    private readonly EditorSessions _sessions;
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

    [ObservableProperty]
    private bool _minimizeToTray;

    private readonly Dictionary<EditorInstance, CoplayActivityLog> _activityLogs = [];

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
        if (SelectedEditor == null || !_activityLogs.TryGetValue(SelectedEditor, out var log) || log.Entries.Count == 0)
        {
            VisibleEntries = [];
            LogText = SelectedEditor == null ? "Select a Unity Editor to see its Coplay activity."
                : _activityLogs.ContainsKey(SelectedEditor) ? "Waiting for the first tool call…" : "Connect to see live activity.";
            return;
        }
        var entries = log.Entries.Where(entry =>
            (ActivityFilter == 0 || ActivityFilter == 1 && entry.IsChange || ActivityFilter == 2 && entry.Failed)
            && (entry.Summary.Contains(SearchText, StringComparison.OrdinalIgnoreCase)
                || entry.Details.Contains(SearchText, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (!VisibleEntries.SequenceEqual(entries))
            VisibleEntries = entries;
        LogText = VisibleEntries.Count == 0 ? "No matching activity." : string.Empty;
    }

    [ObservableProperty]
    private string? _startupError;

    private Task _monitor = Task.CompletedTask;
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
        _sessions = new EditorSessions(new UnityPackageConnector(_packageCache, new InjectionRecoveryStore()));
        _sessions.Changed += RefreshCommands;
        _coplayServer = new CoplayMcpServer(CoplayEndpoint, line => AppendLog($"[Coplay] {line}"));
        _coplayClient = new CoplayMcpClient(CoplayEndpoint);
        _mcpProxy     = new HttpMcpReverseProxy();

        ScanEditorsCommand = new AsyncRelayCommand(ScanEditorsAsync, () => !IsScanning && _shutdownStarted == 0);
        ConnectCommand = new AsyncRelayCommand(() => _sessions.ChangeAsync(SelectedEditor!, true, _cts.Token), CanConnect,
            AsyncRelayCommandOptions.AllowConcurrentExecutions);
        DisconnectCommand = new AsyncRelayCommand(() => _sessions.ChangeAsync(SelectedEditor!, false, _cts.Token), CanDisconnect,
            AsyncRelayCommandOptions.AllowConcurrentExecutions);
    }

    public Task StartAsync() => _startup = InitializeAsync();

    private async Task InitializeAsync()
    {
        try
        {
            foreach (var projectPath in await _sessions.RecoverAsync(_cts.Token))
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
        FilterActivity();
        ConnectCommand.NotifyCanExecuteChanged();
        DisconnectCommand.NotifyCanExecuteChanged();
    }

    private void RefreshCommands()
    {
        foreach (var editor in _activityLogs.Keys.ToArray())
        {
            if (_shutdownStarted != 0 || !EditorInstances.Contains(editor) ||
                editor.State is EditorState.Available or EditorState.Error)
            {
                _activityLogs[editor].Dispose();
                _activityLogs.Remove(editor);
            }
        }
        if (_shutdownStarted == 0)
        {
            foreach (var editor in EditorInstances)
            {
                if (_activityLogs.ContainsKey(editor) || editor.State is not
                    (EditorState.Connecting or EditorState.WaitingForCoplay or EditorState.Connected))
                    continue;
                try
                {
                    var log = new CoplayActivityLog(editor.ProcessId);
                    log.Changed += FilterActivity;
                    _activityLogs.Add(editor, log);
                }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
                {
                    AppendLog($"Activity unavailable: {ex.Message}");
                }
            }
        }
        FilterActivity();
        ConnectCommand.NotifyCanExecuteChanged();
        DisconnectCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsScanningChanged(bool value) => ScanEditorsCommand.NotifyCanExecuteChanged();

    private bool CanConnect() => SelectedEditor is { } editor && CanConnectEditor(editor);

    private bool CanConnectEditor(EditorInstance editor)
        => _shutdownStarted == 0 && _ready
           && !_sessions.IsBusy(editor)
           && (editor.State == EditorState.Available
               || editor.State == EditorState.Error && !UnityManifestManager.HasBackup(editor.ProjectPath));

    private bool CanDisconnect() => SelectedEditor is { } editor && CanDisconnectEditor(editor);

    private bool CanDisconnectEditor(EditorInstance editor)
        => _shutdownStarted == 0
           && editor is { State: EditorState.Connected or EditorState.WaitingForCoplay or EditorState.Error }
           && !_sessions.IsBusy(editor)
           && UnityManifestManager.HasBackup(editor.ProjectPath);

    public async Task<object> ControlAsync(string command, string? target)
    {
        if (_shutdownStarted != 0)
            throw new InvalidOperationException("Hub is shutting down.");
        await _startup;
        while (IsScanning)
            await Task.Delay(50, _cts.Token);
        await ScanEditorsAsync();
        _cts.Token.ThrowIfCancellationRequested();

        if (command == "list")
            return new { service = ServiceStatus, error = StartupError, endpoint = McpEndpoint, editors = EditorInstances.Select(Describe).ToArray() };

        if (target == "--all" && command is "connect" or "disconnect")
        {
            var editors = EditorInstances.ToArray();
            if (editors.Length == 0)
                throw new InvalidOperationException("No open Unity Editors.");
            var operations = editors.Select(editor => ControlEditorAsync(command, editor)).ToArray();
            return await Task.WhenAll(operations);
        }

        var matches = EditorInstances.Where(editor =>
            string.Equals(target, editor.ProjectPath, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(target, editor.ProjectName, StringComparison.OrdinalIgnoreCase) ||
            target == editor.ProcessId.ToString()).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException(matches.Length == 0
                ? "No matching Unity Editor. Run list to find an open project."
                : "Ambiguous target. Use the full project path or PID.");

        return await ControlEditorAsync(command, matches[0]);
    }

    private async Task<object> ControlEditorAsync(string command, EditorInstance editor)
    {
        if (command == "status")
            return Describe(editor);
        if (command is not ("connect" or "disconnect"))
            throw new ArgumentException("Unknown command.");

        var connect = command == "connect";
        if (_sessions.IsBusy(editor))
            throw new InvalidOperationException("Operation in progress. Check status.");
        if (connect && editor.State == EditorState.Connected ||
            !connect && editor.State == EditorState.Available)
            return Describe(editor);
        if (connect && editor.State != EditorState.WaitingForCoplay && !CanConnectEditor(editor))
            throw new InvalidOperationException(StartupError ?? editor.ErrorMessage ?? ServiceStatus);
        if (!connect && !CanDisconnectEditor(editor))
            throw new InvalidOperationException(editor.ErrorMessage ?? "No Hub-managed package to restore.");

        if (!connect || editor.State != EditorState.WaitingForCoplay)
            await _sessions.ChangeAsync(editor, connect, _cts.Token);

        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (connect && editor.State == EditorState.WaitingForCoplay && DateTime.UtcNow < deadline)
        {
            await Task.Delay(250, _cts.Token);
            if (!EditorInstances.Contains(editor))
                throw new InvalidOperationException("Unity Editor closed while connecting.");
        }
        if (editor.State == EditorState.Error)
            throw new InvalidOperationException($"{editor.ProjectName}: {editor.ErrorMessage ?? "Operation failed."}");
        return Describe(editor);
    }

    private static object Describe(EditorInstance editor) => new
    {
        pid = editor.ProcessId, project = editor.ProjectName, path = editor.ProjectPath,
        version = editor.Version, state = editor.State.ToString(), error = editor.ErrorMessage
    };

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
                if (!_sessions.IsBusy(previous) &&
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

        _sessions.Update(EditorInstances, connected);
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
        if (ScanEditorsCommand.ExecutionTask is { } scan)
            await scan;
        await _sessions.DrainAsync();
        foreach (var editor in EditorInstances.Where(editor => UnityManifestManager.HasBackup(editor.ProjectPath)))
        {
            try
            {
                await _sessions.DisconnectAsync(editor);
                UnityWindowActivator.ActivateUnityWindow(editor.ProcessId);
            }
            catch (Exception ex)
            {
                AppendLog($"[Error] Failed to restore {editor.ProjectName}: {ex.Message}");
            }
        }

        try { await _sessions.RecoverAsync(); }
        catch (Exception ex) { AppendLog($"[Recovery] {ex.Message}"); }
        _coplayClient.Dispose();
        _packageCache.Dispose();
        await _mcpProxy.DisposeAsync();
        await _coplayServer.DisposeAsync();
        _cts.Dispose();
    }
}
