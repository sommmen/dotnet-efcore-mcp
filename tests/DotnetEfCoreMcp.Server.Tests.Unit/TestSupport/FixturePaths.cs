using System.Reflection;
using System.Runtime.Versioning;

namespace DotnetEfCoreMcp.Server.Tests.Unit.TestSupport;

/// <summary>Resolves paths to separately-built fixture assemblies. The fixtures are intentionally
/// not compile-time project references so tests exercise the real compiled-DLL loading path.</summary>
public static class FixturePaths
{
    /// <summary>The target framework the test project itself is built for (<c>net10.0</c>, or <c>net11.0</c> in the
    /// EF Core 11 flavour); the server, query host and fixtures are always built for the same one. Read from the
    /// assembly because the artifacts output folder has no target framework segment.</summary>
    public static string TargetFramework { get; } = GetTargetFramework();

    public static string SampleAppDllPath => GetFixtureDllPath("SampleApp", "SampleApp.dll");

    public static string QueryHostDllPath => GetQueryHostDllPath();

    /// <summary>The server's own build output, used by tests that must start the real stdio MCP
    /// server process rather than call into it in-process.</summary>
    public static string ServerDllPath => GetSourceProjectDllPath("DotnetEfCoreMcp.Server", "DotnetEfCoreMcp.Server.dll");

    /// <summary>The CLI-only flavour of the server (<c>DotNetEfCore.Cli</c>, command <c>efcore-cli</c>), built by the test project into the <c>cli</c> artifacts root.</summary>
    public static string CliOnlyServerDllPath => GetCliOnlyServerDllPath();

    private static string GetCliOnlyServerDllPath()
    {
        var artifactsRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
        foreach (var config in new[] { "debug", "release" })
        {
            var candidate = Path.Combine(artifactsRoot, "cli", "bin", "DotnetEfCoreMcp.Server", config, "DotnetEfCoreMcp.Server.dll");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException($"The CLI-only server build was not found under {Path.Combine(artifactsRoot, "cli")}. Build the test project first; it builds the server with -p:CliOnly=true.");
    }
    private static string GetQueryHostDllPath()
        => GetSourceProjectDllPath("DotnetEfCoreMcp.QueryHost", "DotnetEfCoreMcp.QueryHost.dll");

    private static string GetSourceProjectDllPath(string projectName, string assemblyFileName)
        => GetArtifactsDllPath(projectName, assemblyFileName);

    /// <summary>References <c>Microsoft.Extensions.Logging.Abstractions</c> 9.0.0.0, a lower major than any copy the
    /// server process can have loaded; see <c>SharedAssemblyResolver</c> and #202.</summary>
    public static string OlderLoggingTargetAppDllPath
    {
        get
        {
            // The EF Core 11 SDK prunes the older Logging.Abstractions reference (NU1510), so only the EF Core 10 build builds this fixture.
            Assert.SkipUnless(NewerEfCoreAppApplies, "OlderLoggingTargetApp pins an older Microsoft.Extensions major and only applies to the EF Core 10 build.");
            return GetFixtureDllPath("OlderLoggingTargetApp", "OlderLoggingTargetApp.dll");
        }
    }

    public static string NoContextAppDllPath => GetFixtureDllPath("NoContextApp", "NoContextApp.dll");

    public static string BrokenDependencyAppDllPath => GetFixtureDllPath("BrokenDependencyApp", "BrokenDependencyApp.dll");

    public static string PackageDependencyAppDllPath => GetFixtureDllPath("PackageDependencyApp", "PackageDependencyApp.dll");

    public static string IdentityAppDllPath => GetFixtureDllPath("IdentityApp", "IdentityApp.dll");

    /// <summary>A fixture that pins EF Core one patch ABOVE the version the server itself
    /// references, which is the ordinary situation for a target project that updated EF Core
    /// before the MCP server did. Every other fixture inherits the server's version through
    /// Central Package Management, so only this one exercises the version-unification path in
    /// <c>TargetAssemblyLoadContext.Load</c>.</summary>
    public static string NewerEfCoreAppDllPath
    {
        get
        {
            // The fixture pins an EF Core 10 patch, so only the EF Core 10 build of the suite builds it; an EF Core 11
            // build has no newer patch to pin yet. See tests/Fixtures/NewerEfCoreApp/README.md.
            Assert.SkipUnless(NewerEfCoreAppApplies, "NewerEfCoreApp pins an EF Core 10 patch and only applies to the EF Core 10 build.");
            return GetFixtureDllPath("NewerEfCoreApp", "NewerEfCoreApp.dll");
        }
    }

    /// <summary>A net11.0 app that restores EF Core 11 around a library compiled against EF Core 10, so the app's
    /// <c>.deps.json</c> resolves EF Core 11 for a reference recorded as 10.0.14.0 (#274).</summary>
    public static string RollForwardAppDllPath
    {
        get
        {
            Assert.SkipUnless(RollForwardAppApplies, "RollForwardApp targets net11.0 and EF Core 11, so it only applies to the EF Core 11 build.");
            return GetFixtureDllPath("RollForwardApp", "RollForwardApp.dll");
        }
    }

    public static bool RollForwardAppApplies { get; } = typeof(Microsoft.EntityFrameworkCore.DbContext).Assembly.GetName().Version!.Major == 11;

    public static bool NewerEfCoreAppApplies { get; } = typeof(Microsoft.EntityFrameworkCore.DbContext).Assembly.GetName().Version!.Major == 10;

    /// <summary>The DbContext-only half of the split-assembly fixture pair: contains
    /// <c>SplitContextApp.SplitDbContext</c> but no migrations.</summary>
    public static string SplitContextAppDllPath => GetFixtureDllPath("SplitContextApp", "SplitContextApp.dll");

    /// <summary>The migrations-only half of the split-assembly fixture pair: contains an EF Core
    /// migration for <c>SplitContextApp.SplitDbContext</c> (via ProjectReference) but no DbContext
    /// of its own, simulating scenarios like <c>AuthDbContext</c> in <c>OPG.DAL</c> with migrations
    /// in <c>OPG.AuthApi</c>.</summary>
    public static string SplitMigrationsAppDllPath => GetFixtureDllPath("SplitMigrationsApp", "SplitMigrationsApp.dll");

    /// <summary>Many-to-many join entities (shared CLR type), a generic entity and a keyless view entity.</summary>
    public static string ModelShapesAppDllPath => GetFixtureDllPath("ModelShapesApp", "ModelShapesApp.dll");

    /// <summary>Migrations for <c>SplitContextApp.SplitDbContext</c> in a project whose own output folder holds
    /// a dependency (<c>PrivateDependencyLib</c>) that the DbContext assembly's folder does not.</summary>
    public static string PrivateDepMigrationsAppDllPath => GetFixtureDllPath("PrivateDepMigrationsApp", "PrivateDepMigrationsApp.dll");

    private static string GetFixtureDllPath(string fixtureName, string assemblyFileName)
        => GetArtifactsDllPath(fixtureName, assemblyFileName);

    // Tests run from <repo>/.a/bin/<TestProject>/<config>, so the artifacts root is three levels up.
    private static string GetArtifactsDllPath(string projectName, string assemblyFileName)
    {
        var artifactsRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
        foreach (var config in new[] { "debug", "release" })
        {
            var candidate = Path.Combine(artifactsRoot, "bin", projectName, config, assemblyFileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException(
            $"{assemblyFileName} not found under {Path.Combine(artifactsRoot, "bin", projectName)}{Path.DirectorySeparatorChar}{{debug,release}}. " +
            "Build the solution first; fixtures are built by the test project's BuildFixtureAssemblies pre-build target.");
    }

    private static string GetTargetFramework()
    {
        var attribute = typeof(FixturePaths).Assembly.GetCustomAttribute<TargetFrameworkAttribute>()!;
        return "net" + new FrameworkName(attribute.FrameworkName).Version.ToString(2);
    }
}

