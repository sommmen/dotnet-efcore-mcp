using System.Text.RegularExpressions;
using DotnetEfCoreMcp.Server.AssemblyLoading;
using DotnetEfCoreMcp.Server.Tests.Unit.Cli;
using DotnetEfCoreMcp.Server.Tests.Unit.TestSupport;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace DotnetEfCoreMcp.Server.Tests.Unit.AssemblyLoading;

/// <summary>A target built for another EF Core major is handed to a child server instead of failing to load (#204).
/// The other major is simulated by relabelling a copy of SampleApp in its deps.json and pointing the child command at
/// this build's own server, so the forwarding runs end to end in a single-flavour test run.</summary>
[Collection(ApplicationFactoryEnvironmentCollection.Name)]
public sealed partial class CrossMajorTargetTests : IDisposable
{
    private const int OtherMajor = 99;

    private readonly CliTestHost _host = new();
    private readonly string _directory = Path.Combine(AppContext.BaseDirectory, "TestData", "cross-major-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        _host.Dispose();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void Probe_ReadsTheEfCoreMajorFromDepsJson()
    {
        Assert.Null(EfCoreMajorProbe.Find(Path.Combine(_directory, "missing.dll")));
        Assert.False(EfCoreMajorProbe.IsForeign(FixturePaths.SampleAppDllPath));
        Assert.Equal(OtherMajor, EfCoreMajorProbe.Find(CreateForeignTarget()));
        Assert.True(EfCoreMajorProbe.IsForeign(CreateForeignTarget()));
    }

    [Fact]
    public async Task ForeignTarget_IsServedByTheMatchingBuild()
    {
        var target = CreateForeignTarget();

        var contexts = await _host.RunAsync(ChildFlags().Concat(["--assembly", target, "list_contexts"]).ToArray());
        var query = await _host.RunAsync(ChildFlags().Concat([
            "--assembly", target, "run_query", "--context-name", "SampleAppDbContext", "--query", "Customers.Count()", "--config", "ToolOutput:Format=json"]).ToArray());

        Assert.Equal(0, contexts.ExitCode);
        Assert.Contains("SampleAppDbContext", contexts.Output, StringComparison.Ordinal);
        Assert.Equal(0, query.ExitCode);
        Assert.Contains("\"Scalar\": 3", query.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ForeignTarget_LoadedInOneCommandIsRememberedByTheNext()
    {
        var target = CreateForeignTarget();

        var load = await _host.RunAsync(ChildFlags().Concat(["load_assembly", "--assembly-path", target]).ToArray());
        var query = await _host.RunAsync(ChildFlags().Concat([
            "run_query", "--context-name", "SampleAppDbContext", "--query", "Customers.Count()", "--config", "ToolOutput:Format=json"]).ToArray());

        Assert.Equal(0, load.ExitCode);
        Assert.Equal(0, query.ExitCode);
        Assert.Contains("\"Scalar\": 3", query.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ForeignTarget_WithoutUsableBuild_TellsTheAgentNotToBypassTheServer()
    {
        var result = await _host.RunAsync(
            "--config", "CrossMajor:Ef99:Command=dotnet-efcore-mcp-does-not-exist",
            "--assembly", CreateForeignTarget(), "list_contexts");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains($"compiled against EF Core {OtherMajor}", result.Error, StringComparison.Ordinal);
        Assert.Contains("Do not read the server's stored connection strings", result.Error, StringComparison.Ordinal);
        Assert.Contains($"needs the .NET {OtherMajor} runtime or newer", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(_host.Database.ConnectionString, result.Error + result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MajorWithoutAShippedBuild_IsNeverForwardedOrFetched()
    {
        var target = CreateForeignTarget(major: 98);

        var result = await _host.RunAsync(ChildFlags().Concat(["--assembly", target, "list_contexts"]).ToArray());

        // No Ef98 command is configured, so a forwarded or fetched call would fail; success means this process served it natively.
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("SampleAppDbContext", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be used", result.Error + result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ForeignTarget_WithCrossMajorDisabled_IsNotForwarded()
    {
        var result = await _host.RunAsync(
            "--config", $"CrossMajor:Ef{OtherMajor}:Command=dotnet-efcore-mcp-does-not-exist",
            "--config", "CrossMajor:Enabled=false",
            "--assembly", CreateForeignTarget(), "list_contexts");

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain("Do not read the server's stored connection strings", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task McpServer_ForwardsAForeignTargetAndKeepsProductionProtected()
    {
        var target = CreateForeignTarget();
        var environment = new Dictionary<string, string?>
        {
            ["DOTNETEFCOREMCP_CrossMajor__Ef99__Command"] = "dotnet",
            ["DOTNETEFCOREMCP_CrossMajor__Ef99__Arguments__0"] = FixturePaths.ServerDllPath,
            ["DOTNETEFCOREMCP_UpdateCheck__Enabled"] = "false",
            ["DOTNETEFCOREMCP_Connections__Dev__ConnectionString"] = _host.Database.ConnectionString,
            ["DOTNETEFCOREMCP_Connections__Dev__Provider"] = "Sqlite",
            ["DOTNETEFCOREMCP_Connections__Dev__Environment"] = "Development",
            ["DOTNETEFCOREMCP_Connections__Dev__AccessPolicy__AllowContexts__0"] = "SampleApp.SampleAppDbContext",
            ["DOTNETEFCOREMCP_Connections__Prod__ConnectionString"] = _host.Database.ConnectionString,
            ["DOTNETEFCOREMCP_Connections__Prod__Provider"] = "Sqlite",
            ["DOTNETEFCOREMCP_Connections__Prod__Environment"] = "Production",
            ["DOTNETEFCOREMCP_Connections__Prod__AccessPolicy__AllowContexts__0"] = "SampleApp.SampleAppDbContext",
            ["DOTNETEFCOREMCP_QueryExecution__OutOfProcessHostPath"] = FixturePaths.QueryHostDllPath,
        };

        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = "dotnet",
            Arguments = [FixturePaths.ServerDllPath],
            EnvironmentVariables = environment,
        }), cancellationToken: TestContext.Current.CancellationToken);

        var load = await Text(client, "load_assembly", new() { ["assemblyPath"] = target });
        var count = await Text(client, "run_query", new() { ["contextName"] = "SampleAppDbContext", ["query"] = "Customers.Count()" });
        var listing = await Text(client, "list_loaded_assemblies", new());
        var production = await client.CallToolAsync("swap_connection", new Dictionary<string, object?> { ["connectionName"] = "Prod" }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("SampleAppDbContext", load, StringComparison.Ordinal);
        Assert.Contains("3", count, StringComparison.Ordinal);
        Assert.Contains(Path.GetFileName(target), listing, StringComparison.Ordinal);
        Assert.Contains(
            _directory.Replace('\\', '/'),
            listing.Replace("\\\\", "/", StringComparison.Ordinal).Replace('\\', '/'),
            StringComparison.OrdinalIgnoreCase);
        var refusal = string.Concat(production.Content.OfType<TextContentBlock>().Select(block => block.Text));
        Assert.True(production.IsError == true, refusal);
        Assert.Contains("protected", refusal, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("allowProduction", refusal, StringComparison.Ordinal);
    }

    private static async Task<string> Text(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        var result = await client.CallToolAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));
        Assert.True(result.IsError != true, text);
        return text;
    }

    private string[] ChildFlags() =>
    [
        "--config", $"CrossMajor:Ef{OtherMajor}:Command=dotnet",
        "--config", $"CrossMajor:Ef{OtherMajor}:Arguments:0={FixturePaths.ServerDllPath}",
    ];

    private string CreateForeignTarget(int major = OtherMajor)
    {
        var directory = Path.Combine(_directory, "m" + major);
        var target = Path.Combine(directory, "SampleApp.dll");
        if (File.Exists(target))
        {
            return target;
        }

        var source = Path.GetDirectoryName(FixturePaths.SampleAppDllPath)!;
        Directory.CreateDirectory(directory);
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(directory, Path.GetFileName(file)), overwrite: true);
        }

        var deps = Path.Combine(directory, "SampleApp.deps.json");
        File.WriteAllText(deps, EfCoreLibrary().Replace(File.ReadAllText(deps), $"Microsoft.EntityFrameworkCore/{major}.0.0\""));
        return target;
    }

    [GeneratedRegex("Microsoft\\.EntityFrameworkCore/[^\"]+\"")]
    private static partial Regex EfCoreLibrary();
}
