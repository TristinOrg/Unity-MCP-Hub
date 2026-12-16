using System.IO.Pipes;
using System.Text;

namespace Tristin.MCPManager.Unity.Tests;

public sealed class CoplayActivityLogTests
{
    [Fact]
    public async Task ActivityIsIsolatedAndExpiresWithTheConnection()
    {
        var id = Environment.ProcessId;
        using var other = new CoplayActivityLog(id + 1000000);
        using (var log = new CoplayActivityLog(id))
        {
            var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            log.Changed += () => received.TrySetResult();
            await using (var client = new NamedPipeClientStream(".", $"Tristin.UnityMCPHub.{id}", PipeDirection.Out))
            {
                await client.ConnectAsync(2000);
                const string edit = """{"tool":"manage_prefabs","action":"modify_contents","params":{"prefabPath":"Assets/Demo.prefab"}}""";
                await client.WriteAsync(Encoding.UTF8.GetBytes(edit));
            }
            await received.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var entry = Assert.Single(log.Entries);
            Assert.True(entry.IsChange);
            Assert.Contains("Assets/Demo.prefab", entry.Summary);
            Assert.Empty(other.Entries);
        }
        using var next = new CoplayActivityLog(id);
        Assert.Empty(next.Entries);
    }
}
