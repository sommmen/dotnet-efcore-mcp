using System.Reflection;
using System.Runtime.InteropServices;
using DotnetEfCoreMcp.Server.AssemblyLoading;
using DotnetEfCoreMcp.Server.DbContextDiscovery;
using DotnetEfCoreMcp.Server.Tests.Unit.TestSupport;

namespace DotnetEfCoreMcp.Server.Tests.Unit.AssemblyLoading;

/// <summary>A library compiled against EF Core 10 inside an app whose own dependency closure resolves EF Core 11 (#274).
/// The host binds the library's reference to the app's higher copy, so the server must judge the version the app's
/// <c>.deps.json</c> resolves instead of the one recorded in the library's metadata.</summary>
public sealed class TargetAssemblyRolledForwardEfCoreTests
{
    [Fact]
    public void Fixture_LibraryReferencesAnOlderEfCoreMajorThanTheAppResolves()
    {
        var directory = Path.GetDirectoryName(FixturePaths.RollForwardAppDllPath)!;
        using var metadata = new MetadataLoadContext(new PathAssemblyResolver(Directory.GetFiles(RuntimeEnvironment.GetRuntimeDirectory(), "*.dll")));

        var library = metadata.LoadFromAssemblyPath(Path.Combine(directory, "RollForwardLib.dll"));
        var recorded = library.GetReferencedAssemblies().Single(name => name.Name == "Microsoft.EntityFrameworkCore").Version!;
        var deps = File.ReadAllText(Path.Combine(directory, "RollForwardApp.deps.json"));

        Assert.Equal(10, recorded.Major);
        Assert.Contains("\"Microsoft.EntityFrameworkCore/11.", deps, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_DependencyCompiledAgainstOlderEfCoreMajorThatTheTargetRollsForward_DiscoversItsDbContext()
    {
        var handle = new AssemblyLoaderService().Load(FixturePaths.RollForwardAppDllPath);
        try
        {
            var result = DbContextScanner.FindDbContextTypes(handle.Assembly);

            Assert.Contains(result.Descriptors, descriptor => descriptor.Name == "AppDbContext");
            Assert.Empty(result.TypeLoadWarnings);
            Assert.Empty(result.AssemblyLoadFailureReasons);
        }
        finally
        {
            handle.Unload();
        }
    }
}
