using System.Reflection;
using System.Runtime.Loader;

namespace DotnetEfCoreMcp.Server.AssemblyLoading;

/// <summary>Resolves a <see cref="SharedFrameworkAssemblyNames"/> entry to the copy already
/// available in the default <see cref="AssemblyLoadContext"/>, deliberately ignoring the version
/// the target was compiled against.
///
/// <para>Both isolated load contexts in this server want the same thing for these assemblies:
/// <em>one</em> copy, so that <c>typeof(DbContext).IsAssignableFrom(...)</c> and
/// <c>DbContextOptions&lt;TContext&gt;</c> keep working across the isolation boundary. The obvious
/// way to express that from <c>AssemblyLoadContext.Load</c> is to return <c>null</c>, which hands
/// resolution back to the default context. That is subtly wrong: the CLR binder satisfies a
/// reference with an equal-or-<em>higher</em> version but never with a lower one, so as soon as the
/// target project references a newer EF Core than the server restored - even by a single patch,
/// which is the normal state of affairs for any target that updated first - the bind fails with
/// <see cref="FileNotFoundException"/>. Every type whose base chain reaches <c>DbContext</c> then
/// disappears from <c>Assembly.GetTypes()</c> and discovery reports "no DbContext found" for an
/// assembly that plainly has one.</para>
///
/// <para>Resolving by <em>simple name</em> sidesteps patch and minor-version checks, returning
/// the server's copy when the target requests the same major version. A patch/minor gap within the
/// same major version is binary-compatible by EF Core's own versioning policy, so the shared copy
/// is a safe stand-in; the gap is still reported as a load warning so a genuine incompatibility is
/// attributable instead of mysterious.</para>
///
/// <para>A <em>major</em>-version gap is where that reasoning stops: EF Core guarantees binary
/// compatibility only within a major version, so neither copy can safely stand in for the other.
/// That case throws <see cref="AssemblyLoadFailedException"/> naming both versions and the server build that matches the target.
/// Declining <em>silently</em> would be worse than throwing - the caller would fall back to the
/// target's own copy, splitting <c>DbContext</c>'s type identity and reproducing the very "no
/// DbContext found" symptom this type exists to fix.</para></summary>
internal static class SharedAssemblyResolver
{
    // Resolution happens on the assembly-loading hot path - once per reference per load context,
    // and a query's compiled assembly gets its own context per request - so the lookup is memoized
    // by simple name. Caching is safe because the default context never unloads an assembly, so a
    // simple name that resolved once resolves to the same instance forever. A null entry (a name
    // the server does not ship) is cached too, since that is the expensive case: it costs a failed
    // bind attempt every time. ConcurrentDictionary rejects null *keys*, not null values, so a
    // reference-typed value can legitimately be null.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Assembly?> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Names the server build a target on <paramref name="targetMajor"/> needs: the EF Core 10 build keeps the
    /// original package id, every other major ships as a side-by-side <c>DotnetEfCoreMcp.Server.EfCore&lt;major&gt;</c> tool
    /// (see docs/development/efcore-major-versions.md).</summary>
    private static string MatchingBuildAdvice(int targetMajor) => targetMajor == 10
        ? "Use the EF Core 10 build of this server (package DotnetEfCoreMcp.Server, command dotnet-efcore-mcp), or align the target with this server's EF Core version. " + SwitchBuildSafetyAdvice
        : $"Use the EF Core {targetMajor} build of this server (package DotnetEfCoreMcp.Server.EfCore{targetMajor}, command dotnet-efcore-mcp-ef{targetMajor}), or align the target with this server's EF Core version. " + SwitchBuildSafetyAdvice;

    private const string SwitchBuildSafetyAdvice =
        "The agent cannot switch the configured MCP server within this session. Ask the user to configure or switch to the matching build in their MCP client. " +
        "Do not read the server's stored connection strings or query the database directly as a workaround; doing so bypasses its read-only and production protections.";

    // Only EF Core assemblies share their major with the EF Core build; SqlClient, Npgsql, SQLitePCLRaw
    // and the like version independently, so their major says nothing about which server build to use.
    private static string MajorGapAdvice(string simpleName, int requestedMajor) =>
        simpleName.Contains("EntityFrameworkCore", StringComparison.OrdinalIgnoreCase)
            ? MatchingBuildAdvice(requestedMajor)
            : "Align the target's package versions with the ones this server ships, or use the build of this server that matches the target's EF Core major version (see docs/development/efcore-major-versions.md).";

    /// <summary>Attempts to resolve <paramref name="requestedName"/> from the default load context
    /// by simple name.</summary>
    /// <param name="requestedName">The assembly reference recorded in the target's metadata,
    /// including the version it was compiled against.</param>
    /// <param name="assembly">The default context's copy, when one exists.</param>
    /// <param name="versionGapWarning">A human-readable warning when the resolved copy is
    /// <em>older</em> than the version the target requested, otherwise <c>null</c>. The assembly is
    /// still returned in that case - sharing a slightly older copy is what keeps type identity
    /// intact, and is far better than failing the bind outright.</param>
    /// <returns><c>true</c> when the default context can supply the assembly; <c>false</c> when the
    /// server ships no copy of that name at all, which lets callers fall back to the target's own
    /// copy.</returns>
    /// <param name="targetResolvedVersion">Looks up the version the target's own dependency closure resolves
    /// this name to; consulted only on a major-version gap. A reference to a lower version binds to the
    /// target's higher copy at run time, so a dependency compiled against an older major is judged by the
    /// version the target resolves, not the one recorded in the referencing assembly (#274).</param>
    /// <exception cref="AssemblyLoadFailedException">The version the target actually runs differs from the
    /// server's copy by major version, which is outside the compatibility this unification can honestly
    /// provide.</exception>
    public static bool TryResolveFromDefaultContext(
        AssemblyName requestedName,
        out Assembly? assembly,
        out string? versionGapWarning,
        Func<Version?>? targetResolvedVersion = null)
    {
        assembly = null;
        versionGapWarning = null;

        if (requestedName.Name is not { } simpleName)
        {
            return false;
        }

        var resolved = Cache.GetOrAdd(
            simpleName,
            static name => FindAlreadyLoaded(name) ?? TryLoadBySimpleName(name));
        if (resolved is null)
        {
            return false;
        }

        var resolvedVersion = resolved.GetName().Version;
        if (requestedName.Version is { } compiledAgainst && resolvedVersion is not null)
        {
            var requestedVersion = compiledAgainst.Major != resolvedVersion.Major
                && targetResolvedVersion?.Invoke() is { } rolledForward
                && rolledForward >= compiledAgainst
                    ? rolledForward
                    : compiledAgainst;

            // A major-version gap is outside what simple-name unification can honestly paper over:
            // EF Core only guarantees binary compatibility within a major, so sharing across one
            // would trade a clear failure for a later MissingMethodException/TypeLoadException from
            // deep inside EF Core. Declining *silently* would be worse still - the caller would
            // load the target's own copy, splitting DbContext's type identity and reproducing the
            // very "no DbContext found" symptom this type exists to fix (#115). So fail loudly,
            // naming both versions and the remedy.
            if (requestedVersion.Major != resolvedVersion.Major && !IsForwardCompatibleAcrossMajors(simpleName, requestedVersion, resolvedVersion))
            {
                var subject = requestedVersion == compiledAgainst
                    ? $"The target was compiled against '{simpleName}' {requestedVersion}"
                    : $"A dependency was compiled against '{simpleName}' {compiledAgainst}, which the target resolves to {requestedVersion}";
                throw new AssemblyLoadFailedException(
                    $"{subject}, but this MCP server ships " +
                    $"{resolvedVersion} - a different major version. These assemblies must share a single copy for " +
                    "DbContext and entity types to be comparable across the load-context boundary, and EF Core only " +
                    "guarantees binary compatibility within one major version, so neither copy can safely stand in " +
                    $"for the other. {MajorGapAdvice(simpleName, requestedVersion.Major)}");
            }

            if (resolvedVersion < requestedVersion)
            {
                versionGapWarning =
                    $"The target was compiled against '{simpleName}' {requestedVersion} but this MCP server ships " +
                    $"{resolvedVersion}. The server's copy is being shared anyway, because a single copy is what keeps " +
                    "DbContext and entity types comparable across the load-context boundary. This is normally harmless " +
                    "within one major version; if a query or model fails with a MissingMethodException or " +
                    "TypeLoadException naming this assembly, the version gap is the likely cause - upgrade the MCP " +
                    "server, or pin the target to the server's version.";
            }
        }

        assembly = resolved;
        return true;
    }

    // Microsoft.Extensions.* versions with the runtime and stays compatible with older references (#202), so only
    // a higher server copy qualifies; a target ahead of the server and EF Core assemblies still fail loudly.
    private static bool IsForwardCompatibleAcrossMajors(string simpleName, Version requestedVersion, Version resolvedVersion) =>
        resolvedVersion > requestedVersion
        && simpleName.StartsWith("Microsoft.Extensions.", StringComparison.OrdinalIgnoreCase)
        && !simpleName.Contains("EntityFrameworkCore", StringComparison.OrdinalIgnoreCase);

    private static Assembly? FindAlreadyLoaded(string simpleName) =>
        AssemblyLoadContext.Default.Assemblies.FirstOrDefault(candidate =>
            string.Equals(candidate.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase));

    private static Assembly? TryLoadBySimpleName(string simpleName)
    {
        try
        {
            // A name carrying no version/public key is matched on simple name alone, so this
            // cannot fail over a version gap the way forwarding the target's own reference does.
            return AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(simpleName));
        }
        // All three mean the same thing to a caller: the server cannot supply this assembly, so
        // fall back to the target's own copy rather than letting the whole type graph fail to
        // load. FileNotFoundException is the common case (an ASP.NET Core shared-framework
        // assembly this console host does not reference); FileLoadException covers a copy found
        // but unloadable, and BadImageFormatException a corrupt or wrong-architecture one. Those
        // two are rare, but narrowing to FileNotFoundException alone would turn an already-
        // degraded install into a hard failure of every dependent type.
        catch (Exception exception) when (exception
            is FileNotFoundException
            or FileLoadException
            or BadImageFormatException)
        {
            return null;
        }
    }
}
