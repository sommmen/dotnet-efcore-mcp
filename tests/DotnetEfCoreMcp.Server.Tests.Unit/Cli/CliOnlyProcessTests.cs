using DotnetEfCoreMcp.Server.Tests.Unit.TestSupport;

namespace DotnetEfCoreMcp.Server.Tests.Unit.Cli;

/// <summary>The CLI-only build (<c>DotNetEfCore.Cli</c>, command <c>efcore-cli</c>) is the same tool set as
/// <c>dotnet-efcore-mcp cli</c> with the CLI as the default surface; it runs here as a real process next to the MCP build.</summary>
[Collection(ApplicationFactoryEnvironmentCollection.Name)]
public sealed class CliOnlyProcessTests : IDisposable
{
    private readonly CliTestHost _host = new();
    private readonly string _stateRoot = Path.Combine(AppContext.BaseDirectory, "TestData", "cli-only-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        _host.Dispose();
        try
        {
            if (Directory.Exists(_stateRoot))
            {
                Directory.Delete(_stateRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task ListContexts_MatchesTheMcpBuildsCliVerb()
    {
        var operation = new[] { "list_contexts", "--assembly", FixturePaths.SampleAppDllPath, "--config", "ToolOutput:Format=json" };

        var cliOnly = await Cli(FixturePaths.CliOnlyServerDllPath).RunAsync([.. Flags(), .. operation]);
        var mcpBuild = await Cli(FixturePaths.ServerDllPath).RunAsync(["cli", .. Flags(), .. operation]);

        Assert.Equal(0, cliOnly.ExitCode);
        Assert.Equal(0, mcpBuild.ExitCode);
        Assert.Contains("SampleAppDbContext", cliOnly.Stdout, StringComparison.Ordinal);
        Assert.Equal(mcpBuild.Stdout, cliOnly.Stdout);
    }

    [Fact]
    public async Task RunQuery_MatchesTheMcpBuildsCliVerb()
    {
        var operation = new[]
        {
            "run_query", "--assembly", FixturePaths.SampleAppDllPath, "--connection", CliTestHost.ConnectionName,
            "--context-name", "SampleAppDbContext", "--query", "Customers.OrderBy(c => c.Id).Select(c => c.Name)", "--config", "ToolOutput:Format=json",
        };

        var cliOnly = await Cli(FixturePaths.CliOnlyServerDllPath).RunAsync([.. Flags(), .. operation]);
        var mcpBuild = await Cli(FixturePaths.ServerDllPath).RunAsync(["cli", .. Flags(), .. operation]);

        Assert.Equal(0, cliOnly.ExitCode);
        Assert.Contains("\"RowCount\": 3", cliOnly.Stdout, StringComparison.Ordinal);
        Assert.Equal(mcpBuild.Stdout, cliOnly.Stdout);
    }

    [Fact]
    public async Task NoArguments_PrintsTheOperationsInsteadOfStartingAnMcpServer()
    {
        var result = await Cli(FixturePaths.CliOnlyServerDllPath).RunAsync();

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Available operations:", result.Stdout, StringComparison.Ordinal);
        Assert.Contains("run-query", result.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Version_NamesTheCliCommand()
    {
        var result = await Cli(FixturePaths.CliOnlyServerDllPath).RunAsync("version");

        Assert.Equal(0, result.ExitCode);
        Assert.StartsWith(ExpectedCommand + " ", result.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task McpVerb_StaysAvailableForTheCrossMajorHandOff()
    {
        var result = await Cli(FixturePaths.CliOnlyServerDllPath).RunAsync("mcp", "--help");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("mcp              Run the MCP server.", result.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task McpBuild_StillStartsTheServerByDefault()
    {
        var result = await Cli(FixturePaths.ServerDllPath).RunAsync("--help");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("(no verb)        Run the MCP server over stdio.", result.Stdout, StringComparison.Ordinal);
    }

    private static string ExpectedCommand => FixturePaths.TargetFramework == "net10.0" ? "efcore-cli" : "efcore-cli-ef" + FixturePaths.TargetFramework["net".Length..].Split('.')[0];

    private CliProcess Cli(string dllPath) => new(dllPath, _stateRoot);

    private string[] Flags() => [.. CliTestHost.ConnectionConfig(_host.Database).Select(flag => flag == "{session}" ? _host.SessionId : flag)];
}
