using System.Reflection;
using DotnetEfCoreMcp.Server.AssemblyLoading;
using Microsoft.EntityFrameworkCore;

namespace DotnetEfCoreMcp.Server.Tests.Unit.AssemblyLoading;

/// <summary>Unit tests for <see cref="SharedAssemblyResolver"/>, the piece that makes a target
/// referencing a newer EF Core patch than the server still unify on the server's single copy
/// instead of failing the bind and silently dropping every DbContext-derived type.</summary>
public sealed class SharedAssemblyResolverTests
{
    private static Version ServerEfCoreVersion =>
        typeof(DbContext).Assembly.GetName().Version!;

    [Fact]
    public void TryResolveFromDefaultContext_ExactVersion_ReturnsServerCopyWithoutWarning()
    {
        var requested = typeof(DbContext).Assembly.GetName();

        var resolved = SharedAssemblyResolver.TryResolveFromDefaultContext(requested, out var assembly, out var warning);

        Assert.True(resolved);
        Assert.Same(typeof(DbContext).Assembly, assembly);
        Assert.Null(warning);
    }

    [Fact]
    public void TryResolveFromDefaultContext_NewerRequestedVersion_StillReturnsServerCopy()
    {
        var requested = NewerThanServer();

        var resolved = SharedAssemblyResolver.TryResolveFromDefaultContext(requested, out var assembly, out _);

        // The whole point: the binder would refuse this reference, but simple-name resolution does
        // not consult the version at all, so type identity survives the patch gap.
        Assert.True(resolved);
        Assert.Same(typeof(DbContext).Assembly, assembly);
    }

    [Fact]
    public void TryResolveFromDefaultContext_NewerRequestedVersion_ReportsBothVersionsInWarning()
    {
        var requested = NewerThanServer();

        SharedAssemblyResolver.TryResolveFromDefaultContext(requested, out _, out var warning);

        // The warning is the actionable signal, so it has to name both versions - the old failure
        // mode reported "no DbContext found", which pointed at the wrong remedy entirely.
        Assert.NotNull(warning);
        Assert.Contains("Microsoft.EntityFrameworkCore", warning);
        Assert.Contains(requested.Version!.ToString(), warning);
        Assert.Contains(ServerEfCoreVersion.ToString(), warning);
    }

    [Fact]
    public void TryResolveFromDefaultContext_OlderRequestedVersion_ReturnsServerCopyWithoutWarning()
    {
        // A target behind the server binds fine on its own (equal-or-higher is satisfiable), so
        // there is nothing to warn about.
        var requested = new AssemblyName("Microsoft.EntityFrameworkCore")
        {
            Version = new Version(ServerEfCoreVersion.Major, ServerEfCoreVersion.Minor, 0, 0),
        };

        var resolved = SharedAssemblyResolver.TryResolveFromDefaultContext(requested, out var assembly, out var warning);

        Assert.True(resolved);
        Assert.Same(typeof(DbContext).Assembly, assembly);
        Assert.Null(warning);
    }

    [Fact]
    public void TryResolveFromDefaultContext_AssemblyTheServerDoesNotShip_ReturnsFalse()
    {
        var requested = new AssemblyName("Contoso.NotAShippedAssembly") { Version = new Version(1, 0, 0, 0) };

        var resolved = SharedAssemblyResolver.TryResolveFromDefaultContext(requested, out var assembly, out var warning);

        // Callers rely on false to mean "fall back to the target's own copy" rather than letting
        // the whole dependent type graph fail to load.
        Assert.False(resolved);
        Assert.Null(assembly);
        Assert.Null(warning);
    }

    [Fact]
    public void TryResolveFromDefaultContext_AssemblyTheServerDoesNotShip_KeepsReturningFalseWhenRepeated()
    {
        var requested = new AssemblyName("Contoso.AlsoNotShipped") { Version = new Version(1, 0, 0, 0) };

        // Misses are memoized, so the second call takes the cached path rather than re-attempting
        // the bind. It must still report false: a cached miss that reported true (or threw) would
        // break the fallback that keeps ASP.NET Core shared-framework assemblies loadable.
        Assert.False(SharedAssemblyResolver.TryResolveFromDefaultContext(requested, out _, out _));
        Assert.False(SharedAssemblyResolver.TryResolveFromDefaultContext(requested, out var assembly, out _));

        Assert.Null(assembly);
    }

    [Fact]
    public void TryResolveFromDefaultContext_DifferentMajorVersion_ThrowsNamingBothVersions()
    {
        var requested = new AssemblyName("Microsoft.EntityFrameworkCore")
        {
            Version = new Version(ServerEfCoreVersion.Major + 1, 0, 0, 0),
        };

        // EF Core guarantees binary compatibility only within a major version, so neither copy can
        // stand in for the other. Throwing beats returning false: false would make the caller load
        // the target's own copy, splitting DbContext's type identity and recreating the silent
        // "no DbContext found" failure this resolver exists to fix.
        var exception = Assert.Throws<AssemblyLoadFailedException>(
            () => SharedAssemblyResolver.TryResolveFromDefaultContext(requested, out _, out _));

        Assert.Contains(requested.Version!.ToString(), exception.Message, StringComparison.Ordinal);
        Assert.Contains(ServerEfCoreVersion.ToString(), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TryResolveFromDefaultContext_DifferentMajorVersion_NamesTheServerBuildThatMatchesTheTarget()
    {
        var newer = new AssemblyName("Microsoft.EntityFrameworkCore") { Version = new Version(ServerEfCoreVersion.Major + 1, 0, 0, 0) };
        var older = new AssemblyName("Microsoft.EntityFrameworkCore") { Version = new Version(ServerEfCoreVersion.Major - 1, 0, 0, 0) };

        var forNewer = Assert.Throws<AssemblyLoadFailedException>(
            () => SharedAssemblyResolver.TryResolveFromDefaultContext(newer, out _, out _));
        var forOlder = Assert.Throws<AssemblyLoadFailedException>(
            () => SharedAssemblyResolver.TryResolveFromDefaultContext(older, out _, out _));

        Assert.Contains($"DotnetEfCoreMcp.Server.EfCore{newer.Version!.Major}", forNewer.Message, StringComparison.Ordinal);
        Assert.Contains($"dotnet-efcore-mcp-ef{newer.Version.Major}", forNewer.Message, StringComparison.Ordinal);
        if (older.Version!.Major == 10)
        {
            Assert.Contains("package DotnetEfCoreMcp.Server,", forOlder.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains($"DotnetEfCoreMcp.Server.EfCore{older.Version.Major}", forOlder.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TryResolveFromDefaultContext_OlderMajorVersion_AlsoThrows()
    {
        var requested = new AssemblyName("Microsoft.EntityFrameworkCore")
        {
            Version = new Version(ServerEfCoreVersion.Major - 1, 0, 0, 0),
        };

        // A target on an older major is just as unsupported as a newer one, and previously got no
        // diagnostic at all because the binder happily satisfied it with the higher version.
        Assert.Throws<AssemblyLoadFailedException>(
            () => SharedAssemblyResolver.TryResolveFromDefaultContext(requested, out _, out _));
    }

    [Fact]
    public void TryResolveFromDefaultContext_OlderMajorReferenceTheTargetRollsForwardToServerMajor_ReturnsServerCopy()
    {
        var requested = new AssemblyName("Microsoft.EntityFrameworkCore") { Version = new Version(ServerEfCoreVersion.Major - 1, 0, 10, 0) };

        var resolved = SharedAssemblyResolver.TryResolveFromDefaultContext(requested, out var assembly, out var warning, () => ServerEfCoreVersion);

        // A library compiled against the previous major still runs on the target's own copy, which the host binds
        // the reference to because it is higher (#274), so the check judges that copy instead of the recorded one.
        Assert.True(resolved);
        Assert.Same(typeof(DbContext).Assembly, assembly);
        Assert.Null(warning);
    }

    [Fact]
    public void TryResolveFromDefaultContext_OlderMajorReferenceTheTargetRollsForwardPastServer_WarnsAboutTheTargetVersion()
    {
        var requested = new AssemblyName("Microsoft.EntityFrameworkCore") { Version = new Version(ServerEfCoreVersion.Major - 1, 0, 10, 0) };
        var targetVersion = NewerThanServer().Version!;

        var resolved = SharedAssemblyResolver.TryResolveFromDefaultContext(requested, out _, out var warning, () => targetVersion);

        Assert.True(resolved);
        Assert.NotNull(warning);
        Assert.Contains(targetVersion.ToString(), warning, StringComparison.Ordinal);
        Assert.Contains(ServerEfCoreVersion.ToString(), warning, StringComparison.Ordinal);
    }

    [Fact]
    public void TryResolveFromDefaultContext_OlderMajorReferenceTheTargetAlsoResolvesToOlderMajor_StillThrows()
    {
        var requested = new AssemblyName("Microsoft.EntityFrameworkCore") { Version = new Version(ServerEfCoreVersion.Major - 1, 0, 10, 0) };

        var exception = Assert.Throws<AssemblyLoadFailedException>(
            () => SharedAssemblyResolver.TryResolveFromDefaultContext(requested, out _, out _, () => requested.Version));

        Assert.Contains(requested.Version!.ToString(), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TryResolveFromDefaultContext_OlderMajorReferenceTheTargetResolvesToNewerMajorThanServer_StillThrows()
    {
        var requested = new AssemblyName("Microsoft.EntityFrameworkCore") { Version = new Version(ServerEfCoreVersion.Major - 1, 0, 10, 0) };
        var targetVersion = new Version(ServerEfCoreVersion.Major + 1, 0, 1, 0);

        var exception = Assert.Throws<AssemblyLoadFailedException>(
            () => SharedAssemblyResolver.TryResolveFromDefaultContext(requested, out _, out _, () => targetVersion));

        Assert.Contains(targetVersion.ToString(), exception.Message, StringComparison.Ordinal);
        Assert.Contains($"DotnetEfCoreMcp.Server.EfCore{targetVersion.Major}", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TryResolveFromDefaultContext_NewerMajorReferenceTheTargetResolvesLower_StillThrows()
    {
        // The host never binds a reference to a lower version, so a lower target copy cannot excuse the gap.
        var requested = new AssemblyName("Microsoft.EntityFrameworkCore") { Version = new Version(ServerEfCoreVersion.Major + 1, 0, 0, 0) };

        Assert.Throws<AssemblyLoadFailedException>(
            () => SharedAssemblyResolver.TryResolveFromDefaultContext(requested, out _, out _, () => ServerEfCoreVersion));
    }

    [Fact]
    public void TryResolveFromDefaultContext_OlderMajorReferenceTheTargetDoesNotDescribe_StillThrows()
    {
        var requested = new AssemblyName("Microsoft.EntityFrameworkCore") { Version = new Version(ServerEfCoreVersion.Major - 1, 0, 10, 0) };

        Assert.Throws<AssemblyLoadFailedException>(
            () => SharedAssemblyResolver.TryResolveFromDefaultContext(requested, out _, out _, () => null));
    }

    [Fact]
    public void TryResolveFromDefaultContext_SameMajorReference_DoesNotConsultTheTarget()
    {
        var requested = NewerThanServer();

        SharedAssemblyResolver.TryResolveFromDefaultContext(requested, out _, out _, () => throw new InvalidOperationException("Only a major-version gap needs the target's version."));
    }
    [Fact]
    public void TryResolveFromDefaultContext_RuntimeLibraryOlderMajorThanServerCopy_ReturnsServerCopyWithoutWarning()
    {
        var shipped = typeof(Microsoft.Extensions.Logging.ILogger).Assembly.GetName();
        var requested = new AssemblyName(shipped.Name!) { Version = new Version(shipped.Version!.Major - 1, 0, 0, 0) };

        var resolved = SharedAssemblyResolver.TryResolveFromDefaultContext(requested, out var assembly, out var warning);

        // The server rolls forward to the newest installed runtime, so a target built a release earlier
        // references a lower major of Microsoft.Extensions.* than the server holds (#202). That is
        // forward compatible, unlike the same gap on EF Core, which the tests above keep rejecting.
        Assert.True(resolved);
        Assert.Same(typeof(Microsoft.Extensions.Logging.ILogger).Assembly, assembly);
        Assert.Null(warning);
    }

    [Fact]
    public void TryResolveFromDefaultContext_RuntimeLibraryNewerMajorThanServerCopy_StillThrows()
    {
        var shipped = typeof(Microsoft.Extensions.Logging.ILogger).Assembly.GetName();
        var requested = new AssemblyName(shipped.Name!) { Version = new Version(shipped.Version!.Major + 1, 0, 0, 0) };

        Assert.Throws<AssemblyLoadFailedException>(
            () => SharedAssemblyResolver.TryResolveFromDefaultContext(requested, out _, out _));
    }
    private static AssemblyName NewerThanServer() =>
        new("Microsoft.EntityFrameworkCore")
        {
            Version = new Version(
                ServerEfCoreVersion.Major,
                ServerEfCoreVersion.Minor,
                ServerEfCoreVersion.Build + 2,
                ServerEfCoreVersion.Revision),
        };
}
