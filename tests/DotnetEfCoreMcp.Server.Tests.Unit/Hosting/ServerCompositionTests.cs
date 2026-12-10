using DotnetEfCoreMcp.Server.AssemblyLoading;
using DotnetEfCoreMcp.Server.Connections;
using DotnetEfCoreMcp.Server.Hosting;
using DotnetEfCoreMcp.Server.Querying;
using DotnetEfCoreMcp.Server.Telemetry;
using DotnetEfCoreMcp.Server.Tools;
using DotnetEfCoreMcp.Server.Updates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Server;

namespace DotnetEfCoreMcp.Server.Tests.Unit.Hosting;

public sealed class ServerCompositionTests
{
    [Fact]
    public async Task AddEfCoreServices_WithoutHostedServices_RegistersSingletonsButNoHostedService()
    {
        var builder = Host.CreateApplicationBuilder([]);

        ServerComposition.AddEfCoreServices(builder, includeHostedServices: false);

        Assert.DoesNotContain(builder.Services, descriptor => descriptor.ServiceType == typeof(IHostedService));

        await using var provider = builder.Services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<AssemblyLoaderService>());
        Assert.NotNull(provider.GetRequiredService<ConnectionRegistry>());
        Assert.NotNull(provider.GetRequiredService<QueryHostPool>());
        Assert.NotNull(provider.GetRequiredService<UpdateNotificationService>());
        Assert.NotNull(provider.GetRequiredService<IToolResultFormatter>());
        Assert.NotNull(provider.GetRequiredService<IMcpMetrics>());
    }

    [Fact]
    public void AddEfCoreServices_ByDefault_RegistersTheHostedServices()
    {
        var builder = Host.CreateApplicationBuilder([]);

        ServerComposition.AddEfCoreServices(builder);

        var hostedServiceCount = builder.Services.Count(descriptor => descriptor.ServiceType == typeof(IHostedService));
        Assert.Equal(3, hostedServiceCount);
    }

    [Fact]
    public void AddEfCoreServices_WithUnsupportedToolOutputFormat_ThrowsBeforeBuild()
    {
        var builder = Host.CreateApplicationBuilder([]);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ToolOutput:Format"] = "xml" });

        var exception = Assert.Throws<InvalidOperationException>(() => ServerComposition.AddEfCoreServices(builder));

        Assert.Contains("ToolOutput:Format", exception.Message, StringComparison.Ordinal);
    }

    private static readonly string[] GatedToolNames =
        ["run_sql_query", "generate_migration_script", "insert_entity", "update_entity", "delete_entity"];

    [Fact]
    public void AddEfCoreMcpServer_WithDefaultConfiguration_DoesNotAdvertiseTheConfigGatedTools()
    {
        var advertised = GetAdvertisedToolNames(new Dictionary<string, string?>());

        Assert.Empty(advertised.Intersect(GatedToolNames));
        Assert.Contains("run_query", advertised);
        Assert.Contains("list_migrations", advertised);
        Assert.Contains("list_connections", advertised);
    }

    [Theory]
    [InlineData("RawSqlExecution:Enabled", new[] { "run_sql_query" })]
    [InlineData("Migrations:Enabled", new[] { "generate_migration_script" })]
    [InlineData("EntityMutations:Enabled", new[] { "insert_entity", "update_entity", "delete_entity" })]
    public void AddEfCoreMcpServer_WithAGateEnabled_AdvertisesOnlyThatGatesTools(string key, string[] expected)
    {
        var advertised = GetAdvertisedToolNames(new Dictionary<string, string?> { [key] = "true" });

        Assert.Equal(expected.Order(), advertised.Intersect(GatedToolNames).Order());
    }

    private static string[] GetAdvertisedToolNames(Dictionary<string, string?> configuration)
    {
        var builder = Host.CreateApplicationBuilder([]);
        builder.Configuration.AddInMemoryCollection(configuration);
        ServerComposition.AddEfCoreServices(builder, includeHostedServices: false);
        ServerComposition.AddEfCoreMcpServer(builder);

        using var provider = builder.Services.BuildServiceProvider();
        return provider.GetServices<McpServerTool>().Select(tool => tool.ProtocolTool.Name).ToArray();
    }
}