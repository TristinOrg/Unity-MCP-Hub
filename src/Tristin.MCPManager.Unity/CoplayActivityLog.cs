using System.Text;
using System.Text.Json;

namespace Tristin.MCPManager.Unity;

/// <summary>Reads the recent tool activity written by Coplay inside the Unity project.</summary>
public sealed record ActivityEntry(string Summary, string Details, bool Failed, bool IsChange);

public sealed class CoplayActivityLog
{
    private const int MaxReadBytes = 256 * 1024;
    private const int MaxEntries = 60;

    private readonly List<ActivityEntry> _entries = [];
    private long _offset;
    private DateTime _lastWrite;
    private byte[] _anchor = [];
    private readonly string _path;

    public CoplayActivityLog(string projectPath)
    {
        _path = Path.Combine(projectPath, "Assets", "UnityMCP", "Log", "mcp.log");
    }

    public IReadOnlyList<ActivityEntry> Entries => _entries;

    public async Task<bool> RefreshAsync(CancellationToken token)
    {
        var file = new FileInfo(_path);
        if (!file.Exists)
        {
            var changed = _entries.Count > 0;
            _entries.Clear();
            _offset = 0;
            _anchor = [];
            return changed;
        }
        if (file.Length == _offset && file.LastWriteTimeUtc == _lastWrite)
            return false;

        await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
        var length = stream.Length;
        var append = length > _offset && length - _offset <= MaxReadBytes && _offset > 0;
        if (append)
        {
            // Coplay rotates by rewriting the same file with the most recent half.
            stream.Position = _offset - _anchor.Length;
            var check = new byte[_anchor.Length];
            await stream.ReadExactlyAsync(check, token);
            append = check.AsSpan().SequenceEqual(_anchor);
        }

        var start = append ? _offset : Math.Max(0, length - MaxReadBytes);
        stream.Position = start;
        var bytes = new byte[(int)(length - start)];
        await stream.ReadExactlyAsync(bytes, token);
        var end = Array.LastIndexOf(bytes, (byte)'\n') + 1;
        var lines = Encoding.UTF8.GetString(bytes, 0, end).Split('\n');
        var recent = lines.Skip(!append && start > 0 ? 1 : 0).Reverse()
            .Select(FormatEntry).OfType<ActivityEntry>().Take(MaxEntries).ToList();
        if (!append)
            _entries.Clear();
        _entries.InsertRange(0, recent);
        if (_entries.Count > MaxEntries)
            _entries.RemoveRange(MaxEntries, _entries.Count - MaxEntries);
        _offset = start + end;
        _anchor = bytes[Math.Max(0, end - 128)..end];
        _lastWrite = file.LastWriteTimeUtc;
        return !append || recent.Count > 0;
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
