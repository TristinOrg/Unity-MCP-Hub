using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Tristin.MCPManager.Unity;

/// <summary>One completed Coplay tool call.</summary>
public sealed record ActivityEntry(string Summary, string Details, bool Failed, bool IsChange);

/// <summary>Receives in-memory activity for a single editor process.</summary>
public sealed class CoplayActivityLog : IDisposable
{
    private readonly List<ActivityEntry> _entries = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly NamedPipeServerStream _pipe;

    public CoplayActivityLog(int processId)
    {
        _pipe = new NamedPipeServerStream($"Tristin.UnityMCPHub.{processId}", PipeDirection.In, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        _ = ReceiveAsync(_stop.Token);
    }

    public event Action? Changed;
    public IReadOnlyList<ActivityEntry> Entries => _entries;

    private async Task ReceiveAsync(CancellationToken token)
    {
        try
        {
            var pipe = _pipe;
            var buffer = new byte[256 * 1024 + 1];
            while (!token.IsCancellationRequested)
            {
                await pipe.WaitForConnectionAsync(token);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(2));
                    var count = 0;
                    while (count < buffer.Length)
                    {
                        var read = await pipe.ReadAsync(buffer.AsMemory(count), timeout.Token);
                        if (read == 0)
                            break;
                        count += read;
                    }
                    if (count == buffer.Length || token.IsCancellationRequested)
                        continue;
                    var entry = FormatEntry(Encoding.UTF8.GetString(buffer, 0, count));
                    if (entry == null)
                        continue;
                    _entries.Insert(0, entry);
                    if (_entries.Count > 60)
                        _entries.RemoveAt(60);
                    Changed?.Invoke();
                }
                catch (IOException) { }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                finally { if (!token.IsCancellationRequested) pipe.Disconnect(); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        catch (IOException) when (token.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _pipe.Dispose();
        _entries.Clear();
        Changed = null;
        _stop.Dispose();
    }

    private static ActivityEntry? FormatEntry(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;

        try
        {
            using var document = JsonDocument.Parse(line);
            var entry = document.RootElement;
            var tool = GetString(entry, "tool");
            if (string.IsNullOrEmpty(tool) || GetString(entry, "type") == "resource")
                return null;

            var timestamp = DateTimeOffset.TryParse(GetString(entry, "ts"), out var time)
                ? $"[{time.ToLocalTime():MM-dd HH:mm:ss}] "
                : string.Empty;
            var action = GetString(entry, "action");
            var status = GetString(entry, "status") switch
            {
                "SUCCESS" => "Succeeded",
                "ERROR" => "Failed",
                var other => other
            };
            entry.TryGetProperty("params", out var parameters);
            var target = GetString(parameters, "prefabPath") ?? GetString(parameters, "prefab_path")
                         ?? GetString(parameters, "assetPath") ?? GetString(parameters, "path")
                         ?? GetString(parameters, "target") ?? GetString(parameters, "name");
            var header = timestamp + DescribeOperation(tool, action);
            if (!string.IsNullOrEmpty(target))
                header += $" · {Shorten(target, 240)}";
            if (!string.IsNullOrEmpty(status))
                header += $" · {status}";

            var details = new List<string> { action == null ? $"Tool: {tool}" : $"Tool: {tool} / {action}" };
            var error = GetString(entry, "error");
            if (!string.IsNullOrWhiteSpace(error))
                details.Add($"Error: {Shorten(error, 300)}");

            if (parameters.ValueKind == JsonValueKind.Object)
            {
                foreach (var parameter in parameters.EnumerateObject().Where(parameter => parameter.Name != "action"))
                {
                    var value = parameter.Value.ValueKind == JsonValueKind.String
                        ? parameter.Value.GetString() ?? string.Empty
                        : parameter.Value.GetRawText();
                    details.Add($"{parameter.Name}: {Shorten(value, 180)}");
                }
            }

            var change = action is "create" or "modify" or "delete" or "duplicate" or "save"
                or "create_from_gameobject" or "modify_contents" or "save_prefab_stage"
                or "add" or "remove" or "set_property" or "move" or "rename" or "move_relative"
                || tool is "create_script" or "delete_script" or "apply_text_edits";
            return new ActivityEntry(header, string.Join(Environment.NewLine, details), status == "Failed", change);
        }
        catch (JsonException)
        {
            // The editor can be writing or rotating the file while it is being read.
            return null;
        }
    }

    private static string DescribeOperation(string tool, string? action)
        => (tool, action) switch
        {
            ("manage_prefabs", "create_from_gameobject") => "Create Prefab",
            ("manage_prefabs", "modify_contents") => "Edit Prefab contents",
            ("manage_prefabs", "open_prefab_stage") => "Open Prefab stage",
            ("manage_prefabs", "save_prefab_stage") => "Save Prefab stage",
            ("manage_prefabs", "close_prefab_stage") => "Close Prefab stage",
            ("manage_prefabs", "get_info") => "Inspect Prefab",
            ("manage_prefabs", "get_hierarchy") => "Read Prefab hierarchy",
            ("manage_gameobject", "create") => "Create GameObject",
            ("manage_gameobject", "modify") => "Edit GameObject",
            ("manage_gameobject", "delete") => "Delete GameObject",
            ("manage_gameobject", "duplicate") => "Duplicate GameObject",
            ("manage_components", "add") => "Add component",
            ("manage_components", "remove") => "Remove component",
            ("manage_components", "set_property") => "Set component property",
            ("manage_scene", "create") => "Create scene",
            ("manage_scene", "load") => "Load scene",
            ("manage_scene", "save") => "Save scene",
            (_, null) => tool.Replace('_', ' '),
            _ => $"{action.Replace('_', ' ')} ({tool.Replace('_', ' ')})"
        };

    private static string? GetString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Shorten(string value, int limit)
    {
        value = value.Replace("\r", " ").Replace("\n", " ");
        return value.Length <= limit ? value : value[..limit] + "…";
    }
}
