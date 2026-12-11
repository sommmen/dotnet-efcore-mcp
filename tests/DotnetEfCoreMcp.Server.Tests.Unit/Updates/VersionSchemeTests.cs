using System.Text.Json;

namespace DotnetEfCoreMcp.Server.Tests.Unit.Updates;

public sealed class VersionSchemeTests
{
    private const string Placeholder = "0.0.0-placeholder";

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "version.json")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("version.json not found above the test output.");
    }

    private static JsonElement Read(params string[] relativePath)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine([RepoRoot(), .. relativePath])));
        return document.RootElement.Clone();
    }

    [Fact]
    public void Version_json_is_the_single_source_of_the_1_0_line()
    {
        var version = Read("version.json").GetProperty("version").GetString();

        Assert.StartsWith("1.0", version);
    }

    [Theory]
    [InlineData("src", "DotnetEfCoreMcp.Server", ".mcp", "server.json")]
    [InlineData("src", "DotnetEfCoreMcp.Server", ".mcp", "server.ef11.json")]
    public void Registry_entries_carry_only_the_placeholder_version(params string[] path)
    {
        var root = Read(path);

        Assert.Equal(Placeholder, root.GetProperty("version").GetString());
        foreach (var package in root.GetProperty("packages").EnumerateArray())
        {
            Assert.Equal(Placeholder, package.GetProperty("version").GetString());
        }
    }

    [Theory]
    [InlineData("src", "DotnetEfCoreMcp.Server", ".mcp", "server.json")]
    [InlineData("src", "DotnetEfCoreMcp.Server", ".mcp", "server.ef11.json")]
    public void Registry_entries_fit_the_registry_limits_and_the_readme_proves_ownership(params string[] path)
    {
        var root = Read(path);

        Assert.True(root.GetProperty("description").GetString()!.Length <= 100);
        var readme = File.ReadAllText(Path.Combine(RepoRoot(), "README.md"));
        Assert.Contains($"mcp-name: {root.GetProperty("name").GetString()} -->", readme);
    }

    [Fact]
    public void Npm_launcher_carries_only_the_placeholder_version()
    {
        Assert.Equal(Placeholder, Read("npm", "package.json").GetProperty("version").GetString());

        var overrides = Read("eng", "npm", "ef11.package.json");
        Assert.False(overrides.TryGetProperty("version", out _));
    }
}
