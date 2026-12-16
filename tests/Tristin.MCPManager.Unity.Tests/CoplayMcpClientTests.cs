using Tristin.MCPManager.Core.Models;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Tristin.MCPManager.Core.Mcp;

namespace Tristin.MCPManager.Unity.Tests;

/// <summary>
/// Verifies Coplay management API response handling.
/// </summary>
public sealed class CoplayMcpClientTests
{
    [Fact]
    public async Task ListInstancesAsync_DeserializesLowercaseInstancesProperty()
    {
        var port = ReservePort();
        var endpoint = new Uri($"http://127.0.0.1:{port}/");
        using HttpListener listener = new();
        listener.Prefixes.Add(endpoint.AbsoluteUri);
        listener.Start();

        var responseTask = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            var payload = Encoding.UTF8.GetBytes(
                "{\"success\":true,\"instances\":[{\"project\":\"ChatRoom.Unity\"}]}");
            context.Response.ContentLength64 = payload.Length;
            await context.Response.OutputStream.WriteAsync(payload);
            context.Response.Close();
        });

        using CoplayMcpClient client = new(endpoint);
        var instances = await client.ListInstancesAsync();
        await responseTask;

        var instance = Assert.Single(instances);
        Assert.Equal("ChatRoom.Unity", instance.Project);
    }

    [Fact]
    public void MatchesDistinguishesSameNamedProjects()
    {
        var first = new EditorInstance { ProjectName = "Demo", ProjectPath = "D:/A/Demo", ProcessId = 1, Version = "1" };
        var second = new EditorInstance { ProjectName = "Demo", ProjectPath = "D:/B/Demo", ProcessId = 2, Version = "1" };
        var instance = new CoplayUnityInstance { Project = "Demo", Hash = "6a87886b72a9100d" };
        Assert.True(instance.Matches(first, [first, second]));
        Assert.False(instance.Matches(second, [first, second]));
        var legacy = new CoplayUnityInstance { Project = "Demo" };
        Assert.False(legacy.Matches(first, [first, second]));
        Assert.True(legacy.Matches(first, [first]));
    }

    private static int ReservePort()
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
