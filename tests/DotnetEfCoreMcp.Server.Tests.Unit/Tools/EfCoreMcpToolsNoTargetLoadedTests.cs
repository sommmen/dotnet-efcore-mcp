using DotnetEfCoreMcp.Server.AssemblyLoading;
using DotnetEfCoreMcp.Server.Compilation;
using DotnetEfCoreMcp.Server.Connections;
using DotnetEfCoreMcp.Server.Migrations;
using DotnetEfCoreMcp.Server.Mutations;
using DotnetEfCoreMcp.Server.Querying;
using DotnetEfCoreMcp.Server.Schema;
using DotnetEfCoreMcp.Server.Telemetry;
using DotnetEfCoreMcp.Server.Tests.Unit.TestSupport;
using DotnetEfCoreMcp.Server.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;

namespace DotnetEfCoreMcp.Server.Tests.Unit.Tools;

/// <summary>The error a tool raises before any target is loaded must point the agent at
/// list_assembly_candidates and, when the working directory is a repository, at its recommended DLL.</summary>
public sealed class EfCoreMcpToolsNoTargetLoadedTests : IDisposable
{
    private readonly string _workspace = Path.Combine(AppContext.BaseDirectory, "TestData", "no-target-" + Guid.NewGuid().ToString("N"));

    public EfCoreMcpToolsNoTargetLoadedTests() => Directory.CreateDirectory(_workspace);

    [Fact]
    public void ListContexts_WithNothingLoaded_NamesListAssemblyCandidatesAsTheNextStep()
    {
        var tools = CreateTools(_workspace);

        var exception = Assert.Throws<McpException>(() => tools.ListContexts());

        Assert.StartsWith(ToolSurfaceHints.Mcp.NoTargetLoaded, exception.Message, StringComparison.Ordinal);
        Assert.Contains("list_assembly_candidates", exception.Message, StringComparison.Ordinal);
        Assert.Contains("load_assembly", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ListContexts_WithNothingLoaded_InAWorkingDirectoryWithoutProjects_AddsNoCandidate()
    {
        var tools = CreateTools(_workspace);

        var exception = Assert.Throws<McpException>(() => tools.ListContexts());

        Assert.Equal(ToolSurfaceHints.Mcp.NoTargetLoaded, exception.Message);
    }

    [Fact]
    public void ListContexts_WithNothingLoaded_InARepositoryWorkingDirectory_IncludesTheRecommendedCandidate()
    {
        var expected = AddBuiltProject("Contoso.Data", FixturePaths.SampleAppDllPath);
        AddBuiltProject("Contoso.Tools", FixturePaths.NoContextAppDllPath);
        File.WriteAllText(Path.Combine(_workspace, "Contoso.slnx"), "<Solution />");
        var tools = CreateTools(_workspace);

        var exception = Assert.Throws<McpException>(() => tools.ListContexts());

        Assert.StartsWith(ToolSurfaceHints.Mcp.NoTargetLoaded, exception.Message, StringComparison.Ordinal);
        Assert.Contains(Path.GetFullPath(_workspace), exception.Message, StringComparison.Ordinal);
        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("NoContextApp.dll", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ListContexts_WithNothingLoaded_WithSeveralProjects_ListsTheOtherDbContextCandidatesToo()
    {
        var first = AddBuiltProject("Contoso.Data", FixturePaths.SampleAppDllPath);
        var second = AddBuiltProject("Contoso.Identity", FixturePaths.IdentityAppDllPath);
        AddBuiltProject("Contoso.Tools", FixturePaths.NoContextAppDllPath);
        File.WriteAllText(Path.Combine(_workspace, "Contoso.slnx"), "<Solution />");
        var tools = CreateTools(_workspace);

        var exception = Assert.Throws<McpException>(() => tools.ListContexts());

        Assert.Contains(first, exception.Message, StringComparison.Ordinal);
        Assert.Contains(second, exception.Message, StringComparison.Ordinal);
        Assert.Contains("Other candidates", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("NoContextApp.dll", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunQuery_WithNothingLoaded_InARepositoryWorkingDirectory_IncludesTheRecommendedCandidate()
    {
        var expected = AddBuiltProject("Contoso.Data", FixturePaths.SampleAppDllPath);
        Directory.CreateDirectory(Path.Combine(_workspace, ".git"));
        var tools = CreateTools(_workspace);

        var exception = await Assert.ThrowsAsync<McpException>(() => tools.RunQuery(
            "SampleAppDbContext", "Customers", connectionName: "Local", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ListContexts_WithNothingLoaded_SearchesTheClientRootsInsteadOfTheWorkingDirectory()
    {
        var expected = AddBuiltProject("Contoso.Data", FixturePaths.SampleAppDllPath);
        Directory.CreateDirectory(Path.Combine(_workspace, ".git"));
        var elsewhere = Directory.CreateDirectory(Path.Combine(_workspace, "src", "unrelated")).FullName;
        var tools = CreateTools(elsewhere, roots: new WorkspaceRoots { Client = [_workspace] });

        var exception = Assert.Throws<McpException>(() => tools.ListContexts());

        Assert.Contains("workspace root", exception.Message, StringComparison.Ordinal);
        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ListContexts_WithNothingLoaded_OverTheCli_KeepsTheCliWording()
    {
        AddBuiltProject("Contoso.Data", FixturePaths.SampleAppDllPath);
        File.WriteAllText(Path.Combine(_workspace, "Contoso.slnx"), "<Solution />");
        var tools = CreateTools(_workspace, ToolSurfaceHints.Cli);

        var exception = Assert.Throws<McpException>(() => tools.ListContexts());

        Assert.Equal(ToolSurfaceHints.Cli.NoTargetLoaded, exception.Message);
    }

    private string AddBuiltProject(string project, string sourceDll)
    {
        var projectDirectory = Directory.CreateDirectory(Path.Combine(_workspace, "src", project)).FullName;
        File.WriteAllText(Path.Combine(projectDirectory, project + ".csproj"),
            $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><AssemblyName>{Path.GetFileNameWithoutExtension(sourceDll)}</AssemblyName></PropertyGroup></Project>");
        var output = Directory.CreateDirectory(Path.Combine(projectDirectory, "bin", "Debug", FixturePaths.TargetFramework)).FullName;
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(sourceDll)!))
        {
            File.Copy(file, Path.Combine(output, Path.GetFileName(file)));
        }

        return Path.Combine(output, Path.GetFileName(sourceDll));
    }

    private static EfCoreMcpTools CreateTools(string workingDirectory, IToolSurfaceHints? hints = null, WorkspaceRoots? roots = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Connections:Local:ConnectionString"] = "Data Source=:memory:",
                ["Connections:Local:Provider"] = "Sqlite",
                ["Connections:Local:Environment"] = "Development",
                ["Connections:Local:AccessPolicy:AllowContexts:0"] = "SampleApp.SampleAppDbContext",
            })
            .Build();
        var options = new QueryExecutionOptions();
        var rawSqlOptions = new RawSqlExecutionOptions();
        var migrationsOptions = new MigrationsOptions();

        return new EfCoreMcpTools(
            new AssemblyLoaderService(),
            new AssemblyDiscoveryService(),
            new ConnectionRegistry(configuration),
            new SchemaCache(),
            new RoslynQueryExecutor(options, new QueryCompiler(new QueryCompilationOptions())),
            new OutOfProcessRoslynQueryExecutor(options),
            new PooledOutOfProcessRoslynQueryExecutor(new QueryHostPool(options, new OutOfProcessRoslynQueryExecutor(options), NullLogger<QueryHostPool>.Instance)),
            options,
            rawSqlOptions,
            new SqlQueryExecutor(rawSqlOptions, NullLogger<SqlQueryExecutor>.Instance),
            migrationsOptions,
            new MigrationInspector(migrationsOptions, NullLogger<MigrationInspector>.Instance),
            new JsonToolResultFormatter(),
            new ToolDiagnosticsOptions(),
            NullLogger<EfCoreMcpTools>.Instance,
            new EntityMutationsOptions(),
            new EntityMutationExecutor(NullLogger<EntityMutationExecutor>.Instance),
            NullMcpMetrics.Instance,
            surfaceHints: hints,
            workspaceRoots: roots)
        {
            WorkingDirectory = () => workingDirectory,
        };
    }

    public void Dispose()
    {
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
