using EfSchemaCompare;
using Microsoft.EntityFrameworkCore;

namespace DotnetEfCoreMcp.Server.Tests.TestSupport;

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
