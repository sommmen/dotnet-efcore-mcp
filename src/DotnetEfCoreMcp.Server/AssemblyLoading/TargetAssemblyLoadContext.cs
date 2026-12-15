using System.Reflection;
using System.Runtime.Loader;

namespace DotnetEfCoreMcp.Server.AssemblyLoading;

/// <summary>A collectible, isolated <see cref="AssemblyLoadContext"/> used to load a single target
/// project's compiled output. Being collectible lets the server unload a previously loaded target
/// assembly (e.g. after the target project is rebuilt) without restarting the whole MCP server
/// process. Dependency resolution uses <see cref="AssemblyDependencyResolver"/> against the target
/// assembly's own <c>.deps.json</c> so its EF Core / provider DLLs sitting alongside it in the same
/// output folder are found automatically instead of falling back to whatever happens to already be
/// loaded in the default context, and falls back to <see cref="TargetDependencyProbe"/> for the
/// NuGet-cache and shared-framework assets <see cref="AssemblyDependencyResolver"/> cannot see.</summary>
internal sealed class TargetAssemblyLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;
    private readonly TargetDependencyProbe _probe;

    // Resolvers for assemblies added next to the main target (a migrations assembly in another
    // project): such an assembly's own dependencies sit in its output folder and .deps.json, which
    // the main target's resolver knows nothing about. Searched after the main target's.
    private readonly System.Collections.Concurrent.ConcurrentQueue<(AssemblyDependencyResolver Resolver, TargetDependencyProbe Probe)> _additionalResolvers = new();

    // Every path this context has itself loaded from disk (the main assembly plus any
    // non-shared dependency resolved via _resolver/_probe). Populated only by
    // LoadAssemblyFromStream, so it always reflects exactly what was loaded *into this context*
    // - shared assemblies resolved by returning null from Load() (and therefore satisfied by the
    // default context) are deliberately excluded, since those already have a <c>MetadataReference</c>
    // available through the server's own PackageReference-restored copies. A thread-safe
    // collection is used because AssemblyLoadContext.Load can be re-entered (e.g. resolving one
    // dependency's own dependencies) while another thread is concurrently probing the target.
    private readonly System.Collections.Concurrent.ConcurrentBag<string> _loadedAssemblyPaths = new();

    // Simple name -> the exact path it was loaded from, used by LoadAdditionalAssembly to detect
    // when a caller requests a different DLL path that happens to share a simple name with
    // something already loaded into this context (e.g. a same-named assembly at a different
    // location) so that case can fail fast instead of silently substituting the wrong assembly.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _loadedAssemblyPathsByName = new(StringComparer.OrdinalIgnoreCase);

    // Shared-assembly version gaps noticed while resolving this target's references, keyed by
    // simple name so the same gap reported for several references is only surfaced once. Written
    // from Load(), which the runtime can re-enter on multiple threads.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _sharedAssemblyVersionWarnings = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _mainAssemblyPath;

    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _additionalDirectories = new();

    public TargetAssemblyLoadContext(string mainAssemblyPath, string name)
        : base(name, isCollectible: true)
    {
        _mainAssemblyPath = mainAssemblyPath;
        _resolver = new AssemblyDependencyResolver(mainAssemblyPath);
        _probe = TargetDependencyProbe.Create(mainAssemblyPath);
    }

    /// <summary>Non-fatal problems found while preparing dependency resolution for this target
    /// (e.g. a required shared framework that is not installed, or a shared assembly the target
    /// references at a newer version than the server ships). Surfaced as load warnings so a
    /// partially resolvable target explains itself instead of failing opaquely at type-load
    /// time.</summary>
    public IReadOnlyList<string> DependencyDiagnostics =>
        [.. _probe.Diagnostics, .. _additionalResolvers.SelectMany(pair => pair.Probe.Diagnostics), .. _sharedAssemblyVersionWarnings.Values];

    /// <summary>The directories this context probes for dependencies by file name: the main target's
    /// own folder, then the folder of every additional assembly loaded beside it. Used to say where a
    /// missing dependency was looked for.</summary>
    public IReadOnlyList<string> ProbedDirectories =>
        [.. new[] { Path.GetDirectoryName(_mainAssemblyPath)! }
            .Concat(_additionalDirectories.ToArray())
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>File-system paths of every assembly actually loaded into this context so far (the
    /// main target assembly plus any non-shared dependency resolved for it), in no particular
    /// order and without duplicates. Used to build a curated <c>MetadataReference</c> list for
    /// compiling user-authored queries against this exact target - see
    /// <c>docs/development/roslyn-user-query.md</c>. Does not include assemblies satisfied by the
    /// default load context (see <see cref="SharedFrameworkAssemblyNames"/>); callers needing those already
    /// have a same-identity copy available via the server's own package references.</summary>
    public IReadOnlyCollection<string> LoadedAssemblyPaths => _loadedAssemblyPaths;

    /// <summary>Reads an assembly (and optional symbols) from disk into a stream and loads it into
    /// this context. The file streams are disposed immediately after loading, so the build output
    /// is never locked by this context and MSBuild can freely replace it between rebuilds.</summary>
    private Assembly LoadAssemblyFromStream(string assemblyPath)
    {
        using var assemblyStream = File.OpenRead(assemblyPath);
        var symbolPath = Path.ChangeExtension(assemblyPath, ".pdb");
        Assembly assembly;
        if (!File.Exists(symbolPath))
        {
            assembly = LoadFromStream(assemblyStream);
        }
        else
        {
            using var symbolStream = File.OpenRead(symbolPath);
            assembly = LoadFromStream(assemblyStream, symbolStream);
        }

        _loadedAssemblyPaths.Add(assemblyPath);
        if (assembly.GetName().Name is { } loadedSimpleName)
        {
            // TryAdd (not the indexer) so the *first* path a simple name was loaded from is the
            // one collision detection compares against for the lifetime of this context. Using
            // the indexer here would let any later load of the same simple name (e.g. a
            // dependency resolved a second time via Load() below) silently overwrite the
            // recorded path, defeating LoadAdditionalAssembly's same-name/different-path check.
            _loadedAssemblyPathsByName.TryAdd(loadedSimpleName, assemblyPath);
        }

        return assembly;
    }

    public Assembly LoadMainAssembly(string assemblyPath) => LoadAssemblyFromStream(assemblyPath);

    /// <summary>Loads an assembly other than the main target assembly into this same context by
    /// explicit file path - used to resolve a <c>migrationsAssembly</c> parameter that names a DLL
    /// not already a resolvable dependency of the main target (see
    /// <see cref="AssemblyLoaderService.ResolveMigrationsAssembly"/>). Idempotent: if an assembly
    /// with the same simple name was already loaded into this context from the *same* path (e.g.
    /// because it's a dependency of the main target, or a previous call already loaded it), the
    /// existing instance is returned instead of loading a second, distinctly-identified copy - EF
    /// Core matches migrations to a <see cref="Microsoft.EntityFrameworkCore.DbContext"/> by <see cref="Type"/> reference
    /// equality, so a second copy of the same assembly would silently fail to associate. If the
    /// simple name instead collides with an assembly already loaded from a *different* path,
    /// silently returning that unrelated assembly could produce wrong migrations, so this throws
    /// instead.</summary>
    /// <exception cref="AssemblyLoadFailedException">A same-named assembly is already loaded into
    /// this context from a different path than <c>assemblyPath</c>.</exception>
    // File systems are case-insensitive on Windows/macOS but case-sensitive on Linux. Comparing
    // paths with OrdinalIgnoreCase unconditionally would treat two distinct files on Linux that
    // differ only in casing as "the same" path, silently substituting the wrong assembly instead
    // of the fail-fast collision error below.
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    public Assembly LoadAdditionalAssembly(string assemblyPath)
    {
        var simpleName = AssemblyName.GetAssemblyName(assemblyPath).Name;
        if (simpleName is not null && _loadedAssemblyPathsByName.TryGetValue(simpleName, out var loadedFromPath))
        {
            if (!string.Equals(loadedFromPath, assemblyPath, PathComparison))
            {
                throw new AssemblyLoadFailedException(
                    $"An assembly named '{simpleName}' is already loaded into this target from a different path ('{loadedFromPath}'). " +
                    $"It cannot also be loaded from '{assemblyPath}' - use a distinctly-named assembly, or ensure the migrations assembly and the main target assembly's dependencies do not collide.");
            }

            var alreadyLoaded = Assemblies.FirstOrDefault(a => string.Equals(a.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase));
            if (alreadyLoaded is not null)
            {
                return alreadyLoaded;
            }
        }

        RegisterAdditionalDependencies(assemblyPath);
        return LoadAssemblyFromStream(assemblyPath);
    }

    private void RegisterAdditionalDependencies(string assemblyPath)
    {
        var directory = Path.GetDirectoryName(assemblyPath)!;
        if (string.Equals(directory, Path.GetDirectoryName(_mainAssemblyPath), PathComparison)
            || _additionalDirectories.Contains(directory, StringComparer.Ordinal))
        {
            return;
        }

        _additionalDirectories.Enqueue(directory);
        _additionalResolvers.Enqueue((new AssemblyDependencyResolver(assemblyPath), TargetDependencyProbe.Create(assemblyPath)));
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (assemblyName.Name is not null && SharedFrameworkAssemblyNames.Value.Contains(assemblyName.Name))
        {
            // Resolved by *simple name* rather than by returning null. Returning null delegates to
            // the default context but forwards the target's own reference, including the version it
            // was compiled against - and the CLR binder will not satisfy that with an older copy,
            // so a target one EF Core patch ahead of the server fails the bind and loses every
            // DbContext-derived type. See SharedAssemblyResolver for the full story.
            if (SharedAssemblyResolver.TryResolveFromDefaultContext(assemblyName, out var shared, out var warning, () => ResolveTargetVersion(assemblyName)))
            {
                if (warning is not null)
                {
                    _sharedAssemblyVersionWarnings.TryAdd(assemblyName.Name, warning);
                }

                return shared;
            }

            // The server has no copy at all (e.g. an ASP.NET Core shared-framework assembly this
            // console host does not reference). Falling through to the probe below loads the
            // target's own copy, which costs type identity for that one assembly but keeps the rest
            // of the type graph loadable - strictly better than failing every dependent type.
            return ResolveFromTarget(assemblyName);
        }

        // Only assemblies that can be located for this specific target (its own code, and any
        // dependency not already shared above) are loaded into this isolated context. Dependencies
        // are loaded from stream (not path) so rebuilds can replace them without fighting an open
        // file lock.
        //
        // AssemblyDependencyResolver is tried first because it applies the host's own asset
        // selection rules, but it only succeeds when the target output carries probing-path
        // information. For a plain class library it returns null for every NuGet package, so
        // TargetDependencyProbe re-resolves those against the restore package folders and the
        // installed shared frameworks. Returning null from here lets anything neither can find
        // (System.*, Microsoft.Extensions.*, our own server assembly) fall back to the default
        // context, which is the correct home for genuinely shared framework types.
        return ResolveFromTarget(assemblyName);
    }

    /// <summary>Locates <paramref name="simpleName"/> within this target's own dependency closure
    /// without loading it, so a caller can build a <c>MetadataReference</c> against the exact copy
    /// the target was built against. Resolution is by simple name only, deliberately ignoring
    /// version, mirroring <see cref="SharedAssemblyResolver"/>.
    ///
    /// <para>Needed because <see cref="LoadedAssemblyPaths"/> excludes
    /// <see cref="SharedFrameworkAssemblyNames"/> entries - those are satisfied at runtime by the
    /// default context's single copy - yet the Roslyn query compiler still needs a path for them,
    /// and the server's copy is not always a usable <em>reference</em>: Roslyn applies the CLR
    /// binder's exact-or-higher version rule, so a target one EF Core patch ahead of the server
    /// cannot be compiled against the server's older reference at all (#118).</para></summary>
    /// <returns>The file path, or <c>null</c> when this target's closure does not describe
    /// it.</returns>
    public string? TryResolveReferencePath(string simpleName)
    {
        AssemblyName assemblyName;
        try
        {
            assemblyName = new AssemblyName(simpleName);
        }
        catch (Exception ex) when (ex is ArgumentException or FileLoadException)
        {
            return null;
        }

        return ResolvePath(assemblyName);
    }

    /// <summary>Whether this target's own <c>.deps.json</c> describes <paramref name="simpleName"/>.
    /// Unlike <see cref="TryResolveReferencePath"/> this deliberately skips the
    /// <see cref="TargetDependencyProbe"/> fallback, which searches the NuGet cache and shared
    /// frameworks and so answers "is this assembly obtainable" rather than "does this target use
    /// it" - every target would look like it referenced every provider.</summary>
    public bool ReferencesAssembly(string simpleName)
    {
        try
        {
            return _resolver.ResolveAssemblyToPath(new AssemblyName(simpleName)) is not null;
        }
        catch (Exception ex) when (ex is ArgumentException or FileLoadException)
        {
            return false;
        }
    }

    /// <summary>Resolves an assembly against this specific target - its <c>.deps.json</c> first,
    /// then the NuGet-cache/shared-framework probe - and loads it into this isolated context.
    /// Returns <c>null</c> when neither can locate it, which lets the runtime fall back to the
    /// default context.</summary>
    private Assembly? ResolveFromTarget(AssemblyName assemblyName)
    {
        var assemblyPath = ResolvePath(assemblyName);
        return assemblyPath is not null ? LoadAssemblyFromStream(assemblyPath) : null;
    }

    private Version? ResolveTargetVersion(AssemblyName assemblyName)
    {
        if (ResolvePath(assemblyName) is not { } assemblyPath)
        {
            return null;
        }

        try
        {
            return AssemblyName.GetAssemblyName(assemblyPath).Version;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return null;
        }
    }

    private string? ResolvePath(AssemblyName assemblyName)
    {
        var path = _resolver.ResolveAssemblyToPath(assemblyName) ?? _probe.ResolveAssembly(assemblyName);
        if (path is not null)
        {
            return path;
        }

        foreach (var (resolver, probe) in _additionalResolvers)
        {
            path = resolver.ResolveAssemblyToPath(assemblyName) ?? probe.ResolveAssembly(assemblyName);
            if (path is not null)
            {
                return path;
            }
        }

        return null;
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var libraryPath = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName)
            ?? _probe.ResolveUnmanagedDll(unmanagedDllName);
        if (libraryPath is null)
        {
            return IntPtr.Zero;
        }

        return LoadUnmanagedDllFromPath(libraryPath);
    }
}
