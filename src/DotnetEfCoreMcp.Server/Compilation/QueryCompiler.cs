using System.Reflection;
using DotnetEfCoreMcp.Server.AssemblyLoading;
using DotnetEfCoreMcp.Server.Connections;
using DotnetEfCoreMcp.Server.Querying;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DotnetEfCoreMcp.Server.Compilation;

public sealed class QueryCompiler(QueryCompilationOptions options)
{
    /// <param name="source">The generated user-query source to compile.</param>
    /// <param name="target">The loaded target assembly the query is compiled against.</param>
    /// <param name="provider">The provider of the connection the query will run against, used to
    /// scope which EF Core provider surfaces enter the compilation's reference set. See
    /// <see cref="ProviderReferenceGroups"/>.</param>
    /// <param name="cancellationToken">Cancels compilation.</param>
    /// <param name="modelFactory">Optionally retrieves model metadata for diagnostic hints.</param>
    internal async Task<CompiledQuery> CompileAsync(
        GeneratedUserQuerySource source,
        LoadedAssemblyHandle target,
        DatabaseProvider? provider,
        CancellationToken cancellationToken,
        Func<Microsoft.EntityFrameworkCore.Metadata.IModel>? modelFactory = null)
    {
        if (options.CompileTimeoutSeconds <= 0)
        {
            throw new InvalidOperationException("Query compilation option CompileTimeoutSeconds must be positive.");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(options.CompileTimeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var linkedCancellationToken = linked.Token;

        try
        {
            return await Task.Run(() => Compile(source, target, provider, linkedCancellationToken, modelFactory), linkedCancellationToken)
                .WaitAsync(linkedCancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
        {
            throw new QueryExecutionException($"Query compilation timed out after {options.CompileTimeoutSeconds}s.", ex);
        }
    }

    private CompiledQuery Compile(
        GeneratedUserQuerySource source,
        LoadedAssemblyHandle target,
        DatabaseProvider? provider,
        CancellationToken cancellationToken,
        Func<Microsoft.EntityFrameworkCore.Metadata.IModel>? modelFactory)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var syntaxTree = CSharpSyntaxTree.ParseText(source.Source, CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest));
        var compilation = CSharpCompilation.Create(
            $"DotnetEfCoreMcp.UserQuery.{Guid.NewGuid():N}",
            [syntaxTree],
            GetReferences(target, provider),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release,
                allowUnsafe: false, nullableContextOptions: NullableContextOptions.Disable));

        using var pe = new MemoryStream();
        using var pdb = new MemoryStream();
        var emit = compilation.Emit(pe, pdb, cancellationToken: cancellationToken);
        if (!emit.Success)
        {
            // Distinct because Roslyn reports a diagnostic per occurrence, and one underlying
            // problem can occur at many: a reference-level binding failure is emitted once per
            // reference that transitively reaches the offending assembly, which concatenated into a
            // multi-kilobyte single-line error repeating the same sentence ten times (#118).
            var errors = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
            var messages = errors
                .Select(d => FormatDiagnostic(d, source))
                .Distinct(StringComparer.Ordinal)
                .Take(10)
                .ToArray();
            var attribution = errors.Any(IsReferenceSetDiagnostic) ? " " + ReferenceSetFailureMarker : string.Empty;
            var hasUnknownRoot = errors.Any(d => d.Id == "CS0103"
                && d.Location.IsInSource
                && d.Location.GetLineSpan().StartLinePosition.Line >= source.QueryHeaderLineCount
                && syntaxTree.GetRoot(cancellationToken).FindNode(d.Location.SourceSpan) is IdentifierNameSyntax identifier
                && identifier.Parent is MemberAccessExpressionSyntax member
                && member.Expression == identifier
                && !identifier.Ancestors().OfType<AnonymousFunctionExpressionSyntax>().Any());
            var dbSets = hasUnknownRoot && source.DbSetPropertyNames.Count > 0
                ? $" Available DbSet properties: {string.Join(", ", source.DbSetPropertyNames.Select(name => $"`{name}`"))}."
                : string.Empty;
            var memberHints = GetEntityMemberHints(errors, compilation, syntaxTree, source, modelFactory, cancellationToken);
            var entityRootHints = GetEntityTypeRootHints(errors, compilation, syntaxTree, source, cancellationToken);
            throw new QueryExecutionException($"The C# query could not be compiled: {string.Join(" ", messages)}{attribution}{dbSets}{memberHints}{entityRootHints}");
        }

        EnsureNoSandboxedNamespaceUsage(compilation, syntaxTree, source);

        return new CompiledQuery(pe.ToArray(), pdb.ToArray());
    }

    /// <summary>Names the DbSet property when the query starts from an entity type name (<c>Order</c>)
    /// instead of its DbSet (<c>Orders</c>); Roslyn then reports a misleading CS0411 on the first LINQ
    /// operator rather than anything about the root (#197).</summary>
    private static string GetEntityTypeRootHints(Diagnostic[] errors, CSharpCompilation compilation, SyntaxTree tree,
        GeneratedUserQuerySource source, CancellationToken cancellationToken)
    {
        if (source.DbSetPropertyNames.Count == 0) return string.Empty;

        try
        {
            var root = tree.GetRoot(cancellationToken);
            var lines = tree.GetText(cancellationToken).Lines;
            if (source.QueryHeaderLineCount >= lines.Count) return string.Empty;
            var queryStart = lines[source.QueryHeaderLineCount].Start;
            var semanticModel = compilation.GetSemanticModel(tree);
            var queryErrorSpans = errors
                .Where(d => d.Location.IsInSource && d.Location.GetLineSpan().StartLinePosition.Line >= source.QueryHeaderLineCount)
                .Select(d => d.Location.SourceSpan)
                .ToArray();
            var hints = new List<string>();
            foreach (var identifier in root.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (identifier.SpanStart < queryStart
                    || identifier.Parent is not MemberAccessExpressionSyntax member
                    || member.Expression != identifier
                    || identifier.Ancestors().OfType<AnonymousFunctionExpressionSyntax>().Any()
                    || semanticModel.GetSymbolInfo(identifier, cancellationToken).Symbol is not INamedTypeSymbol type)
                    continue;

                var chain = member.AncestorsAndSelf()
                    .TakeWhile(n => n is MemberAccessExpressionSyntax or InvocationExpressionSyntax)
                    .Last();
                if (!queryErrorSpans.Any(span => chain.Span.IntersectsWith(span))) continue;

                var matches = source.DbSetPropertyNames
                    .Where(name => semanticModel.LookupSymbols(queryStart, name: name)
                        .Select(GetMemberType)
                        .OfType<INamedTypeSymbol>()
                        .Any(t => t.TypeArguments.Length == 1 && SymbolEqualityComparer.Default.Equals(t.TypeArguments[0], type)))
                    .ToArray();
                if (matches.Length == 0) continue;

                var properties = string.Join(" or ", matches.Select(name => $"`{name}`"));
                hints.Add($" `{type.Name}` is the entity type, not a query root. Use the DbSet property {properties} (or `Set<{type.Name}>()`).");
            }
            return string.Concat(hints.Distinct(StringComparer.Ordinal));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return string.Empty;
        }
    }

    private static ITypeSymbol? GetMemberType(ISymbol symbol) => symbol switch
    {
        IPropertySymbol property => property.Type,
        ILocalSymbol local => local.Type,
        _ => null,
    };

    private static string GetEntityMemberHints(Diagnostic[] errors, CSharpCompilation compilation, SyntaxTree tree,
        GeneratedUserQuerySource source, Func<Microsoft.EntityFrameworkCore.Metadata.IModel>? modelFactory, CancellationToken cancellationToken)
    {
        if (modelFactory is null || !errors.Any(d => d.Id == "CS1061")) return string.Empty;

        try
        {
            var semanticModel = compilation.GetSemanticModel(tree);
            var root = tree.GetRoot(cancellationToken);
            var model = modelFactory();
            var hints = new List<string>();
            foreach (var error in errors.Where(d => d.Id == "CS1061" && d.Location.IsInSource
                && d.Location.GetLineSpan().StartLinePosition.Line >= source.QueryHeaderLineCount))
            {
                var node = root.FindNode(error.Location.SourceSpan);
                var member = node.AncestorsAndSelf().OfType<MemberAccessExpressionSyntax>().FirstOrDefault();
                if (member is null) continue;
                var type = semanticModel.GetTypeInfo(member.Expression, cancellationToken).Type as INamedTypeSymbol;
                if (type is null) continue;
                var entities = model.GetEntityTypes().Where(e => MatchesType(e.ClrType, type)).ToArray();
                if (entities.Length != 1) continue;
                var entity = entities[0];
                var names = entity.GetProperties().Select(p => p.Name)
                    .Concat(entity.GetNavigations().Select(n => n.Name))
                    .Concat(entity.GetSkipNavigations().Select(n => n.Name))
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
                hints.Add($" '{type.Name}' has no property '{member.Name.Identifier.ValueText}'. Available: {string.Join(", ", names)} (see get_entity_schema).");
            }
            return string.Concat(hints.Distinct(StringComparer.Ordinal));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return string.Empty;
        }
    }

    private static bool MatchesType(Type runtimeType, ITypeSymbol symbol)
    {
        if (runtimeType.IsArray)
            return symbol is IArrayTypeSymbol array && runtimeType.GetArrayRank() == array.Rank
                && MatchesType(runtimeType.GetElementType()!, array.ElementType);
        if (symbol is not INamedTypeSymbol named) return false;
        var definition = runtimeType.IsGenericType ? runtimeType.GetGenericTypeDefinition() : runtimeType;
        var metadataName = definition.FullName;
        var symbolDefinition = named.OriginalDefinition;
        var parts = new Stack<string>();
        for (var current = symbolDefinition; current is not null; current = current.ContainingType)
            parts.Push(current.MetadataName);
        var symbolName = string.Join("+", parts);
        if (!symbolDefinition.ContainingNamespace.IsGlobalNamespace)
            symbolName = symbolDefinition.ContainingNamespace.ToDisplayString() + "." + symbolName;
        if (!string.Equals(metadataName, symbolName, StringComparison.Ordinal)) return false;
        var runtimeArguments = runtimeType.GetGenericArguments();
        var symbolArguments = new List<ITypeSymbol>();
        var containingTypes = new Stack<INamedTypeSymbol>();
        for (var current = named; current is not null; current = current.ContainingType)
            containingTypes.Push(current);
        foreach (var current in containingTypes) symbolArguments.AddRange(current.TypeArguments);
        return runtimeArguments.Length == symbolArguments.Count
            && runtimeArguments.Zip(symbolArguments, MatchesType).All(match => match);
    }

    /// <summary>Appended to a compile error caused by the server's own reference set rather than by
    /// the query text, so the tool layer can swap the "fix your query" guidance for one naming the
    /// real culprit. The misdirection is the expensive part of
    /// <see href="https://github.com/sommmen/dotnet-efcore-mcp/issues/122">#122</see>: a valid
    /// SQL Server query was rewritten into an unrecognizable shape chasing an error about a
    /// PostgreSQL type.</summary>
    internal const string ReferenceSetFailureMarker =
        "This is a reference set problem inside the MCP server, not an error in the query text.";

    /// <summary>Roslyn error codes raised when the <em>compilation's reference set</em> cannot
    /// satisfy a binding, independent of what the query says: CS0012 (type defined in an
    /// unreferenced assembly), CS1705/CS1703/CS1704 (version and duplicate-reference conflicts),
    /// and CS8090 (an error in a referenced assembly itself).</summary>
    private static readonly string[] ReferenceSetDiagnosticIds =
        ["CS0012", "CS1703", "CS1704", "CS1705", "CS8090"];

    internal static bool IsReferenceSetDiagnosticId(string id) =>
        ReferenceSetDiagnosticIds.Contains(id, StringComparer.Ordinal);

    private static bool IsReferenceSetDiagnostic(Diagnostic diagnostic) => IsReferenceSetDiagnosticId(diagnostic.Id);

    /// <summary>Namespace prefixes that a user-authored query may never reference, even though the
    /// types are physically defined inside an always-required core assembly (see
    /// <c>BuiltInReferenceAssemblyNames</c>) and therefore cannot be kept out of the compilation by
    /// omitting an assembly reference. This is a semantic, symbol-level check: it walks every
    /// identifier resolved within the user-authored region of the generated source (i.e. excluding
    /// the compiler-generated wrapper scaffolding, tracked by
    /// <see cref="GeneratedUserQuerySource.QueryHeaderLineCount"/>) and rejects any symbol whose
    /// containing namespace starts with one of these prefixes. See
    /// <c>docs/development/roslyn-user-query.md</c> "Safety model".</summary>
    private static readonly string[] DisallowedNamespacePrefixes =
    [
        "System.IO",
        "System.Net",
        "System.Diagnostics",
        "System.Reflection.Emit",
        "System.Runtime.Loader",
        "System.Runtime.InteropServices",
        // System.Threading is allowed for async plumbing (Task, CancellationToken) but not for
        // direct thread/synchronization-primitive control; see AllowedSystemThreadingNamespaces.
        "System.Threading",
    ];

    /// <summary>Sub-namespaces of <c>System.Threading</c> that remain reachable from user-authored
    /// query code despite the broader <c>System.Threading</c> entry in
    /// <see cref="DisallowedNamespacePrefixes"/>, because the generated wrapper's own
    /// <c>SaveChangesAsync</c> overrides (and idiomatic LINQ-adjacent code) rely on them.</summary>
    private static readonly string[] AllowedSystemThreadingNamespaces =
    [
        "System.Threading.Tasks",
    ];

    private static void EnsureNoSandboxedNamespaceUsage(
        CSharpCompilation compilation,
        SyntaxTree syntaxTree,
        GeneratedUserQuerySource source)
    {
        var semanticModel = compilation.GetSemanticModel(syntaxTree);
        var root = syntaxTree.GetRoot();

        foreach (var name in root.DescendantNodes().OfType<SimpleNameSyntax>())
        {
            var line = name.GetLocation().GetLineSpan().StartLinePosition.Line;
            if (line < source.QueryHeaderLineCount)
            {
                // Compiler-generated wrapper scaffolding, not user-authored query text.
                continue;
            }

            var symbolInfo = semanticModel.GetSymbolInfo(name);
            foreach (var symbol in EnumerateCandidates(symbolInfo))
            {
                if (IsDisallowedNamespaceSymbol(symbol))
                {
                    var displayName = symbol.ToDisplayString();
                    throw new QueryExecutionException(
                        $"The C# query could not be compiled: it references '{displayName}', which is not permitted inside a query.");
                }
            }
        }
    }

    private static IEnumerable<ISymbol> EnumerateCandidates(SymbolInfo symbolInfo)
    {
        if (symbolInfo.Symbol is not null)
        {
            yield return symbolInfo.Symbol;
        }

        foreach (var candidate in symbolInfo.CandidateSymbols)
        {
            yield return candidate;
        }
    }

    private static bool IsDisallowedNamespaceSymbol(ISymbol symbol)
    {
        var containingNamespace = symbol.ContainingNamespace;
        if (containingNamespace is null || containingNamespace.IsGlobalNamespace)
        {
            return false;
        }

        var namespaceName = containingNamespace.ToDisplayString();
        foreach (var allowed in AllowedSystemThreadingNamespaces)
        {
            if (IsNamespaceOrDescendant(namespaceName, allowed))
            {
                return false;
            }
        }

        foreach (var disallowed in DisallowedNamespacePrefixes)
        {
            if (IsNamespaceOrDescendant(namespaceName, disallowed))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsNamespaceOrDescendant(string namespaceName, string prefix) =>
        namespaceName.Equals(prefix, StringComparison.Ordinal) ||
        namespaceName.StartsWith(prefix + ".", StringComparison.Ordinal);

    /// <summary>The only shared-framework assemblies compiled queries may reference. This is
    /// deliberately a small allowlist rather than every assembly in TRUSTED_PLATFORM_ASSEMBLIES: it
    /// gives a query author enough of the BCL to write ordinary LINQ/EF Core code, while omitting
    /// APIs that would let a query escape the intended read/write-a-database sandbox, notably
    /// file/network I/O (<c>System.IO*</c>, <c>System.Net*</c>), process control
    /// (<c>System.Diagnostics.Process</c>), dynamic code generation/loading
    /// (<c>System.Reflection.Emit*</c>, <c>System.Runtime.Loader</c>), and most of
    /// <c>System.Threading</c>. Omission is enforced entirely by absence from the compiler's
    /// reference list: an identifier that resolves to a type in one of those assemblies simply
    /// fails to bind, producing an ordinary (sanitized) compile diagnostic rather than a runtime
    /// exception. See <c>docs/development/roslyn-user-query.md</c> "Safety model".</summary>
    private static readonly string[] BuiltInReferenceAssemblyNames =
    [
        "System.Private.CoreLib",
        "System.Runtime",
        "System.Linq",
        "System.Linq.Queryable",
        "System.Linq.Expressions",
        "System.Collections",
        "System.ObjectModel",
        // Required because EF Core's DbSet<T> implements System.ComponentModel.IListSource;
        // the compiler must bind that interface to resolve the target DbContext's base class,
        // even though user query code never references it directly.
        "System.ComponentModel.TypeConverter",
    ];

    private IEnumerable<MetadataReference> GetReferences(LoadedAssemblyHandle target, DatabaseProvider? provider)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var trustedPlatformAssemblies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            trustedPlatformAssemblies[Path.GetFileNameWithoutExtension(path)] = path;
        }

        foreach (var name in BuiltInReferenceAssemblyNames)
        {
            if (trustedPlatformAssemblies.TryGetValue(name, out var path))
            {
                paths.Add(path);
            }
        }

        paths.Add(target.AssemblyPath);
        foreach (var path in target.LoadedAssemblyPaths) paths.Add(path);
        AddAssemblyPath(typeof(QueryExecutionException).Assembly, paths);

        foreach (var path in ResolveSharedAssemblyReferencePaths(target, provider)) paths.Add(path);

        foreach (var name in options.AdditionalReferenceAssemblyNames)
        {
            var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a =>
                string.Equals(a.GetName().Name, name, StringComparison.OrdinalIgnoreCase));
            if (assembly is null || string.IsNullOrWhiteSpace(assembly.Location))
                throw new InvalidOperationException($"Configured query reference '{name}' is not loaded from a file.");
            paths.Add(assembly.Location);
        }

        // Applied to every candidate path, not just the ones ResolveSharedAssemblyReferencePaths
        // itself resolved: target.LoadedAssemblyPaths can contain a provider assembly the default
        // context could not supply, and AdditionalReferenceAssemblyNames can name one explicitly,
        // either of which would otherwise re-admit a single provider-specific shared assembly past
        // the all-or-nothing grouping (#122).
        var scope = ProviderReferenceGroups.Resolve(provider, target.ReferencesAssembly);
        paths.RemoveWhere(path => scope.Excluded.Contains(Path.GetFileNameWithoutExtension(path) ?? string.Empty));

        var namesInIncludedGroups = paths
            .Select(path => Path.GetFileNameWithoutExtension(path) ?? string.Empty)
            .Where(scope.Included.Contains);
        foreach (var name in ProviderReferenceGroups.UnsatisfiedGroupNames(scope.Included, namesInIncludedGroups))
        {
            paths.RemoveWhere(path => string.Equals(Path.GetFileNameWithoutExtension(path), name, StringComparison.OrdinalIgnoreCase));
        }

        return paths.Where(File.Exists).Select(path => MetadataReference.CreateFromFile(path));
    }

    /// <summary>Test seam exposing the simple names of the assemblies a compilation would
    /// reference, so the all-or-nothing provider grouping can be asserted directly instead of only
    /// through whichever diagnostic a half-referenced surface happens to produce.</summary>
    internal IReadOnlySet<string> GetReferenceAssemblyNamesForTesting(LoadedAssemblyHandle target, DatabaseProvider? provider) =>
        GetReferences(target, provider)
            .OfType<PortableExecutableReference>()
            .Select(reference => Path.GetFileNameWithoutExtension(reference.FilePath ?? string.Empty))
            .Where(name => !string.IsNullOrEmpty(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Chooses one <c>MetadataReference</c> path per
    /// <see cref="SharedFrameworkAssemblyNames"/> entry the compilation can reach, preferring
    /// whichever available copy carries the HIGHEST assembly version.
    ///
    /// <para>These names have to be referenced explicitly because
    /// <c>LoadedAssemblyHandle.LoadedAssemblyPaths</c> deliberately excludes them - they are
    /// satisfied at runtime by the default context's single copy (see
    /// <c>TargetAssemblyLoadContext.LoadedAssemblyPaths</c>). Yet a target DbContext's own base
    /// class or public surface reaches them regardless (e.g. <c>IdentityDbContext&lt;...&gt;</c>
    /// pulls in Microsoft.AspNetCore.Identity.EntityFrameworkCore), so omitting them fails every
    /// query against such a context with "is defined in an assembly that is not referenced", not
    /// just the ones naming a shared type directly.</para>
    ///
    /// <para>Taking the server's own copy unconditionally - which is what this did before #118 -
    /// breaks as soon as the two sides disagree on version. Roslyn applies the CLR binder's
    /// exact-or-higher rule to every reference, so compiling the target against a LOWER-versioned
    /// copy of something it was built on is rejected outright (CS1705 "uses ... which has a higher
    /// version than referenced assembly"), repeated once per reference that transitively reaches
    /// it. A target one EF Core patch ahead of the server is the ordinary state of affairs for any
    /// project whose dependency updates land before the server's pin moves, so every query against
    /// it failed to compile even though #116 had already made discovery work. Picking the highest
    /// version satisfies that rule in both directions: against a newer target it is the target's
    /// copy, and against an older one it stays the server's (whose own assemblies are themselves
    /// references here and were built against it).</para>
    ///
    /// <para>Compiling against a different copy than the one loaded at runtime is safe for the same
    /// reason sharing is: <c>CompiledQueryLoadContext</c> resolves these names by simple name via
    /// <see cref="SharedAssemblyResolver"/>, so the emitted code binds to the single shared
    /// instance whatever version it was compiled against, and the resolver already surfaces the gap
    /// as a load warning (and refuses a major-version gap outright).</para>
    ///
    /// <para>Provider-specific names are handled per <em>group</em> rather than per assembly (see
    /// <see cref="ProviderReferenceGroups"/>): a group is referenced whole or not at all, and only
    /// when the query's own provider or the target's closure calls for it. "Only names the server
    /// has already loaded", which is what this did before #122, half-references whichever provider
    /// the server happened to touch - and a half-referenced provider surface is worse than an
    /// absent one, because its extension methods enter overload resolution with parameter types
    /// the compiler cannot bind.</para></summary>
    private static IEnumerable<string> ResolveSharedAssemblyReferencePaths(LoadedAssemblyHandle target, DatabaseProvider? provider)
    {
        var serverCopies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Touched explicitly rather than relying on GetAssemblies(), so EF Core is a reference even
        // on the (unlikely) path where nothing has forced the server's own copy to load yet.
        AddServerCopy(typeof(Microsoft.EntityFrameworkCore.DbContext).Assembly);
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            AddServerCopy(assembly);
        }

        var scope = ProviderReferenceGroups.Resolve(provider, target.ReferencesAssembly);

        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var simpleName in SharedFrameworkAssemblyNames.Value)
        {
            if (scope.Excluded.Contains(simpleName)) continue;

            // Non-provider names stay restricted to copies the server itself has: unlike a
            // provider surface they have no all-or-nothing group to complete, so resolving one
            // purely from the target's closure would widen the reference set for no benefit.
            var serverPath = ServerCopyPath(simpleName);
            if (serverPath is null && !scope.Included.Contains(simpleName)) continue;

            var path = HigherVersionedPath(serverPath, target.TryResolveReferencePath(simpleName));
            if (path is not null) resolved[simpleName] = path;
        }

        // An included group that could not be resolved in full is dropped entirely rather than
        // referenced in part - the exact half-referenced state #122 is about.
        foreach (var name in ProviderReferenceGroups.UnsatisfiedGroupNames(scope.Included, resolved.Keys))
        {
            resolved.Remove(name);
        }

        return resolved.Values;

        string? ServerCopyPath(string name) =>
            serverCopies.TryGetValue(name, out var loaded) ? loaded : ServerDirectoryPath(name);

        void AddServerCopy(Assembly assembly)
        {
            if (assembly.GetName().Name is { } name
                && SharedFrameworkAssemblyNames.Value.Contains(name)
                && !string.IsNullOrWhiteSpace(assembly.Location))
            {
                serverCopies[name] = assembly.Location;
            }
        }
    }

    /// <summary>Locates a shared assembly that ships alongside the server but which nothing has
    /// forced the runtime to load yet. Whether a provider assembly is loaded at a given moment
    /// depends on which connections have been used so far, so resolving one purely from
    /// <c>AppDomain.CurrentDomain.GetAssemblies()</c> made the reference set depend on server
    /// state - the reason one query text could succeed and then fail in the same session
    /// (#122).</summary>
    private static string? ServerDirectoryPath(string simpleName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, simpleName + ".dll");
        return File.Exists(path) ? path : null;
    }

    private static string? HigherVersionedPath(string? left, string? right)
    {
        if (left is null || !File.Exists(left)) return right is not null && File.Exists(right) ? right : null;
        if (right is null || !File.Exists(right)) return left;
        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase)) return left;

        return ReadVersion(right) > ReadVersion(left) ? right : left;
    }

    private static Version ReadVersion(string assemblyPath)
    {
        try
        {
            return AssemblyName.GetAssemblyName(assemblyPath).Version ?? new Version(0, 0);
        }
        catch (Exception ex) when (ex is BadImageFormatException or FileLoadException or IOException or UnauthorizedAccessException)
        {
            return new Version(0, 0);
        }
    }

    private static void AddAssemblyPath(Assembly assembly, ISet<string> paths)
    {
        if (!string.IsNullOrWhiteSpace(assembly.Location)) paths.Add(assembly.Location);
    }

    private static string FormatDiagnostic(Diagnostic diagnostic, GeneratedUserQuerySource source)
    {
        var line = diagnostic.Location.GetLineSpan().StartLinePosition.Line + 1 - source.QueryHeaderLineCount;
        return line > 0 ? $"Line {line}: {diagnostic.GetMessage()}" : diagnostic.GetMessage();
    }
}

internal sealed record CompiledQuery(byte[] Pe, byte[] Pdb);
