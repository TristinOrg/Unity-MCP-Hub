using System.Text.Json.Nodes;

namespace Tristin.MCPManager.Unity.Tests;

/// <summary>
/// Verifies reversible Unity package-state transactions.
/// </summary>
public sealed class UnityManifestManagerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"unity-mcp-hub-tests-{Guid.NewGuid():N}");

    [Fact]
    public async Task RestoreAsync_RestoresExistingManifestAndLockFile()
    {
        var projectPath = CreateProject("{\"dependencies\":{\"original\":\"1.0.0\"}}", "{\"dependencies\":{\"original\":{}}}");
        var coplayPath  = CreatePackage("coplay");

        await UnityManifestManager.BackupAsync(projectPath);
        await UnityManifestManager.InjectDependenciesAsync(projectPath, coplayPath);
        await File.WriteAllTextAsync(UnityManifestManager.GetLockPath(projectPath), "mutated");

        Assert.True(await UnityManifestManager.RestoreAsync(projectPath));
        Assert.Equal("{\"dependencies\":{\"original\":\"1.0.0\"}}", await File.ReadAllTextAsync(UnityManifestManager.GetManifestPath(projectPath)));
        Assert.Equal("{\"dependencies\":{\"original\":{}}}", await File.ReadAllTextAsync(UnityManifestManager.GetLockPath(projectPath)));
        Assert.False(UnityManifestManager.HasBackup(projectPath));
    }

    [Fact]
    public async Task RestoreAsync_RemovesLockFileWhenOriginallyMissing()
    {
        var projectPath = CreateProject("{\"dependencies\":{}}");
        var coplayPath  = CreatePackage("coplay");

        await UnityManifestManager.BackupAsync(projectPath);
        await UnityManifestManager.InjectDependenciesAsync(projectPath, coplayPath);
        await File.WriteAllTextAsync(UnityManifestManager.GetLockPath(projectPath), "generated");

        Assert.True(await UnityManifestManager.RestoreAsync(projectPath));
        Assert.False(File.Exists(UnityManifestManager.GetLockPath(projectPath)));
    }

    [Fact]
    public async Task RestoreAsync_PreservesManifestBytesExactly()
    {
        var projectPath  = CreateProject("{\"dependencies\":{}}");
        var manifestPath = UnityManifestManager.GetManifestPath(projectPath);
        var original     = new byte[] { 0xEF, 0xBB, 0xBF }
            .Concat(System.Text.Encoding.UTF8.GetBytes("{\r\n  \"dependencies\": {}\r\n}\r\n"))
            .ToArray();
        var coplayPath = CreatePackage("coplay");
        await File.WriteAllBytesAsync(manifestPath, original);

        await UnityManifestManager.BackupAsync(projectPath);
        await UnityManifestManager.InjectDependenciesAsync(projectPath, coplayPath);

        Assert.True(await UnityManifestManager.RestoreAsync(projectPath));
        Assert.Equal(original, await File.ReadAllBytesAsync(manifestPath));
    }

    [Fact]
    public async Task InjectDependenciesAsync_UsesSingleLocalCoplayReference()
    {
        var projectPath = CreateProject("{\"dependencies\":{}}");
        var coplayPath  = CreatePackage("coplay");

        await UnityManifestManager.InjectDependenciesAsync(projectPath, coplayPath);

        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(UnityManifestManager.GetManifestPath(projectPath)))!;
        var reference = manifest["dependencies"]![UnityManifestManager.CoplayPackageName]!.GetValue<string>();
        var expected = Path.GetRelativePath(Path.Combine(projectPath, "Packages"), coplayPath).Replace('\\', '/');
        Assert.Equal("file:" + expected, reference);
        Assert.False(Path.IsPathRooted(reference["file:".Length..]));
        Assert.Single(manifest["dependencies"]!.AsObject());
    }

    [Fact]
    public async Task RestorePreservesNewPackagesAndTheirLock()
    {
        var project = CreateProject("{\"dependencies\":{}}");
        await UnityManifestManager.BackupAsync(project);
        await UnityManifestManager.InjectDependenciesAsync(project, CreatePackage("coplay"));
        var path = UnityManifestManager.GetManifestPath(project);
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        manifest["dependencies"]!["new"] = "2.0";
        await File.WriteAllTextAsync(path, manifest.ToJsonString());
        await File.WriteAllTextAsync(UnityManifestManager.GetLockPath(project), "new lock");
        await UnityManifestManager.RestoreAsync(project);
        var restored = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        Assert.Equal("2.0", restored["dependencies"]!["new"]!.GetValue<string>());
        Assert.Null(restored["dependencies"]![UnityManifestManager.CoplayPackageName]);
        Assert.Equal("new lock", await File.ReadAllTextAsync(UnityManifestManager.GetLockPath(project)));
    }

    [Fact]
    public async Task ConflictingCoplayEditRetainsBackup()
    {
        var project = CreateProject("{\"dependencies\":{}}");
        await UnityManifestManager.BackupAsync(project);
        await UnityManifestManager.InjectDependenciesAsync(project, CreatePackage("coplay"));
        var path = UnityManifestManager.GetManifestPath(project);
        await File.WriteAllTextAsync(path, "{\"dependencies\":{\"com.coplaydev.unity-mcp\":\"other\"}}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => UnityManifestManager.RestoreAsync(project));
        Assert.True(UnityManifestManager.HasBackup(project));
        Assert.Contains("other", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task RecoveryContinuesAfterAProjectConflict()
    {
        var broken = CreateProject("{\"dependencies\":{}}");
        var healthy = CreateProject("{\"dependencies\":{}}");
        var store = new InjectionRecoveryStore(Path.Combine(_root, "pending.json"));
        using var cache = new CoplayPackageCache(_root);
        var sessions = new EditorSessions(new UnityPackageConnector(cache, store));
        foreach (var path in new[] { broken, healthy })
        {
            await UnityManifestManager.BackupAsync(path);
            await store.RegisterAsync(path);
            await UnityManifestManager.InjectDependenciesAsync(path, CreatePackage("coplay"));
        }
        await File.WriteAllTextAsync(UnityManifestManager.GetManifestPath(broken), "{");
        Assert.Equal(healthy, Assert.Single(await sessions.RecoverAsync()));
        Assert.Equal(broken, Assert.Single(await store.ListAsync()));
        Assert.True(UnityManifestManager.HasBackup(broken));
        Assert.False(UnityManifestManager.HasBackup(healthy));
    }

    private string CreateProject(string manifest, string? lockContent = null)
    {
        var projectPath = Path.Combine(_root, $"project-{Guid.NewGuid():N}");
        var packagesPath = Path.Combine(projectPath, "Packages");
        Directory.CreateDirectory(packagesPath);
        File.WriteAllText(Path.Combine(packagesPath, "manifest.json"), manifest);
        if (lockContent != null)
            File.WriteAllText(Path.Combine(packagesPath, "packages-lock.json"), lockContent);
        return projectPath;
    }

    private string CreatePackage(string name)
    {
        var packagePath = Path.Combine(_root, $"{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(packagePath);
        return packagePath;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
