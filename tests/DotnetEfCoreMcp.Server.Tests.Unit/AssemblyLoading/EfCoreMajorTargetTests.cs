using DotnetEfCoreMcp.Server.AssemblyLoading;
using DotnetEfCoreMcp.Server.Compilation;
using DotnetEfCoreMcp.Server.Connections;
using DotnetEfCoreMcp.Server.DbContextDiscovery;
using DotnetEfCoreMcp.Server.Querying;
using DotnetEfCoreMcp.Server.Schema;
using DotnetEfCoreMcp.Server.Tests.Unit.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace DotnetEfCoreMcp.Server.Tests.Unit.AssemblyLoading;

/// <summary>End-to-end proof that a target built for the same EF Core major as the server (the fixtures follow
/// <c>EfCoreMajor</c>, so <c>net11.0</c> + EF Core 11 in the EF Core 11 build) loads, is discovered and is queryable
/// both in-process and through the out-of-process query host. The assertions on the target's own EF Core version
/// keep this honest: a build that quietly fell back to an older target would fail them rather than pass vacuously.
/// See docs/development/efcore-major-versions.md (#183).</summary>
[Collection(ApplicationFactoryEnvironmentCollection.Name)]
public sealed class EfCoreMajorTargetTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();
    private readonly LoadedAssemblyHandle _handle = new AssemblyLoaderService().Load(FixturePaths.SampleAppDllPath);

    public void Dispose()
    {
        _handle.Unload();
        _db.Dispose();
    }

    [Fact]
    public void Target_IsBuiltForTheServersEfCoreMajorAndRuntime()
    {
        var serverMajor = typeof(DbContext).Assembly.GetName().Version!.Major;
        var targetEfCore = _handle.Assembly.GetReferencedAssemblies().Single(name => name.Name == "Microsoft.EntityFrameworkCore");

        Assert.Equal(serverMajor, targetEfCore.Version!.Major);
        Assert.Equal($"net{serverMajor}.0", FixturePaths.TargetFramework);
        Assert.True(Environment.Version.Major >= serverMajor);
        Assert.Empty(_handle.DependencyDiagnostics);
    }

    [Fact]
    public void Target_DiscoversItsDbContextWithoutLoadWarnings()
    {
        var scan = DbContextScanner.FindDbContextTypes(_handle.Assembly);

        Assert.Contains(scan.Descriptors, descriptor => descriptor.Name == "SampleAppDbContext");
        Assert.Empty(scan.TypeLoadWarnings);
        Assert.Empty(scan.AssemblyLoadFailureReasons);
    }

    [Fact]
    public void Target_ModelIsReadableThroughSchemaDiscovery()
    {
        var contextType = FindContextType();
        using var context = DbContextActivator.CreateInstance(contextType, _db.ToRegistryEntry(), DatabaseProvider.Sqlite);

        var schema = SchemaBuilder.Build(context);

        Assert.Contains(schema.Entities, entity => entity.Name == "Customer");
    }

    [Fact]
    public async Task Target_IsQueryableInProcessAndOutOfProcess()
    {
        var contextType = FindContextType();
        using (var context = DbContextActivator.CreateInstance(contextType, _db.ToRegistryEntry(), DatabaseProvider.Sqlite))
        {
            context.Database.EnsureCreated();
            context.Add(EntitySeeding.CreateEntity(
                EntitySeeding.GetEntityClrType(context, "Customer"),
                new Dictionary<string, object?> { ["Name"] = "Alice", ["Age"] = 30 }));
            context.SaveChanges();
        }

        var request = new QueryRequest { Query = "Customers.Select(c => c.Name)" };

        var inProcess = await new RoslynQueryExecutor(new QueryExecutionOptions(), new QueryCompiler(new QueryCompilationOptions())).ExecuteAsync(
            _handle, contextType, _db.ToRegistryEntry(), DatabaseProvider.Sqlite, request, CancellationToken.None);
        var outOfProcess = await new OutOfProcessRoslynQueryExecutor(new QueryExecutionOptions
        {
            Mode = QueryExecutionMode.OutOfProcess,
            OutOfProcessHostPath = FixturePaths.QueryHostDllPath,
        }).ExecuteAsync(_handle, contextType, _db.ToRegistryEntry(), DatabaseProvider.Sqlite, request, CancellationToken.None);

        Assert.Equal("Alice", inProcess.Rows.Single()["Value"]);
        Assert.Equal("Alice", outOfProcess.Rows.Single()["Value"]);
    }

    private Type FindContextType() => DbContextScanner.FindDbContextTypes(_handle.Assembly).Descriptors
        .Single(descriptor => descriptor.Name == "SampleAppDbContext").ClrType;
}
