using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using Tristin.MCPManager.Core.Models;

namespace Tristin.MCPManager.Core.Mcp;

/// <summary>
/// Reads connection state from the Coplay server's local management API.
/// </summary>
public sealed class CoplayMcpClient : IDisposable
{
    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(5) };

    private readonly Uri _serverEndpoint;

    public CoplayMcpClient(Uri serverEndpoint) => _serverEndpoint = serverEndpoint;

    public async Task<IReadOnlyList<CoplayUnityInstance>> ListInstancesAsync(
        CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync(new Uri(_serverEndpoint, "api/instances"), cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var payload = await JsonSerializer.DeserializeAsync<InstancesResponse>(stream, cancellationToken: cancellationToken);
        return payload?.Instances ?? [];
    }

    public void Dispose() => _httpClient.Dispose();

    private sealed class InstancesResponse
    {
        [System.Text.Json.Serialization.JsonPropertyName("instances")]
        public List<CoplayUnityInstance> Instances { get; init; } = [];
    }
}

/// <summary>
/// Describes a Unity Editor session registered with the Coplay server.
/// </summary>
public sealed class CoplayUnityInstance
{
    [System.Text.Json.Serialization.JsonPropertyName("project")]
    public string Project { get; init; } = string.Empty;

    [System.Text.Json.Serialization.JsonPropertyName("hash")]
    public string? Hash { get; init; }

    public bool Matches(EditorInstance editor, IEnumerable<EditorInstance> editors)
    {
        if (!string.IsNullOrWhiteSpace(Hash) && Hash != "default")
        {
            // Coplay hashes Unity's Application.dataPath, including the Assets suffix.
            var assets = Path.Combine(editor.ProjectPath, "Assets").Replace('\\', '/');
            var digest = SHA1.HashData(Encoding.UTF8.GetBytes(assets));
            return string.Equals(Hash, Convert.ToHexString(digest.AsSpan(0, 8)), StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(Project, editor.ProjectName, StringComparison.OrdinalIgnoreCase)
            && editors.Count(item => string.Equals(item.ProjectName, Project, StringComparison.OrdinalIgnoreCase)) == 1;
    }
}
