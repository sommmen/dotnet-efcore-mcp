using System.Text.Json;
using DotnetEfCoreMcp.Server.Hooks;

namespace DotnetEfCoreMcp.Server.Tests.Unit.Hooks;

/// <summary>Hooks written by or for the CLI-only packages (<c>efcore-cli</c>) behave like the MCP build's.</summary>
public sealed class CliOnlyHookTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "efcore-cli-only-hooks", Guid.NewGuid().ToString("n"));

    public CliOnlyHookTests() => Directory.CreateDirectory(_root);

    [Theory]
    [InlineData("efcore-cli run-query --context-name AppDbContext --query \"Orders.Count()\"")]
    [InlineData("efcore-cli-ef11 search-schema --pattern Order")]
    [InlineData("dnx DotNetEfCore.Cli --yes -- get_entity_schema --entity-name Order")]
    [InlineData("dotnet tool run efcore-cli list-entities")]
    public void Classify_RecognizesTheCliOnlyCommandAsCliToolUse(string command)
    {
        var call = new HookToolCall
        {
            SessionId = "s",
            ToolName = "Bash",
            ToolInput = JsonSerializer.SerializeToElement(new { command }),
        };

        Assert.Equal(ToolCallKind.EfCoreCliToolUse, ToolCallClassifier.Classify(call));
    }

    [Theory]
    [InlineData("echo efcore-cli is great")]
    [InlineData("my-efcore-cli run-query")]
    public void Classify_IgnoresOtherCommands(string command)
    {
        var call = new HookToolCall
        {
            SessionId = "s",
            ToolName = "Bash",
            ToolInput = JsonSerializer.SerializeToElement(new { command }),
        };

        Assert.NotEqual(ToolCallKind.EfCoreCliToolUse, ToolCallClassifier.Classify(call));
    }

    [Fact]
    public void Install_ReplacesHooksWrittenByTheOtherPackageFamily()
    {
        var path = HookInstaller.GetConfigPath(HookClient.Claude, _root);

        new HookInstaller("1.0.0", command: "dnx", arguments: ["DotNetEfCore.Cli@1.0.0", "--yes", "--"]).Install(HookClient.Claude, _root);
        new HookInstaller("2.0.0").Install(HookClient.Claude, _root);

        var json = File.ReadAllText(path);
        Assert.DoesNotContain("DotNetEfCore.Cli@1.0.0", json, StringComparison.Ordinal);
        Assert.Contains("2.0.0", json, StringComparison.Ordinal);
        Assert.Single(JsonDocument.Parse(json).RootElement.GetProperty("hooks").GetProperty("PostToolUse").EnumerateArray());
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
