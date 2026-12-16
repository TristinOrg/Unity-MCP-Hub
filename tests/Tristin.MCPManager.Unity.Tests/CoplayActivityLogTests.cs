namespace Tristin.MCPManager.Unity.Tests;

public sealed class CoplayActivityLogTests
{
    [Fact]
    public async Task ReadsCompleteEntriesOnceAndHandlesRotation()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var directory = root.CreateSubdirectory("Assets/UnityMCP/Log");
            var path = Path.Combine(directory.FullName, "mcp.log");
            var log = new CoplayActivityLog(root.FullName);
            const string edit = """{"tool":"manage_prefabs","action":"modify_contents","params":{"prefabPath":"Assets/Demo.prefab"}}""";
            const string error = """{"tool":"manage_scene","action":"get_hierarchy","status":"ERROR","error":"Missing"}""";
            await File.WriteAllTextAsync(path, edit + "\n" + error[..10]);
            Assert.True(await log.RefreshAsync(default));
            Assert.True(Assert.Single(log.Entries).IsChange);
            await File.AppendAllTextAsync(path, error[10..] + "\n");
            Assert.True(await log.RefreshAsync(default));
            Assert.Equal(2, log.Entries.Count);
            Assert.True(log.Entries[0].Failed);
            Assert.Contains("Assets/Demo.prefab", log.Entries[1].Summary);
            Assert.False(await log.RefreshAsync(default));
            await File.WriteAllTextAsync(path, error + "\n");
            Assert.True(await log.RefreshAsync(default));
            Assert.False(Assert.Single(log.Entries).IsChange);
        }
        finally { root.Delete(true); }
    }
}
