using System.Diagnostics;
using System.Text.Json.Nodes;
using DotnetEfCoreMcp.Server.Tests.Unit.TestSupport;

namespace DotnetEfCoreMcp.Server.Tests.Unit.Tools;

/// <summary>Drives the real server over stdio to check how tool arguments bind. LLM tool callers
/// regularly quote booleans, which used to fail with an opaque System.Text.Json message (issue #189).
/// Runs in the serialized collection for the same reason as <see cref="McpServerShutdownTests"/>.</summary>
[Collection(ApplicationFactoryEnvironmentCollection.Name)]
public sealed class McpToolArgumentBindingTests
{
    [Fact]
    public async Task SwapConnection_AcceptsAStringEncodedBoolean()
    {
        var text = await CallSwapConnectionAsync("""{"connectionName":"Prod","allowProduction":"true"}""", TestContext.Current.CancellationToken);

        Assert.Contains("Prod", text, StringComparison.Ordinal);
        Assert.DoesNotContain("allowProduction", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SwapConnection_WithoutAllowProduction_StillRefusesTheProductionConnection()
    {
        var text = await CallSwapConnectionAsync("""{"connectionName":"Prod","allowProduction":"false"}""", TestContext.Current.CancellationToken);

        Assert.Contains("allowProduction: true", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SwapConnection_WithAnUnparsableBoolean_NamesTheExpectedJsonType()
    {
        var text = await CallSwapConnectionAsync("""{"connectionName":"Prod","allowProduction":"yes please"}""", TestContext.Current.CancellationToken);

        Assert.Contains("allowProduction", text, StringComparison.Ordinal);
        Assert.Contains("JSON boolean", text, StringComparison.Ordinal);
        Assert.Contains("yes please", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"page":"0"}""", "`page` must be at least 1")]
    [InlineData("""{"page":" 0 "}""", "`page` must be at least 1")]
    [InlineData("""{"pageSize":"0"}""", "`pageSize` must be between 1 and 100")]
    [InlineData("""{"pageSize":"101"}""", "`pageSize` must be between 1 and 100")]
    [InlineData("""{"page":"2","pageSize":"101"}""", "`pageSize` must be between 1 and 100")]
    [InlineData("""{"page":0}""", "`page` must be at least 1")]
    public async Task GetSchema_BindsQuotedNumbers_AndKeepsOperationBounds(string arguments, string expected)
    {
        var text = await CallToolAsync("get_schema", arguments, TestContext.Current.CancellationToken);

        Assert.Contains(expected, text, StringComparison.Ordinal);
        Assert.DoesNotContain("JSON number", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"page":"abc"}""", "page")]
    [InlineData("""{"page":"1.5"}""", "page")]
    [InlineData("""{"page":""}""", "page")]
    [InlineData("""{"page":"99999999999"}""", "page")]
    [InlineData("""{"pageSize":"-99999999999"}""", "pageSize")]
    [InlineData("""{"pageSize":"1e2"}""", "pageSize")]
    public async Task GetSchema_WithAMalformedOrOverflowingNumber_NamesTheExpectedJsonType(string arguments, string parameter)
    {
        var text = await CallToolAsync("get_schema", arguments, TestContext.Current.CancellationToken);

        Assert.Contains(parameter, text, StringComparison.Ordinal);
        Assert.Contains("JSON number", text, StringComparison.Ordinal);
        Assert.Contains("Int32", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"query":"x","maxResults":"0"}""")]
    [InlineData("""{"query":"x","maxResults":"26"}""")]
    [InlineData("""{"query":"x","maxResults":0}""")]
    [InlineData("""{"query":"x","maxResults":26}""")]
    public async Task SearchSchema_KeepsTheMaxResultsBounds_ForQuotedAndUnquotedNumbers(string arguments)
    {
        var text = await CallToolAsync("search_schema", arguments, TestContext.Current.CancellationToken);

        Assert.Contains("`maxResults` must be between 1 and", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"query":"","maxResults":"5"}""")]
    [InlineData("""{"query":"","maxResults":"25"}""")]
    [InlineData("""{"query":"","maxResults":null}""")]
    [InlineData("""{"query":""}""")]
    public async Task SearchSchema_AcceptsAQuotedNullOrOmittedNullableNumber(string arguments)
    {
        var text = await CallToolAsync("search_schema", arguments, TestContext.Current.CancellationToken);

        Assert.Contains("`query` must not be empty", text, StringComparison.Ordinal);
        Assert.DoesNotContain("maxResults", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"query":"x","maxResults":"many"}""")]
    [InlineData("""{"query":"x","maxResults":"99999999999"}""")]
    public async Task SearchSchema_WithAMalformedOrOverflowingNullableNumber_NamesTheExpectedJsonType(string arguments)
    {
        var text = await CallToolAsync("search_schema", arguments, TestContext.Current.CancellationToken);

        Assert.Contains("maxResults", text, StringComparison.Ordinal);
        Assert.Contains("JSON number", text, StringComparison.Ordinal);
    }

    private static Task<string> CallSwapConnectionAsync(string arguments, CancellationToken cancellationToken) =>
        CallToolAsync("swap_connection", arguments, cancellationToken);

    private static async Task<string> CallToolAsync(string toolName, string arguments, CancellationToken cancellationToken)
    {
        using var process = StartServer();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));

            await SendAsync(process, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"binding-test","version":"1"}}}""", timeout.Token);
            await ReadResponseAsync(process, 1, timeout.Token);
            await SendAsync(process, """{"jsonrpc":"2.0","method":"notifications/initialized"}""", timeout.Token);
            await SendAsync(process, $$$"""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"{{{toolName}}}","arguments":{{{arguments}}}}}""", timeout.Token);

            var response = await ReadResponseAsync(process, 2, timeout.Token);
            var result = response["result"] ?? response["error"] ?? throw new InvalidOperationException($"Unexpected response: {response}");
            return (result["content"]?[0]?["text"]?.GetValue<string>() ?? result["message"]?.GetValue<string>() ?? result.ToJsonString());
        }
        finally
        {
            process.StandardInput.Close();
            if (!process.WaitForExit(TimeSpan.FromSeconds(30)))
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    private static async Task SendAsync(Process process, string message, CancellationToken cancellationToken)
    {
        await process.StandardInput.WriteLineAsync(message.AsMemory(), cancellationToken);
        await process.StandardInput.FlushAsync(cancellationToken);
    }

    private static async Task<JsonNode> ReadResponseAsync(Process process, int id, CancellationToken cancellationToken)
    {
        while (await process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var message = JsonNode.Parse(line);
            if (message?["id"]?.GetValue<int>() == id)
            {
                return message;
            }
        }

        throw new InvalidOperationException($"The server closed stdout before answering request {id}.");
    }

    private static Process StartServer()
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { FixturePaths.ServerDllPath },
            WorkingDirectory = Path.GetDirectoryName(FixturePaths.ServerDllPath)!,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        startInfo.Environment["DOTNET_ENVIRONMENT"] = "Production";
        startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        foreach (var key in startInfo.Environment.Keys.Where(key => key.StartsWith("DOTNETEFCOREMCP_", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            startInfo.Environment.Remove(key);
        }

        startInfo.Environment["DOTNETEFCOREMCP_CONNECTIONS__Dev__ConnectionString"] = "Data Source=:memory:";
        startInfo.Environment["DOTNETEFCOREMCP_CONNECTIONS__Dev__Provider"] = "Sqlite";
        startInfo.Environment["DOTNETEFCOREMCP_CONNECTIONS__Dev__Environment"] = "Development";
        startInfo.Environment["DOTNETEFCOREMCP_CONNECTIONS__Prod__ConnectionString"] = "Data Source=:memory:";
        startInfo.Environment["DOTNETEFCOREMCP_CONNECTIONS__Prod__Provider"] = "Sqlite";
        startInfo.Environment["DOTNETEFCOREMCP_CONNECTIONS__Prod__Environment"] = "Production";

        startInfo.Environment["DOTNETEFCOREMCP_CONNECTIONS__Dev__AccessPolicy__AllowContexts__0"] = "SampleApp.SampleAppDbContext";
        startInfo.Environment["DOTNETEFCOREMCP_CONNECTIONS__Prod__AccessPolicy__AllowContexts__0"] = "SampleApp.SampleAppDbContext";

        var process = new Process { StartInfo = startInfo };
        process.Start();
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        return process;
    }
}
