using DotnetEfCoreMcp.Server.AssemblyLoading;
using DotnetEfCoreMcp.Server.Connections;
using DotnetEfCoreMcp.Server.DbContextDiscovery;
using DotnetEfCoreMcp.Server.Migrations;
using EfSchemaCompare;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace DotnetEfCoreMcp.Server.Tests.Unit.TestSupport;

/// <summary>EfCore.SchemaCompare reflects over EF Core internals, so each of its releases only works with the
/// EF Core major it was built for. Until it publishes a release for the EF Core major the server is built
/// against, <c>compare_schema</c> reports that instead of comparing.</summary>
internal static class SchemaCompareSupport
{
    public static int EfCoreMajor { get; } = typeof(DbContext).Assembly.GetName().Version!.Major;

    public static bool IsAvailable { get; } = typeof(CompareEfSql).Assembly.GetName().Version!.Major == EfCoreMajor;

    public const string UnavailableReason = "EfCore.SchemaCompare has no release for this EF Core major yet; covered by CompareSchema_WithoutACompatibleSchemaCompare_ReportsItClearly.";

    public static void SkipUnlessAvailable() => Assert.SkipUnless(IsAvailable, UnavailableReason);
}

public sealed class SchemaCompareUnavailableTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task CompareSchema_WithoutACompatibleSchemaCompare_ReportsItClearly()
    {
        Assert.SkipWhen(SchemaCompareSupport.IsAvailable, "EfCore.SchemaCompare supports this EF Core major, so the fallback is never taken.");

        var handle = new AssemblyLoaderService().Load(FixturePaths.ModelShapesAppDllPath);
        var contextType = DbContextScanner.FindDbContextTypes(handle.Assembly).Descriptors.Single().ClrType;
        var entry = _db.ToRegistryEntry();
        using (var setup = DbContextActivator.CreateInstance(contextType, entry, DatabaseProvider.Sqlite))
        {
            setup.Database.EnsureCreated();
        }

        var context = DbContextActivator.CreateInstance(contextType, entry, DatabaseProvider.Sqlite);
        var comparer = new SchemaComparer(new MigrationsOptions(), NullLogger<SchemaComparer>.Instance);

        var ex = await Assert.ThrowsAsync<MigrationInspectionException>(() =>
            comparer.CompareAsync(context, entry, DatabaseProvider.Sqlite, new SchemaComparisonRequest(), TestContext.Current.CancellationToken));

        Assert.Contains($"compare_schema is unavailable in this EF Core {SchemaCompareSupport.EfCoreMajor} build", ex.Message);
        Assert.Contains("known limitation", ex.Message);
        Assert.Contains("do not retry", ex.Message);
        Assert.Contains("list_migrations", ex.Message);
    }
}
