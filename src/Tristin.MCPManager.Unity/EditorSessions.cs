using Tristin.MCPManager.Core.Mcp;
using Tristin.MCPManager.Core.Models;

namespace Tristin.MCPManager.Unity;

/// <summary>Serializes package operations per project on the caller's UI context.</summary>
public sealed class EditorSessions(UnityPackageConnector connector)
{
    private readonly Dictionary<string, Task> _operations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _conflicts = new(StringComparer.OrdinalIgnoreCase);

    public event Action? Changed;

    public bool IsBusy(EditorInstance editor) => _operations.ContainsKey(editor.ProjectPath);

    public Task DrainAsync() => Task.WhenAll(_operations.Values.ToArray());

    public Task<IReadOnlyList<string>> RecoverAsync(CancellationToken token = default)
        => connector.RecoverPendingAsync(token, (path, error) => _conflicts[path] = error);

    public Task<bool> DisconnectAsync(EditorInstance editor)
        => connector.DisconnectAsync(editor);

    public async Task ChangeAsync(EditorInstance target, bool connect, CancellationToken token)
    {
        if (_operations.ContainsKey(target.ProjectPath))
            return;

        target.State = connect ? EditorState.Connecting : EditorState.Disconnecting;
        target.ErrorMessage = null;
        var progress = new Progress<(int percent, string message)>(update =>
        {
            if (target.State == EditorState.Connecting)
                target.Progress = update.message;
        });
        var operation = connect
            ? connector.ConnectAsync(target, progress, token)
            : connector.DisconnectAsync(target, token);
        _operations.Add(target.ProjectPath, operation);
        Changed?.Invoke();
        try
        {
            if (!await operation)
            {
                target.State = EditorState.Error;
                return;
            }
            _conflicts.Remove(target.ProjectPath);
            target.State = connect ? EditorState.WaitingForCoplay : EditorState.Available;
            if (!connect)
                UnityWindowActivator.ActivateUnityWindow(target.ProcessId);
        }
        finally
        {
            _operations.Remove(target.ProjectPath);
            target.Progress = null;
            Changed?.Invoke();
        }
    }

    public void Update(IReadOnlyCollection<EditorInstance> editors, IReadOnlyList<CoplayUnityInstance> connected)
    {
        foreach (var editor in editors)
        {
            if (_operations.ContainsKey(editor.ProjectPath) || editor.State == EditorState.Error)
                continue;
            if (_conflicts.TryGetValue(editor.ProjectPath, out var error))
            {
                editor.State = EditorState.Error;
                editor.ErrorMessage = error;
                continue;
            }
            if (!UnityManifestManager.HasBackup(editor.ProjectPath))
            {
                editor.State = EditorState.Available;
                continue;
            }
            editor.State = connected.Any(instance => instance.Matches(editor, editors))
                ? EditorState.Connected
                : EditorState.WaitingForCoplay;
        }
    }
}
