using System.Diagnostics;
using System.Text.Json.Nodes;
using DotnetEfCoreMcp.Server.Tests.Unit.Cli;
using DotnetEfCoreMcp.Server.Tests.Unit.TestSupport;

namespace DotnetEfCoreMcp.Server.Tests.Unit.Tools;

/// <summary>Starts the real stdio server with no TargetAssemblyPath or WorkspacePath and checks that the first
/// call needing a target loads one from the repository it runs in, or from the client's roots.</summary>
[Collection(ApplicationFactoryEnvironmentCollection.Name)]
public sealed class McpLazyTargetLoadTests : IDisposable
{
    private readonly string _workspace = Path.Combine(AppContext.BaseDirectory, "TestData", "lazy-load-" + Guid.NewGuid().ToString("N"));
    private readonly CliTestHost _database = new();

    public McpLazyTargetLoadTests() => Directory.CreateDirectory(_workspace);

    [Fact]
    public async Task RunQuery_WithNothingLoaded_FromARepositoryWorkingDirectory_LoadsTheProjectAndAnswers()
    {
        AddBuiltProject(_workspace, "Contoso.Data", FixturePaths.SampleAppDllPath);
        Directory.CreateDirectory(Path.Combine(_workspace, ".git"));

        var texts = await RunSessionAsync(_workspace, roots: null, TestContext.Current.CancellationToken,
            ("list_connections", "{}"),
            ("run_query", """{"contextName":"SampleAppDbContext","query":"Customers.OrderBy(c => c.Id)","connectionName":"Dev"}"""));

        Assert.Contains("Dev", texts[0], StringComparison.Ordinal);
        Assert.Contains("Customer 1", texts[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunQuery_WithNothingLoaded_UsesTheClientRoots()
    {
        var repository = Directory.CreateDirectory(Path.Combine(_workspace, "repo")).FullName;
        AddBuiltProject(repository, "Contoso.Data", FixturePaths.SampleAppDllPath);
        File.WriteAllText(Path.Combine(repository, "Contoso.slnx"), "<Solution />");

        var texts = await RunSessionAsync(Path.GetDirectoryName(FixturePaths.ServerDllPath)!, [repository], TestContext.Current.CancellationToken,
            ("run_query", """{"contextName":"SampleAppDbContext","query":"Customers.OrderBy(c => c.Id)","connectionName":"Dev"}"""));

        Assert.Contains("Customer 1", texts[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunQuery_WithNothingLoaded_PrefersTheCandidateDeclaringTheRequestedContext()
    {
        AddBuiltProject(_workspace, "Contoso.Identity", FixturePaths.IdentityAppDllPath);
        AddBuiltProject(_workspace, "Contoso.Data", FixturePaths.SampleAppDllPath);
        Directory.CreateDirectory(Path.Combine(_workspace, ".git"));
        // A newer write time ranks the IdentityApp build first without a contextName.
        foreach (var file in Directory.EnumerateFiles(Path.Combine(_workspace, "src", "Contoso.Identity"), "*.dll", SearchOption.AllDirectories))
        {
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(5));
        }

        var texts = await RunSessionAsync(_workspace, roots: null, TestContext.Current.CancellationToken,
            ("run_query", """{"contextName":"SampleApp.SampleAppDbContext","query":"Customers.OrderBy(c => c.Id)","connectionName":"Dev"}"""));

        Assert.Contains("Customer 1", texts[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunQuery_WithNothingLoaded_DoesNotLoadOutsideTheAllowedRoots()
    {
        AddBuiltProject(_workspace, "Contoso.Data", FixturePaths.SampleAppDllPath);
        Directory.CreateDirectory(Path.Combine(_workspace, ".git"));
        var elsewhere = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "TestData", "allowed-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var texts = await RunSessionAsync(_workspace, roots: null, TestContext.Current.CancellationToken,
                environment: new Dictionary<string, string> { ["DOTNETEFCOREMCP_ASSEMBLYLOADER__ALLOWEDROOTS__0"] = elsewhere },
                calls: ("run_query", """{"contextName":"SampleAppDbContext","query":"Customers","connectionName":"Dev"}"""));

            Assert.Contains("No target assembly is loaded yet", texts[0], StringComparison.Ordinal);
            Assert.DoesNotContain("Customer 1", texts[0], StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(elsewhere, recursive: true);
        }
    }

    [Fact]
    public async Task RunQuery_WhenTheConfiguredTargetFailedToLoad_DoesNotSubstituteAnotherOne()
    {
        AddBuiltProject(_workspace, "Contoso.Data", FixturePaths.SampleAppDllPath);
        Directory.CreateDirectory(Path.Combine(_workspace, ".git"));

        var texts = await RunSessionAsync(_workspace, roots: null, TestContext.Current.CancellationToken,
            environment: new Dictionary<string, string> { ["DOTNETEFCOREMCP_TARGETASSEMBLYPATH"] = Path.Combine(_workspace, "missing", "Contoso.Missing.dll") },
            calls: ("run_query", """{"contextName":"SampleAppDbContext","query":"Customers","connectionName":"Dev"}"""));

        Assert.Contains("No target assembly is loaded yet", texts[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunQuery_WithNothingLoaded_OutsideARepositoryRoot_LoadsNothing()
    {
        AddBuiltProject(_workspace, "Contoso.Data", FixturePaths.SampleAppDllPath);

        var texts = await RunSessionAsync(_workspace, roots: null, TestContext.Current.CancellationToken,
            ("run_query", """{"contextName":"SampleAppDbContext","query":"Customers","connectionName":"Dev"}"""));

        Assert.Contains("No target assembly is loaded yet", texts[0], StringComparison.Ordinal);
    }

    private static void AddBuiltProject(string root, string project, string sourceDll)
    {
        var projectDirectory = Directory.CreateDirectory(Path.Combine(root, "src", project)).FullName;
        File.WriteAllText(Path.Combine(projectDirectory, project + ".csproj"),
            $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><AssemblyName>{Path.GetFileNameWithoutExtension(sourceDll)}</AssemblyName></PropertyGroup></Project>");
        var output = Directory.CreateDirectory(Path.Combine(projectDirectory, "bin", "Debug", FixturePaths.TargetFramework)).FullName;
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(sourceDll)!))
        {
            File.Copy(file, Path.Combine(output, Path.GetFileName(file)));
        }
    }

    private Task<string[]> RunSessionAsync(string workingDirectory, string[]? roots, CancellationToken cancellationToken, params (string Tool, string Arguments)[] calls) =>
        RunSessionAsync(workingDirectory, roots, cancellationToken, environment: null, calls);

    private async Task<string[]> RunSessionAsync(
        string workingDirectory,
        string[]? roots,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environment,
        params (string Tool, string Arguments)[] calls)
    {
        using var process = StartServer(workingDirectory, environment);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(120));

            var capabilities = roots is null ? "{}" : """{"roots":{"listChanged":false}}""";
            await SendAsync(process, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":""" + capabilities + ""","clientInfo":{"name":"lazy-load-test","version":"1"}}}""", timeout.Token);
            await ReadResponseAsync(process, 1, roots, timeout.Token);
            await SendAsync(process, """{"jsonrpc":"2.0","method":"notifications/initialized"}""", timeout.Token);

            var texts = new string[calls.Length];
            for (var index = 0; index < calls.Length; index++)
            {
                var id = index + 2;
                await SendAsync(process, $$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"tools/call","params":{"name":"{{{calls[index].Tool}}}","arguments":{{{calls[index].Arguments}}}}}""", timeout.Token);
                var response = await ReadResponseAsync(process, id, roots, timeout.Token);
                var result = response["result"] ?? response["error"] ?? throw new InvalidOperationException($"Unexpected response: {response}");
                texts[index] = result["content"]?[0]?["text"]?.GetValue<string>() ?? result["message"]?.GetValue<string>() ?? result.ToJsonString();
            }

            return texts;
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

    private static async Task<JsonNode> ReadResponseAsync(Process process, int id, string[]? roots, CancellationToken cancellationToken)
    {
        while (await process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var message = JsonNode.Parse(line);
            if (message?["method"]?.GetValue<string>() == "roots/list" && message["id"] is { } requestId)
            {
                var listed = new JsonArray((roots ?? []).Select(root => (JsonNode)new JsonObject { ["uri"] = new Uri(root).AbsoluteUri, ["name"] = "workspace" }).ToArray());
                var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = requestId.DeepClone(), ["result"] = new JsonObject { ["roots"] = listed } };
                await SendAsync(process, reply.ToJsonString(), cancellationToken);
                continue;
            }

            if (message?["id"] is { } responseId && responseId.GetValueKind() == System.Text.Json.JsonValueKind.Number && responseId.GetValue<int>() == id && message["method"] is null)
            {
                return message;
            }
        }

        throw new InvalidOperationException($"The server closed stdout before answering request {id}.");
    }

    private Process StartServer(string workingDirectory, IReadOnlyDictionary<string, string>? environment)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { FixturePaths.ServerDllPath },
            WorkingDirectory = workingDirectory,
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

        startInfo.Environment["DOTNETEFCOREMCP_CONNECTIONS__Dev__ConnectionString"] = _database.Database.ConnectionString;
        startInfo.Environment["DOTNETEFCOREMCP_CONNECTIONS__Dev__Provider"] = "Sqlite";
        startInfo.Environment["DOTNETEFCOREMCP_CONNECTIONS__Dev__Environment"] = "Development";
        startInfo.Environment["DOTNETEFCOREMCP_CONNECTIONS__Dev__AccessPolicy__AllowContexts__0"] = "SampleApp.SampleAppDbContext";
        startInfo.Environment["DOTNETEFCOREMCP_UPDATECHECK__ENABLED"] = "false";
        foreach (var (key, value) in environment ?? new Dictionary<string, string>())
        {
            startInfo.Environment[key] = value;
        }

        var process = new Process { StartInfo = startInfo };
        process.Start();
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        return process;
    }

    public void Dispose()
    {
        _database.Dispose();
        try
        {
            Directory.Delete(_workspace, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
