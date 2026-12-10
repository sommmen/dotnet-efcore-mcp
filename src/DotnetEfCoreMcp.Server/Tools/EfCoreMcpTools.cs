using System.ComponentModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotNetAgentSurface.Core;
using DotnetEfCoreMcp.Server.AssemblyLoading;
using DotnetEfCoreMcp.Server.Compilation;
using DotnetEfCoreMcp.Server.Connections;
using DotnetEfCoreMcp.Server.DbContextDiscovery;
using DotnetEfCoreMcp.Server.Hooks;
using DotnetEfCoreMcp.Server.Migrations;
using DotnetEfCoreMcp.Server.Mutations;
using DotnetEfCoreMcp.Server.Onboarding;
using DotnetEfCoreMcp.Server.Querying;
using DotnetEfCoreMcp.Server.Schema;
using DotnetEfCoreMcp.Server.Telemetry;
using DotnetEfCoreMcp.Server.Updates;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace DotnetEfCoreMcp.Server.Tools;

/// <summary>The MCP tool surface for this server. Tools operate against one or more loaded target
/// assemblies (see <see cref="LoadAssembly"/>), selected by an optional <c>targetName</c> parameter;
/// omitting the name resolves to the current default target for backward compatibility with single-target
/// callers. All tools resolve connection strings from the server-side <see cref="ConnectionRegistry"/>
/// by logical name - an MCP client can never supply a raw connection string.</summary>
[McpServerToolType]
public sealed class EfCoreMcpTools(
    AssemblyLoaderService assemblyLoader,
    AssemblyDiscoveryService assemblyDiscovery,
    ConnectionRegistry connectionRegistry,
    SchemaCache schemaCache,
    RoslynQueryExecutor roslynQueryExecutor,
    OutOfProcessRoslynQueryExecutor outOfProcessRoslynQueryExecutor,
    PooledOutOfProcessRoslynQueryExecutor pooledOutOfProcessRoslynQueryExecutor,
    QueryExecutionOptions queryExecutionOptions,
    RawSqlExecutionOptions rawSqlExecutionOptions,
    SqlQueryExecutor sqlQueryExecutor,
    MigrationsOptions migrationsOptions,
    MigrationInspector migrationInspector,
    IToolResultFormatter resultFormatter,
    ToolDiagnosticsOptions toolDiagnosticsOptions,
    ILogger<EfCoreMcpTools> logger,
    EntityMutationsOptions entityMutationsOptions,
    EntityMutationExecutor entityMutationExecutor,
    IMcpMetrics metrics,
    OnboardingOptions? onboardingOptions = null,
    UpdateNotificationService? updateNotifications = null,
    SchemaComparer? schemaComparer = null,
    IToolSurfaceHints? surfaceHints = null,
    IAgentSession? agentSession = null,
    WorkspaceRoots? workspaceRoots = null)
{
    private readonly WorkspaceRoots _workspaceRoots = workspaceRoots ?? new WorkspaceRoots();
    private readonly OnboardingOptions onboardingOptions = onboardingOptions ?? new OnboardingOptions();
    private readonly IToolSurfaceHints _surfaceHints = surfaceHints ?? ToolSurfaceHints.Mcp;
    private readonly SchemaComparer _schemaComparer = schemaComparer ?? new SchemaComparer(migrationsOptions, NullLogger<SchemaComparer>.Instance);

    /// <summary>The server's working directory, searched for a recommended candidate when a tool needs a target
    /// and none is loaded. A seam for tests, which cannot safely change the process-wide current directory.</summary>
    internal Func<string> WorkingDirectory { get; init; } = Directory.GetCurrentDirectory;

    internal EfCoreMcpTools(
        AssemblyLoaderService assemblyLoader,
        AssemblyDiscoveryService assemblyDiscovery,
        ConnectionRegistry connectionRegistry,
        SchemaCache schemaCache,
        RoslynQueryExecutor roslynQueryExecutor,
        OutOfProcessRoslynQueryExecutor outOfProcessRoslynQueryExecutor,
        QueryExecutionOptions queryExecutionOptions,
        RawSqlExecutionOptions rawSqlExecutionOptions,
        SqlQueryExecutor sqlQueryExecutor,
        MigrationsOptions migrationsOptions,
        MigrationInspector migrationInspector,
        IToolResultFormatter resultFormatter,
        ToolDiagnosticsOptions toolDiagnosticsOptions,
        ILogger<EfCoreMcpTools> logger,
        EntityMutationsOptions entityMutationsOptions,
        EntityMutationExecutor entityMutationExecutor,
        OnboardingOptions? onboardingOptions = null)
        : this(
            assemblyLoader,
            assemblyDiscovery,
            connectionRegistry,
            schemaCache,
            roslynQueryExecutor,
            outOfProcessRoslynQueryExecutor,
            new PooledOutOfProcessRoslynQueryExecutor(
                new QueryHostPool(queryExecutionOptions, outOfProcessRoslynQueryExecutor, NullLogger<QueryHostPool>.Instance)),
            queryExecutionOptions,
            rawSqlExecutionOptions,
            sqlQueryExecutor,
            migrationsOptions,
            migrationInspector,
            resultFormatter,
            toolDiagnosticsOptions,
            logger,
            entityMutationsOptions,
            entityMutationExecutor,
            // No IMcpMetrics is supplied by this test-only constructor overload, so telemetry is a
            // no-op here (mirrors production behavior when telemetry is disabled).
            NullMcpMetrics.Instance,
            onboardingOptions)
    {
    }


    [McpServerTool(Name = "list_assembly_candidates", ReadOnly = true, Destructive = false, Idempotent = true), Description(
        "Discovers compiled project assemblies under a workspace, ordered by the recommended selection: " +
        "assemblies whose metadata suggests they contain a DbContext-derived type are ranked first, then " +
        "Debug outputs are preferred over other configurations and Release, then newest/highest-TFM as " +
        "tie-breakers. Pass any returned assemblyPath to load_assembly to switch targets. In monorepos with " +
        "many projects/build configurations, results are grouped per project by default (one representative " +
        "candidate per project, with an otherBuildsOfThisProject count) - set includeAllBuilds to true to see " +
        "every Configuration/TFM combination individually. Use pathFilter (a case-insensitive substring match " +
        "against each candidate's projectPath) to narrow results to a specific area of the workspace, e.g. " +
        "pathFilter: \"MyApp.Data\" instead of grepping the full output.")]
    public string ListAssemblyCandidates(
        [Description("Absolute path to the workspace or repository to inspect. Omit to use the server's working directory (the CLI's --workspace, or the current directory).")] string? workspacePath = null,
        [Description("Optional case-insensitive substring to filter candidates by their projectPath (e.g. a project or folder name). Omit to return all projects.")] string? pathFilter = null,
        [Description("When false (default), only one representative candidate per project is returned (the preferred build, or the best match if pathFilter narrows to that project), with otherBuildsOfThisProject noting how many other Configuration/TFM builds exist. Set to true to list every build of every project individually.")] bool includeAllBuilds = false)
        => Execute("list_assembly_candidates", () => ListAssemblyCandidatesCore(workspacePath, pathFilter, includeAllBuilds));

    private string ListAssemblyCandidatesCore(string? workspacePath, string? pathFilter, bool includeAllBuilds)
    {
        if (string.IsNullOrWhiteSpace(workspacePath) && ReferenceEquals(_surfaceHints, ToolSurfaceHints.Cli))
            workspacePath = Directory.GetCurrentDirectory();
        RequireArgument(workspacePath, "workspacePath");
        try
        {
            var candidates = assemblyDiscovery.Discover(workspacePath, pathFilter);


            var totalCandidateCount = candidates.Count;

            if (!includeAllBuilds)
            {
                // Collapse to one representative per project (the discovery service already
                // orders candidates with the most useful build of each project first), so a
                // monorepo with hundreds of Configuration/TFM combinations doesn't force the
                // caller to scroll past dozens of near-duplicate entries for the same project to
                // find the ones that matter.
                var otherBuildCounts = candidates
                    .GroupBy(candidate => candidate.ProjectPath, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.Count() - 1, StringComparer.OrdinalIgnoreCase);

                candidates = candidates
                    .GroupBy(candidate => candidate.ProjectPath, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First())
                    .ToArray();

                return resultFormatter.Format(new
                {
                    workspacePath = Path.GetFullPath(workspacePath),
                    pathFilter,
                    totalCandidateCount,
                    candidates = candidates.Select(candidate => new
                    {
                        assemblyPath = candidate.AssemblyPath,
                        projectPath = candidate.ProjectPath,
                        configuration = candidate.Configuration,
                        targetFramework = candidate.TargetFramework,
                        lastWriteTimeUtc = candidate.LastWriteTimeUtc,
                        isPreferred = candidate.IsPreferred,
                        likelyContainsDbContext = candidate.LikelyContainsDbContext,
                        otherBuildsOfThisProject = otherBuildCounts[candidate.ProjectPath],
                    }),
                    hint = "Each project is represented by a single recommended build. Set includeAllBuilds to true to list every Configuration/TFM combination.",
                });
            }

            return resultFormatter.Format(new
            {
                workspacePath = Path.GetFullPath(workspacePath),
                pathFilter,
                totalCandidateCount,
                candidates = candidates.Select(candidate => new
                {
                    assemblyPath = candidate.AssemblyPath,
                    projectPath = candidate.ProjectPath,
                    configuration = candidate.Configuration,
                    targetFramework = candidate.TargetFramework,
                    lastWriteTimeUtc = candidate.LastWriteTimeUtc,
                    isPreferred = candidate.IsPreferred,
                    likelyContainsDbContext = candidate.LikelyContainsDbContext,
                }),
            });
        }
        catch (AssemblyDiscoveryException ex)
        {
            logger.LogWarning("Failed to discover target assemblies. WorkspacePath={WorkspacePath} Reason={Reason}", workspacePath, ex.Message);
            throw new McpException(FormatSubsystemError(ex));
        }
    }

    [McpServerTool(Name = "load_assembly", ReadOnly = false, Destructive = false), Description(
        "Loads (or reloads) a compiled target .NET project's assembly (its bin/<Configuration>/<TFM>/*.dll output) " +
        "into an isolated, collectible AssemblyLoadContext, replacing any previously loaded assembly under the same " +
        "target. Returns warnings when no DbContexts are found or when assembly types could not load. " +
        "Call this before list_contexts/get_schema/run_query when they report that no target assembly is loaded (take the path from list_assembly_candidates), or again after rebuilding the target project. " +
        "Pass targetName to register/replace an additional named target instead of the default one, so multiple " +
        "compiled assemblies can be loaded and addressed simultaneously; omit it to preserve today's single-target " +
        "behavior.")]
    public string LoadAssembly(
        [Description("Absolute or relative path to the target project's compiled assembly DLL.")] string assemblyPath,
        [Description("Optional logical name to register this assembly under, so it can be addressed later via targetName without disturbing other loaded targets. Omit to load/replace the default target (today's behavior).")] string? targetName = null)
        => Execute("load_assembly", () => LoadAssemblyCore(assemblyPath, targetName));

    private string LoadAssemblyCore(string assemblyPath, string? targetName = null)
    {
        RequireArgument(assemblyPath, "assemblyPath");
        try
        {
            var handle = assemblyLoader.Load(assemblyPath, targetName);
            ToolSessionState.RecordTarget(
                agentSession,
                string.IsNullOrWhiteSpace(targetName) ? assemblyLoader.CurrentDefaultTargetName : targetName,
                handle.AssemblyPath);
            var scan = DbContextScanner.FindDbContextTypes(handle.Assembly);
            var warnings = BuildScanWarnings(scan, handle);
            logger.LogInformation(
                "Loaded target assembly. Path={AssemblyPath} TargetName={TargetName} DbContextCount={DbContextCount}",
                handle.AssemblyPath, targetName, scan.Descriptors.Count);
            if (warnings.Count > 0)
            {
                logger.LogDebug(
                    "Assembly scan produced warnings. Path={AssemblyPath} Warnings={Warnings}",
                    handle.AssemblyPath, string.Join(" | ", warnings));
            }

            return resultFormatter.Format(new
            {
                loadedAssemblyPath = handle.AssemblyPath,
                loadedAtUtc = handle.LoadedAtUtc,
                targetName,
                discoveredDbContexts = scan.Descriptors.Select(c => new { name = c.Name, fullName = c.FullName, constructionKind = c.ConstructionKind.ToString() }),
                defaultContext = scan.Descriptors.Count == 1 ? scan.Descriptors[0].Name : null,
                hint = scan.Descriptors.Count == 1
                    ? $"get_schema may omit contextName; '{scan.Descriptors[0].Name}' will be used by default."
                    : null,
                warnings = warnings.Count > 0 ? warnings : null,
            });
        }
        catch (AssemblyLoadFailedException ex)
        {
            logger.LogWarning("Failed to load target assembly. Path={AssemblyPath} Reason={Reason}", assemblyPath, ex.Message);
            throw new McpException(FormatSubsystemError(ex));
        }
    }

    [McpServerTool(Name = "list_contexts", ReadOnly = true, Destructive = false, Idempotent = true), Description(
        "Lists the Microsoft.EntityFrameworkCore.DbContext-derived types discovered in the currently loaded target assembly, " +
        "including warnings when none are found or when assembly types could not load. Pass targetName to inspect a " +
        "non-default named target loaded via load_assembly; omit it to use the current default target (today's behavior).")]
    public string ListContexts(
        [Description("Optional name of a target registered via load_assembly's targetName parameter. Omit to use the current default target.")] string? targetName = null)
        => Execute("list_contexts", () => ListContextsCore(targetName));

    private string ListContextsCore(string? targetName = null)
    {
        var handle = RequireLoadedAssembly(targetName);
        var scan = DbContextScanner.FindDbContextTypes(handle.Assembly);
        var warnings = BuildScanWarnings(scan);
        if (warnings.Count > 0)
        {
            logger.LogDebug(
                "Assembly scan produced warnings. Path={AssemblyPath} Warnings={Warnings}",
                handle.AssemblyPath, string.Join(" | ", warnings));
        }

        // list_contexts must filter to the active connection's AccessPolicy (P0 #9) when a
        // connection is active, but must not fail (or invoke the throwing ResolveConnection) when
        // none is - e.g. immediately after load_assembly, before any connection has been selected -
        // since discovering available contexts is a prerequisite for picking one.
        var activeConnection = connectionRegistry.ActiveConnection;
        var visibleDescriptors = activeConnection is null
            ? scan.Descriptors
            : scan.Descriptors.Where(c => activeConnection.AccessPolicy.IsContextReachable(c.FullName)).ToArray();

        var hiddenByAccessPolicy = scan.Descriptors.Count - visibleDescriptors.Count;
        if (hiddenByAccessPolicy > 0 && activeConnection is not null)
        {
            warnings.Add(
                $"{hiddenByAccessPolicy} of {scan.Descriptors.Count} discovered context(s) are hidden by the access policy of the active connection '{activeConnection.Name}'. " +
                $"{_surfaceHints.SwitchConnectionHint}");
        }

        return resultFormatter.Format(new
        {
            assemblyPath = handle.AssemblyPath,
            isStale = assemblyLoader.IsTargetStale(targetName),
            contexts = visibleDescriptors.Select(c => new
            {
                name = c.Name,
                fullName = c.FullName,
                constructionKind = c.ConstructionKind.ToString(),
            }),
            hiddenByAccessPolicy,
            warnings = warnings.Count > 0 ? warnings : null,
        });
    }

    [McpServerTool(Name = "get_schema", ReadOnly = true, Destructive = false, Idempotent = true), Description(
        "Returns a bounded, paginated page of the EF Core model (entities, properties, keys, foreign keys, navigations) " +
        "for a DbContext in the currently loaded target assembly. Prefer the returned nextCursor when hasMore is true; it continues safely even if page sizes change.")]
    public string GetSchema(
        [Description("Optional DbContext short name or fully qualified CLR type name. Omit only when the loaded assembly has exactly one DbContext.")] string? contextName = null,
        [Description("Logical connection name from the server's connection registry, used only to construct the context; no query is executed against the database to build the schema. Omit to use the active connection selected by swap_connection.")] string? connectionName = null,
        [Description("One-based entity page number. Defaults to 1.")] int page = 1,
        [Description("Number of entities per page. Defaults to 25 and is capped at 100. Reuse the pageSize returned by the prior response when following nextPage.")] int pageSize = 25,
        [Description("Optional opaque continuation returned as nextCursor. Supply it alone to continue without depending on the caller's page size; it cannot be combined with page/pageSize changes.")] string? cursor = null,
        [Description("Optional name of a target registered via load_assembly's targetName parameter. Omit to use the current default target.")] string? targetName = null)
        => Execute("get_schema", () => GetSchemaCore(contextName, connectionName, page, pageSize, cursor, targetName));

    private string GetSchemaCore(string? contextName, string? connectionName, int page, int pageSize, string? cursor, string? targetName = null)
    {
        if (page < 1)
            throw new McpException("`page` must be at least 1.");
        if (pageSize < 1 || pageSize > 100)
            throw new McpException("`pageSize` must be between 1 and 100.");

        var entry = ResolveConnection(connectionName, targetName);
        var contextType = ResolveContextType(contextName, entry, targetName);
        EnsureContextReachable(contextType, entry);

        logger.LogInformation("get_schema requested. Context={ContextName} Connection={ConnectionName} Page={Page} PageSize={PageSize}", contextType.Name, connectionName, page, pageSize);

        var cachedSchema = GetOrBuildSchema(contextType, entry);
        var policy = new Schema.ConnectionSchemaAccessPolicy(entry.AccessPolicy, contextType.FullName);
        var schema = policy.Apply(cachedSchema);

        var totalEntityCount = schema.Entities.Count;
        if (cursor is not null && (page != 1 || pageSize != 25))
            throw new McpException("`cursor` cannot be combined with page or pageSize. Supply the cursor by itself to continue.");

        var offset = DecodeSchemaCursor(cursor, schema.ContextName, totalEntityCount) ?? (long)(page - 1) * pageSize;
        var entities = offset >= totalEntityCount
            ? []
            : schema.Entities.Skip((int)offset).Take(pageSize).ToArray();
        var hasMore = offset + pageSize < totalEntityCount;
        var nextOffset = offset + entities.Length;
        return resultFormatter.Format(new
        {
            contextName = schema.ContextName,
            totalEntityCount,
            page,
            pageSize,
            entities,
            truncated = hasMore,
            hasMore,
            nextPage = cursor is null && hasMore ? page + 1 : (int?)null,
            nextCursor = hasMore ? EncodeSchemaCursor(schema.ContextName, totalEntityCount, nextOffset) : null,
            hint = hasMore
                ? cursor is null
                    ? $"Call get_schema with cursor='{EncodeSchemaCursor(schema.ContextName, totalEntityCount, nextOffset)}' to continue safely, or reuse pageSize={pageSize} with page={page + 1}."
                    : $"Call get_schema with cursor='{EncodeSchemaCursor(schema.ContextName, totalEntityCount, nextOffset)}' to retrieve the next entity page."
                : null,
        });
    }

    [McpServerTool(Name = "list_entities", ReadOnly = true, Destructive = false, Idempotent = true), Description(
        "Lists the entity CLR names and relational table names available from a DbContext without returning full schema definitions. " +
        "Use get_entity_schema for one entity or get_schema when detailed model metadata is needed.")]
    public string ListEntities(
        [Description("Optional DbContext short name or fully qualified CLR type name. Omit only when the loaded assembly has exactly one DbContext.")] string? contextName = null,
        [Description("Logical connection name from the server's connection registry. Omit to use the active connection selected by swap_connection.")] string? connectionName = null,
        [Description("Optional name of a target registered via load_assembly's targetName parameter. Omit to use the current default target.")] string? targetName = null)
        => Execute("list_entities", () => ListEntitiesCore(contextName, connectionName, targetName));

    private string ListEntitiesCore(string? contextName, string? connectionName, string? targetName)
    {
        var entry = ResolveConnection(connectionName, targetName);
        var contextType = ResolveContextType(contextName, entry, targetName);
        EnsureContextReachable(contextType, entry);
        var schema = new Schema.ConnectionSchemaAccessPolicy(entry.AccessPolicy, contextType.FullName)
            .Apply(GetOrBuildSchema(contextType, entry));

        return resultFormatter.Format(new
        {
            contextName = schema.ContextName,
            totalEntityCount = schema.Entities.Count,
            entities = schema.Entities.Select(entity => new { name = entity.Name, tableName = entity.TableName }),
        });
    }

    [McpServerTool(Name = "get_entity_schema", ReadOnly = true, Destructive = false, Idempotent = true), Description(
        "Returns the complete schema definition (properties, primary keys, foreign keys, navigations, " +
        "ownership, and inheritance metadata) for one exact entity name on a DbContext. Reuses the schema " +
        "already discovered by get_schema for this context if one is cached, otherwise builds and caches it " +
        "on demand - a prior get_schema call is never required.")]
    public string GetEntitySchema(
        [Description("Exact entity name (CLR type name), as returned by get_schema/list_contexts entity names.")] string entityName,
        [Description("Optional DbContext short name or fully qualified CLR type name. Omit only when the loaded assembly has exactly one DbContext.")] string? contextName = null,
        [Description("Logical connection name from the server's connection registry. Omit to use the active connection selected by swap_connection.")] string? connectionName = null,
        [Description("Optional name of a target registered via load_assembly's targetName parameter. Omit to use the current default target.")] string? targetName = null)
        => Execute("get_entity_schema", () => GetEntitySchemaCore(contextName, entityName, connectionName, targetName));

    private string GetEntitySchemaCore(string? contextName, string entityName, string? connectionName, string? targetName)
    {
        if (string.IsNullOrWhiteSpace(entityName))
            throw new McpException("`entityName` must not be empty.");

        var entry = ResolveConnection(connectionName, targetName);
        var contextType = ResolveContextType(contextName, entry, targetName);
        EnsureContextReachable(contextType, entry);
        var schema = GetOrBuildSchema(contextType, entry);
        var policy = new Schema.ConnectionSchemaAccessPolicy(entry.AccessPolicy, contextType.FullName);

        logger.LogInformation("get_entity_schema requested. Context={ContextName} Entity={EntityName}", contextType.Name, entityName);

        var entity = Schema.SchemaSlicer.FindEntity(schema, entityName, policy);
        if (entity is null)
        {
            // The known-entities list below is drawn from the policy-filtered view only, so a
            // denied/unknown entityName can never be distinguished from one that genuinely does not
            // exist in the model (P0 #9 non-disclosure requirement).
            var known = policy.Apply(schema).Entities.Select(e => e.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            var choices = known.Length == 0 ? "(none)" : string.Join(", ", known);
            throw new McpException(
                $"No entity named '{entityName}' was found in the cached schema for '{schema.ContextName}'. " +
                $"Known entities: {choices}. Next step: call get_schema to list all entities, then pass an exact entityName.");
        }

        return resultFormatter.Format(new
        {
            contextName = schema.ContextName,
            entity,
        });
    }

    [McpServerTool(Name = "search_schema", ReadOnly = true, Destructive = false, Idempotent = true), Description(
        "Searches the schema for a DbContext, matching entity names, property names, and relationship " +
        "(navigation) names against a case-insensitive substring query. Reuses the schema already discovered by " +
        "get_schema for this context if one is cached, otherwise builds and caches it on demand - a prior " +
        "get_schema call is never required. Returns compact matches only (not full entity definitions); use " +
        "get_entity_schema for a complete slice.")]
    public string SearchSchema(
        [Description("Optional DbContext short name or fully qualified CLR type name. Omit only when the loaded assembly has exactly one DbContext.")] string? contextName = null,
        [Description("Non-empty, case-insensitive substring to match against entity, property, and relationship names.")] string query = "",
        [Description("Maximum number of entity matches to return. Defaults to 10 and is capped at 25.")] int? maxResults = null,
        [Description("Logical connection name from the server's connection registry. Omit to use the active connection selected by swap_connection.")] string? connectionName = null,
        [Description("Optional name of a target registered via load_assembly's targetName parameter. Omit to use the current default target.")] string? targetName = null)
        => Execute("search_schema", () => SearchSchemaCore(contextName, query, maxResults, connectionName, targetName));

    private string SearchSchemaCore(string? contextName, string query, int? maxResults, string? connectionName, string? targetName)
    {
        if (string.IsNullOrWhiteSpace(query))
            throw new McpException("`query` must not be empty.");

        var effectiveMaxResults = maxResults ?? Schema.SchemaSlicer.DefaultSearchResults;
        if (effectiveMaxResults < 1 || effectiveMaxResults > Schema.SchemaSlicer.MaxSearchResults)
            throw new McpException($"`maxResults` must be between 1 and {Schema.SchemaSlicer.MaxSearchResults}.");

        var entry = ResolveConnection(connectionName, targetName);
        var contextType = ResolveContextType(contextName, entry, targetName);
        EnsureContextReachable(contextType, entry);
        var schema = GetOrBuildSchema(contextType, entry);
        var policy = new Schema.ConnectionSchemaAccessPolicy(entry.AccessPolicy, contextType.FullName);

        logger.LogInformation("search_schema requested. Context={ContextName} Query={Query} MaxResults={MaxResults}", contextType.Name, query, effectiveMaxResults);

        var result = Schema.SchemaSlicer.Search(schema, query, effectiveMaxResults, policy);
        var truncated = result.TotalMatchCount > result.Matches.Count;
        return resultFormatter.Format(new
        {
            contextName = schema.ContextName,
            query,
            maxResults = effectiveMaxResults,
            totalMatchCount = result.TotalMatchCount,
            matches = result.Matches,
            truncated,
        });
    }

    [McpServerTool(Name = "run_query", ReadOnly = true, Destructive = false, Idempotent = true), Description(
        "Executes a safe, read-only LINQPad-style C# expression rooted at a public DbSet property on the selected DbContext. " +
        "For example: Customers.Where(c => c.Age > 18).Select(c => c.Name). A terminal call like .ToList()/.FirstOrDefault() is never required: " +
        "IQueryable results are materialized and capped server-side at 50 rows by default, up to a configured maximum of 200 (scalar aggregates/element operators such as " +
        "Count/FirstOrDefault/Single/Any return single values; already-materialized results like .ToList() return as-is without capping). Add an explicit OrderBy() when using Skip()/Take() to ensure stable ordering. Cursor pagination requires an explicit OrderBy and cannot be combined with Skip. " +
        "The full LINQPad surface is supported: Where, Select, GroupBy, ordering (OrderBy/OrderByDescending/ThenBy/ThenByDescending), Skip, Take, " +
        "Distinct, Count, LongCount, Sum, Average, Min, Max, First, FirstOrDefault, Single, SingleOrDefault, Any, All, Join, GroupJoin, SelectMany, " +
        "Zip, and the set operators Concat/Union/Except/Intersect (which may reference another public DbSet by name, e.g. " +
        "Customers.Select(c => c.Name).Union(Orders.Select(o => o.OwnerName))). " +
        "The response includes hasMoreRows: true when at least one further row exists beyond the returned page (rows/rowCount are capped at " +
        "effectiveTake for IQueryable results); it is false for take:0, scalar results, and already-materialized collections. " +
        "Optionally accepts include: an array of dot-separated EF navigation paths (e.g. [\"Orders\", \"Orders.OrderLines\"]) rooted at the " +
        "query's entity type; each path is validated against the EF model before execution (unknown/scalar/duplicate/cyclic paths, or paths " +
        "exceeding the server-configured max depth/count, are rejected). Included collections are ordered deterministically by primary key and " +
        "capped server-side (database-side, via a filtered Take()) at the configured per-parent maximum; included reference navigations are not " +
        "capped. When include is supplied, all mapped scalar properties are returned along with only the requested navigation branches per row.")]
    public Task<string> RunQuery(
        [Description("CLR type name of the DbContext, as returned by list_contexts.")] string contextName,
        [Description("LINQPad-style expression rooted at a public DbSet property, e.g. Customers.Where(c => c.Age > 18).Select(c => c.Name). ")] string query,
        [Description("Logical connection name from the server's connection registry. Omit to use the active connection selected by swap_connection.")] string? connectionName = null,
        [Description("Optional name of a target registered via load_assembly's targetName parameter. Omit to use the current default target.")] string? targetName = null,
        [Description("Optional dot-separated EF navigation paths to include, e.g. [\"Orders\", \"Orders.OrderLines\"]. Each included collection is capped server-side at a configured per-parent maximum and ordered deterministically by primary key.")] IReadOnlyList<string>? include = null,
        [Description("Optional forward-only keyset pagination. Use { mode: \"cursor\" } for the first page and pass the returned nextCursor as cursor for later pages. Requires an explicitly ordered entity query and cannot be combined with Skip().")] QueryPagination? pagination = null,
        CancellationToken cancellationToken = default)
        => ExecuteAsync("run_query", () => RunQueryCore(contextName, query, connectionName, targetName, include, pagination, cancellationToken));

    private async Task<string> RunQueryCore(string contextName, string query, string? connectionName, string? targetName, IReadOnlyList<string>? include, QueryPagination? pagination, CancellationToken cancellationToken)
    {
        var entry = ResolveConnection(connectionName, targetName);
        var contextType = ResolveContextType(contextName, entry, targetName);

        // Entity-level access policy (P0 #9) is enforced here because the Roslyn engine constructs its
        // own DbContext subclass and never calls CreateContext (which only enforces context-level
        // reachability). The root DbSet plus any other DbSet referenced via set operators
        // (Union/Concat/...) are resolved to their entity type names up front so this single
        // enforcement point uses the same names the policy is configured with.
        EnsureContextReachable(contextType, entry);
        try
        {
            // NormalizeAndGetRoot enforces single-expression mode (strips a trailing ';' and rejects
            // multi-statement and top-level blocks) and requires the root DbSet name at the start. This
            // behavior is intentional: statement-mode queries remain unsupported by design because entity-
            // level access-policy enforcement (P0 #9) relies on this pre-compilation, syntactic root/entity
            // extraction (string/regex-based, not a full AST or expression-tree analysis) performed before
            // Roslyn compilation/execution. See docs/development/query-execution.md for rationale.
            var (rootName, expressionText) = QueryExecutor.NormalizeAndGetRoot(query, queryExecutionOptions.MaxQueryLength);
            foreach (var entityName in QueryExecutor.ResolveReferencedEntityNames(contextType, rootName, expressionText))
            {
                EnsureEntityAllowed(contextType, entry, entityName);
            }
            if (pagination?.Cursor is { } cursor)
            {
                CursorPaginationExecutor.ValidateToken(cursor, queryExecutionOptions.CursorSigningKey, contextType);
            }

            QueryResult result;
            try
            {
                result = await ExecuteRoslynAsync(contextType, entry, rootName, expressionText, targetName, include, pagination, cancellationToken);
            }
            catch (QueryExecutionException)
            {
                metrics.RecordQueryExecution("run_query", ResolveEffectiveProvider(contextType, entry).ToString(), contextType.Name, rowCount: null, succeeded: false);
                throw;
            }


            metrics.RecordQueryExecution("run_query", ResolveEffectiveProvider(contextType, entry).ToString(), contextType.Name, result.RowCount, succeeded: true);
            return resultFormatter.Format(result);
        }
        catch (QueryExecutionException ex)
        {
            throw new McpException(FormatQueryError(ex));
        }
    }
    private Task<QueryResult> ExecuteRoslynAsync(Type contextType, ConnectionRegistryEntry entry, string rootName, string query, string? targetName, IReadOnlyList<string>? include, QueryPagination? pagination, CancellationToken cancellationToken)
    {
        if (entry.Source == ConnectionSource.ApplicationFactory && queryExecutionOptions.Mode == QueryExecutionMode.InProcess)
        {
            throw new QueryExecutionException(
                "ApplicationFactory connections require QueryExecution:Mode to be OutOfProcess, Pooled, or Auto; " +
                "the target application's startup logic must not run in the MCP server process.");
        }

        var target = RequireLoadedAssembly(targetName);
        var provider = ResolveEffectiveProvider(contextType, entry);
        var request = new QueryRequest { Query = query, Include = include, RootEntityName = rootName, Pagination = pagination };
        return queryExecutionOptions.Mode switch
        {
            QueryExecutionMode.InProcess => roslynQueryExecutor.ExecuteAsync(target, contextType, entry, provider, request, cancellationToken),
            QueryExecutionMode.Pooled => pooledOutOfProcessRoslynQueryExecutor.ExecuteAsync(target, contextType, entry, provider, request, cancellationToken),
            QueryExecutionMode.OutOfProcess or QueryExecutionMode.Auto => outOfProcessRoslynQueryExecutor.ExecuteAsync(target, contextType, entry, provider, request, cancellationToken),
            _ => throw new InvalidOperationException($"Unsupported query execution mode '{queryExecutionOptions.Mode}'."),
        };
    }

    [McpServerTool(Name = "preview_query_sql", ReadOnly = true, Destructive = false, Idempotent = true), Description(
        "Previews the SQL a run_query expression would issue, without executing it: the ToQueryString() call itself never opens a " +
        "database connection, runs a command, or reads/writes rows - however, a caller-supplied expression may force enumeration " +
        "or other side effects before that point. Accepts the exact same LINQPad-style expression syntax as run_query, e.g. " +
        "Customers.Where(c => c.Age > 18).Select(c => c.Name). Only queries whose final value is an unexecuted IQueryable have SQL " +
        "to preview; scalar/element results (Count, FirstOrDefault, Sum, ...), already-materialized results (.ToList()), and " +
        "operators with no SQL translation (Zip) are rejected - use run_query for those instead. Preview compilation runs in the " +
        "configured isolated query host unless QueryExecution:Mode is InProcess, and is available for every connection run_query " +
        "supports, including ApplicationFactory connections (which require an isolated mode). " +
        "Optionally accepts include, with the same syntax and validation as run_query's include parameter, to preview the SQL including " +
        "the filtered/capped Include()/ThenInclude() calls it would issue.")]
    public Task<string> PreviewQuerySql(
        [Description("CLR type name of the DbContext, as returned by list_contexts.")] string contextName,
        [Description("LINQPad-style expression rooted at a public DbSet property, e.g. Customers.Where(c => c.Age > 18).Select(c => c.Name). ")] string query,
        [Description("Logical connection name from the server's connection registry. Omit to use the active connection selected by swap_connection.")] string? connectionName = null,
        [Description("Optional name of a target registered via load_assembly's targetName parameter. Omit to use the current default target.")] string? targetName = null,
        [Description("Optional dot-separated EF navigation paths to include, e.g. [\"Orders\", \"Orders.OrderLines\"]. Same validation and capping rules as run_query's include parameter.")] IReadOnlyList<string>? include = null,
        CancellationToken cancellationToken = default)
        => ExecuteAsync("preview_query_sql", () => PreviewQuerySqlCore(contextName, query, connectionName, targetName, include, cancellationToken));

    private async Task<string> PreviewQuerySqlCore(string contextName, string query, string? connectionName, string? targetName, IReadOnlyList<string>? include, CancellationToken cancellationToken)
    {
        var entry = ResolveConnection(connectionName, targetName);
        var contextType = ResolveContextType(contextName, entry, targetName);

        // Shares the exact same access-policy/validation pipeline as run_query (see RunQueryCore):
        // context-level reachability, then entity-level allow-listing for the root DbSet and any
        // other DbSet referenced via set operators (Union/Concat/...).
        EnsureContextReachable(contextType, entry);
        try
        {
            var (rootName, expressionText) = QueryExecutor.NormalizeAndGetRoot(query, queryExecutionOptions.MaxQueryLength);
            foreach (var entityName in QueryExecutor.ResolveReferencedEntityNames(contextType, rootName, expressionText))
            {
                EnsureEntityAllowed(contextType, entry, entityName);
            }

            if (entry.Source == ConnectionSource.ApplicationFactory && queryExecutionOptions.Mode == QueryExecutionMode.InProcess)
            {
                throw new QueryExecutionException(
                    "ApplicationFactory connections require QueryExecution:Mode to be OutOfProcess, Pooled, or Auto; " +
                    "the target application's startup logic must not run in the MCP server process.");
            }

            var target = RequireLoadedAssembly(targetName);
            var provider = ResolveEffectiveProvider(contextType, entry);
            var request = new QueryRequest { Query = expressionText, Include = include };
            var result = queryExecutionOptions.Mode switch
            {
                QueryExecutionMode.InProcess => await roslynQueryExecutor.PreviewSqlAsync(target, contextType, entry, provider, request, cancellationToken),
                QueryExecutionMode.Pooled => await pooledOutOfProcessRoslynQueryExecutor.PreviewSqlAsync(target, contextType, entry, provider, request, cancellationToken),
                QueryExecutionMode.OutOfProcess or QueryExecutionMode.Auto => await outOfProcessRoslynQueryExecutor.PreviewSqlAsync(target, contextType, entry, provider, request, cancellationToken),
                _ => throw new InvalidOperationException($"Unsupported query execution mode '{queryExecutionOptions.Mode}'."),
            };
            return resultFormatter.Format(result);
        }
        catch (QueryExecutionException ex)
        {
            throw new McpException(FormatQueryError(ex));
        }
    }

    [McpServerTool(Name = "run_sql_query", ReadOnly = false, Destructive = true), Description(
        "Executes a parameterized raw SQL command against a Development ReadWrite connection. This potentially " +
        "destructive tool is unavailable unless RawSqlExecution:Enabled is explicitly set to true on the server; " +
        "it is always rejected for Production and ReadOnly connections. Use @p0, @p1, ... placeholders for values " +
        "provided through parameters. Result rows are capped server-side.")]
    public Task<string> RunSqlQuery(
        [Description("CLR type name of the DbContext, as returned by list_contexts.")] string contextName,
        [Description("Raw SQL command text. Use @p0, @p1, ... for values rather than embedding them in this string.")] string sql,
        [Description("Logical connection name from the server's connection registry. Omit to use the active connection selected by swap_connection.")] string? connectionName = null,
        [Description("Positional parameter values referenced by SQL placeholders @p0, @p1, ...")] object?[]? parameters = null,
        [Description("Optional name of a target registered via load_assembly's targetName parameter. Omit to use the current default target.")] string? targetName = null,
        CancellationToken cancellationToken = default)
        => ExecuteAsync("run_sql_query", () => RunSqlQueryCore(contextName, sql, connectionName, parameters, targetName, cancellationToken));

    private async Task<string> RunSqlQueryCore(string contextName, string sql, string? connectionName, object?[]? parameters, string? targetName, CancellationToken cancellationToken)
    {
        if (!rawSqlExecutionOptions.Enabled)
        {
            throw new McpException(
                "Raw SQL execution is disabled by default as a safety guard. To enable it, set " +
                "RawSqlExecution:Enabled to true in the server's configuration (appsettings.json, an " +
                "environment variable such as DOTNETEFCOREMCP_RawSqlExecution__Enabled=true, or user-secrets) " +
                "and restart the MCP server process - this cannot be toggled per-request or per-session from " +
                "an MCP client. Even when enabled, run_sql_query still refuses Production connections and " +
                "requires a ReadWrite connection, so consider whether run_query (structured, always-on, " +
                "read-only LINQ-style querying) already covers your need before enabling raw SQL.");
        }

        var entry = ResolveConnection(connectionName, targetName);
        var contextType = ResolveContextType(contextName, entry, targetName);
        if (entry.IsProduction)
        {
            throw new McpException("Raw SQL execution is not permitted for production connections.");
        }

        if (entry.AccessMode != ConnectionAccessMode.ReadWrite)
        {
            throw new McpException("Raw SQL execution requires a ReadWrite connection.");
        }

        using var context = CreateContext(contextType, entry);
        var provider = ResolveEffectiveProvider(contextType, entry);
        try
        {
            var result = await sqlQueryExecutor.ExecuteAsync(
                context,
                new SqlQueryRequest { Sql = sql, Parameters = parameters },
                entry.CommandTimeoutSeconds,
                cancellationToken);
            metrics.RecordQueryExecution("run_sql_query", provider.ToString(), contextType.Name, result.AffectedRows ?? result.ReturnedRowCount, succeeded: true);
            return resultFormatter.Format(result);
        }
        catch (QueryExecutionException ex)
        {
            metrics.RecordQueryExecution("run_sql_query", provider.ToString(), contextType.Name, rowCount: null, succeeded: false);
            throw new McpException(FormatSqlQueryError(ex));
        }
    }

    [McpServerTool(Name = "list_migrations", ReadOnly = true, Destructive = false, Idempotent = true), Description(
        "Inspects Entity Framework Core migration state for a DbContext: which migrations are known to the " +
        "migration assembly, which are applied (per __EFMigrationsHistory), and which are pending. Always " +
        "available on every connection, including Production and ReadOnly connections, because it only reads " +
        "__EFMigrationsHistory and migration metadata (no DDL/DML). When the " +
        "target database is unreachable, databaseExists is false and every known migration is reported pending " +
        "with appliedStateAvailable set to false rather than presenting metadata as applied state. Mirrors " +
        "'dotnet ef migrations list': migrations[] lists every known migration in order with applied " +
        "(true/false, or null when applied state is unavailable); knownMigrationCount of 0 usually means the " +
        "wrong migrationsAssembly (a warning then says so; pass the DLL path of the project that holds the migrations); lastAppliedMigration is the anchor for generate_migration_script " +
        "fromMigration; unknownAppliedMigrations are history rows the loaded code doesn't know (database ahead " +
        "of or diverged from the code); pendingMigrations[].outOfOrder is true when a pending migration sorts " +
        "before lastAppliedMigration; hasPendingModelChanges mirrors 'dotnet ef migrations " +
        "has-pending-model-changes' (null when it can't be computed) and doesn't need the database. When a " +
        "query fails with 'Invalid column name' / 'Invalid object name' / 'no such column' / 'no such table' / " +
        "'column ... does not exist', call list_migrations (and then compare_schema) for the failing connection " +
        "to check whether the database is missing migrations. Long histories are summarized: appliedMigrations, migrations and " +
        "unknownAppliedMigrations list only the latest entries (see the *Count fields and listsTruncated); pass fullLists to get every entry. " +
        "pendingMigrations is always complete.")]
    public Task<string> ListMigrations(
        [Description("CLR type name of the DbContext, as returned by list_contexts.")] string contextName,
        [Description("Logical connection name from the server's connection registry. Omit to use the active connection selected by swap_connection.")] string? connectionName = null,
        [Description("Simple name or DLL path of the assembly containing the migrations, when they live in a different assembly than the DbContext type. Omit when migrations are in the same assembly as the DbContext (the default). A simple name is resolved as a dependency of the currently loaded target assembly; a path is loaded explicitly, subject to the same AssemblyLoader:AllowedRoots restriction as load_assembly.")] string? migrationsAssembly = null,
        [Description("When true, returns every applied/known/unknown-applied migration instead of only the latest entries of each list. Omit unless you need the whole history.")] bool fullLists = false,
        CancellationToken cancellationToken = default)
        => ExecuteAsync("list_migrations", () => ListMigrationsCore(contextName, connectionName, migrationsAssembly, fullLists, cancellationToken));

    private async Task<string> ListMigrationsCore(string contextName, string? connectionName, string? migrationsAssembly, bool fullLists, CancellationToken cancellationToken)
    {
        var entry = ResolveConnection(connectionName);
        var contextType = ResolveContextType(contextName, entry);
        var resolvedMigrationsAssembly = ResolveMigrationsAssembly(migrationsAssembly);
        var provider = ResolveEffectiveProvider(contextType, entry);
        using var context = CreateContext(contextType, entry, resolvedMigrationsAssembly);
        try
        {
            var result = await migrationInspector.InspectAsync(context, entry, provider, cancellationToken);
            var warnings = BuildMigrationWarnings(result, migrationsAssembly);
            var limit = fullLists ? int.MaxValue : Math.Max(1, migrationsOptions.MaxListedMigrations);
            var listsTruncated = result.AppliedMigrations.Count > limit || result.Migrations.Count > limit || result.UnknownAppliedMigrations.Count > limit;
            if (listsTruncated)
            {
                warnings.Add($"appliedMigrations, migrations and unknownAppliedMigrations show only their latest {limit} entries; the *Count fields give the totals. Pass fullLists to list every entry.");
            }

            return resultFormatter.Format(new
            {
                contextName = contextType.Name,
                connectionName = entry.Name,
                appliedMigrations = TakeLast(result.AppliedMigrations, limit),
                pendingMigrations = result.PendingMigrations,
                databaseExists = result.DatabaseExists,
                appliedStateAvailable = result.AppliedStateAvailable,
                migrations = TakeLast(result.Migrations, limit),
                knownMigrationCount = result.KnownMigrationCount,
                appliedMigrationCount = result.AppliedMigrations.Count,
                unknownAppliedMigrationCount = result.UnknownAppliedMigrations.Count,
                lastAppliedMigration = result.LastAppliedMigration,
                unknownAppliedMigrations = TakeLast(result.UnknownAppliedMigrations, limit),
                listsTruncated,
                hasPendingModelChanges = result.HasPendingModelChanges,
                warnings = warnings.Count > 0 ? warnings : null,
            });
        }
        catch (MigrationInspectionException ex)
        {
            throw new McpException(FormatSubsystemError(ex));
        }
    }

    private static IReadOnlyList<T> TakeLast<T>(IReadOnlyList<T> items, int limit) =>
        items.Count <= limit ? items : items.Skip(items.Count - limit).ToList();

    private static List<string> BuildMigrationWarnings(MigrationsInspectionResult result, string? migrationsAssembly)
    {
        var warnings = new List<string>();
        if (result.KnownMigrationCount == 0)
        {
            var current = string.IsNullOrWhiteSpace(migrationsAssembly) ? "the context's own assembly" : $"migrationsAssembly '{migrationsAssembly}'";
            var consequence = result.UnknownAppliedMigrations.Count > 0
                ? "so every applied migration shows as unknown and nothing can be reported pending. The migrations probably live in a different project"
                : "so nothing can be reported pending. If you expected migrations, they probably live in a different project";
            warnings.Add(
                $"No migrations were found in {current}, {consequence}: pass migrationsAssembly as the path to that project's built DLL " +
                "(for example <repo>/src/<Project>/bin/Debug/<tfm>/<Project>.dll, which also works for a sibling project that is not a dependency of the loaded assembly).");
        }
        else if (result.UnknownAppliedMigrations.Count > 0)
        {
            warnings.Add(
                $"{result.UnknownAppliedMigrations.Count} applied migration(s) are unknown to the loaded code: the database is ahead of, or diverged from, this build (or migrationsAssembly points at a different set of migrations).");
        }

        return warnings;
    }

    [McpServerTool(Name = "describe_migration", ReadOnly = true, Destructive = false, Idempotent = true), Description(
        "Describes the structured Up or Down operations of an EF Core migration without generating or " +
        "executing SQL. Accepts a full migration ID or a unique case-insensitive suffix/name. Always " +
        "available, including Production and ReadOnly connections; connectionName only selects the " +
        "provider and the database is never opened. SQL operation bodies are capped server-side.")]
    public Task<string> DescribeMigration(
        [Description("CLR type name of the DbContext, as returned by list_contexts.")] string contextName,
        [Description("Full migration ID or a unique case-insensitive suffix such as AddCustomerEmail. Call list_migrations to discover IDs.")] string migrationId,
        [Description("Logical connection name used only to select the provider. Omit to use the active connection. No database connection is opened.")] string? connectionName = null,
        [Description("Simple name or DLL path of the migrations assembly, as for list_migrations. Paths must satisfy AssemblyLoader:AllowedRoots.")] string? migrationsAssembly = null,
        [Description("Migration direction: up (default) or down.")] string direction = "up",
        CancellationToken cancellationToken = default)
        => ExecuteAsync("describe_migration", () => DescribeMigrationCore(contextName, migrationId, connectionName, migrationsAssembly, direction, cancellationToken));

    private Task<string> DescribeMigrationCore(string contextName, string migrationId, string? connectionName, string? migrationsAssembly, string direction, CancellationToken cancellationToken)
    {
        var parsedDirection = direction?.Trim().ToLowerInvariant() switch
        {
            null or "" or "up" => MigrationDirection.Up,
            "down" => MigrationDirection.Down,
            _ => throw new McpException($"Invalid direction '{direction}'. Use 'up' or 'down'."),
        };

        var entry = ResolveConnection(connectionName);
        var contextType = ResolveContextType(contextName, entry);
        var resolvedMigrationsAssembly = ResolveMigrationsAssembly(migrationsAssembly);
        var provider = ResolveEffectiveProvider(contextType, entry);
        using var context = CreateContext(contextType, entry, resolvedMigrationsAssembly);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = migrationInspector.Describe(context, provider, migrationId, parsedDirection);
            return Task.FromResult(resultFormatter.Format(new
            {
                contextName = contextType.Name,
                migrationId = result.MigrationId,
                direction = result.Direction.ToString().ToLowerInvariant(),
                operations = result.Operations,
                operationCount = result.Operations.Count,
            }));
        }
        catch (MigrationInspectionException ex)
        {
            throw new McpException(FormatSubsystemError(ex));
        }
    }

    [McpServerTool(Name = "compare_schema", ReadOnly = true, Destructive = false, Idempotent = true), Description(
        "Compares the DbContext's EF Core model with the live database catalog (schema drift detection, via " +
        "EfCore.SchemaCompare and EF Core's reverse-engineering reader). Reports notInDatabase (tables/columns/" +
        "keys/indexes the model expects but the database lacks), different (e.g. column type, nullability, " +
        "default SQL), and, with includeExtras, extraInDatabase. Missing tables and columns are attributed to the " +
        "migration that introduces them (introducedBy, introducedByIsPending); introducedBy is absent when no " +
        "migration creates them (a model change without a migration). Always available on every connection, " +
        "including Production and ReadOnly, because it only reads catalog metadata and __EFMigrationsHistory. " +
        "The whole catalog is read on every call, so on large databases pass tables to narrow the report. " +
        "Use it (after list_migrations) when a query fails with 'Invalid column name', 'Invalid object name', " +
        "'no such column', 'no such table', or 'column ... does not exist'.")]
    public Task<string> CompareSchema(
        [Description("CLR type name of the DbContext, as returned by list_contexts.")] string contextName,
        [Description("Logical connection name from the server's connection registry. Omit to use the active connection selected by swap_connection.")] string? connectionName = null,
        [Description("Simple name or DLL path of the migrations assembly, as for list_migrations; used for introducedBy attribution. Paths must satisfy AssemblyLoader:AllowedRoots.")] string? migrationsAssembly = null,
        [Description("Optional table names (schema-qualified or not, case-insensitive) to report on. Filters the reported results only; the whole catalog is still read.")] string[]? tables = null,
        [Description("When true, also reports tables, columns, and indexes that exist in the database but not in the model (extraInDatabase). Off by default because shared databases make this noisy.")] bool includeExtras = false,
        CancellationToken cancellationToken = default)
        => ExecuteAsync("compare_schema", () => CompareSchemaCore(contextName, connectionName, migrationsAssembly, tables, includeExtras, cancellationToken));

    private async Task<string> CompareSchemaCore(string contextName, string? connectionName, string? migrationsAssembly, string[]? tables, bool includeExtras, CancellationToken cancellationToken)
    {
        var entry = ResolveConnection(connectionName);
        var contextType = ResolveContextType(contextName, entry);
        var resolvedMigrationsAssembly = ResolveMigrationsAssembly(migrationsAssembly);
        var provider = ResolveEffectiveProvider(contextType, entry);
        var contextFullName = contextType.FullName ?? contextType.Name;
        var context = CreateContext(contextType, entry, resolvedMigrationsAssembly);
        try
        {
            var request = new SchemaComparisonRequest
            {
                Tables = tables?.Where(t => !string.IsNullOrWhiteSpace(t)).ToList(),
                IncludeExtras = includeExtras,
                IsEntityVisible = entity => entry.AccessPolicy.IsEntityAllowed(contextFullName, entity),
            };
            var result = await _schemaComparer.CompareAsync(context, entry, provider, request, cancellationToken);
            return resultFormatter.Format(new
            {
                contextName = contextType.Name,
                connectionName = entry.Name,
                hasDifferences = result.HasDifferences,
                notInDatabase = result.NotInDatabase,
                different = result.Different,
                extraInDatabase = result.ExtraInDatabase,
                comparedTableCount = result.ComparedTableCount,
                truncated = result.Truncated,
            });
        }
        catch (MigrationInspectionException ex)
        {
            throw new McpException(FormatSubsystemError(ex));
        }
    }

    [McpServerTool(Name = "generate_migration_script", ReadOnly = true, Destructive = false, Idempotent = true), Description(
        "Generates a preview SQL migration script between two migration IDs via IMigrator.GenerateScript. This " +
        "is a preview only: the script is never executed, no transaction is opened, and the database is never " +
        "mutated. Unavailable unless Migrations:Enabled is explicitly set to true on the server; always rejected " +
        "for Production and ReadOnly connections. The generated SQL is capped server-side and truncated at a " +
        "best-effort statement boundary when it exceeds the cap.")]
    public Task<string> GenerateMigrationScript(
        [Description("CLR type name of the DbContext, as returned by list_contexts.")] string contextName,
        [Description("Logical connection name from the server's connection registry. Omit to use the active connection selected by swap_connection.")] string? connectionName = null,
        [Description("Migration ID to script from (exclusive). Omit or pass \"0\" to script from the beginning of history.")] string? fromMigration = null,
        [Description("Migration ID to script to (inclusive). Omit to script through the latest known migration.")] string? toMigration = null,
        [Description("If true (default), generate a script safe to run on an already-applied database (__EFMigrationsHistory-guarded). Not every provider supports idempotent scripts.")] bool idempotent = true,
        [Description("Simple name or DLL path of the assembly containing the migrations, when they live in a different assembly than the DbContext type. Omit when migrations are in the same assembly as the DbContext (the default). A simple name is resolved as a dependency of the currently loaded target assembly; a path is loaded explicitly, subject to the same AssemblyLoader:AllowedRoots restriction as load_assembly.")] string? migrationsAssembly = null,
        CancellationToken cancellationToken = default)
        => ExecuteAsync("generate_migration_script", () => GenerateMigrationScriptCore(contextName, connectionName, fromMigration, toMigration, idempotent, migrationsAssembly, cancellationToken));

    private async Task<string> GenerateMigrationScriptCore(string contextName, string? connectionName, string? fromMigration, string? toMigration, bool idempotent, string? migrationsAssembly, CancellationToken cancellationToken)
    {
        if (!migrationsOptions.Enabled)
        {
            throw new McpException(
                "Migration script generation is disabled by default as a safety guard. To enable it, set " +
                "Migrations:Enabled to true in the server's configuration (appsettings.json, an environment " +
                "variable such as DOTNETEFCOREMCP_Migrations__Enabled=true, or user-secrets) and restart the MCP " +
                "server process - this cannot be toggled per-request or per-session from an MCP client. Even " +
                "when enabled, generate_migration_script still refuses Production and ReadOnly connections, so " +
                "consider whether list_migrations (always-on, read-only inspection) already covers your need " +
                "before enabling script generation.");
        }

        var entry = ResolveConnection(connectionName);
        var contextType = ResolveContextType(contextName, entry);
        if (entry.IsProduction)
        {
            throw new McpException("Migration script generation is not permitted for production connections.");
        }

        if (entry.AccessMode != ConnectionAccessMode.ReadWrite)
        {
            throw new McpException("Migration script generation requires a ReadWrite connection.");
        }

        var resolvedMigrationsAssembly = ResolveMigrationsAssembly(migrationsAssembly);
        using var context = CreateContext(contextType, entry, resolvedMigrationsAssembly);
        try
        {
            var request = new MigrationScriptRequest { FromMigration = fromMigration, ToMigration = toMigration, Idempotent = idempotent };
            var result = await migrationInspector.GenerateScriptAsync(context, entry, request, cancellationToken);
            return resultFormatter.Format(new
            {
                contextName = contextType.Name,
                connectionName = entry.Name,
                fromMigration,
                toMigration,
                idempotent,
                sql = result.Sql,
                truncated = result.Truncated,
                migrationCount = result.MigrationCount,
            });
        }
        catch (MigrationInspectionException ex)
        {
            throw new McpException(FormatSubsystemError(ex));
        }
    }

    [McpServerTool(Name = "list_connections", ReadOnly = true, Destructive = false, Idempotent = true), Description(
        "Lists the connections currently registered in the server's connection registry, including each " +
        "connection's database provider, access mode, environment (Development/Staging/Production), source " +
        "(Explicit or ApplicationFactory - see docs/development/startup-derived-connections.md), whether it " +
        "is a production connection (always read-only, swap-protected), and which one is currently active. " +
        "Connection strings are never exposed. The registry re-reads its configuration source when that " +
        "source changed on disk, so a connection added while the server is running appears here without a " +
        "restart; if an expected connection is still missing, call reload_connections to force a re-read " +
        "before concluding it was never configured.")]
    public string ListConnections()
        => Execute("list_connections", ListConnectionsCore);

    private string ListConnectionsCore()
    {
        var infos = connectionRegistry.ListConnections();
        return resultFormatter.Format(new
        {
            activeConnection = connectionRegistry.ActiveConnectionName,
            registryLoadedAtUtc = connectionRegistry.LastLoadedAtUtc.UtcDateTime.ToString("O"),
            connections = infos.Select(i => new
            {
                name = i.Name,
                provider = i.Provider?.ToString() ?? "(inferred)",
                accessMode = i.AccessMode.ToString(),
                environment = i.Environment.ToString(),
                source = i.Source.ToString(),
                isProduction = i.IsProduction,
                isActive = i.IsActive,
            }),
        });
    }

    [McpServerTool(Name = "reload_connections", ReadOnly = false, Destructive = false), Description(
        "Forces the server to re-read its connection registry configuration and reports which connection " +
        "names were added or removed relative to the previously loaded set, plus the refreshed connection " +
        "list (same redacted shape as list_connections; connection strings are never exposed). Call this when " +
        "a connection you expect is absent from list_connections - for example because it was added to the " +
        "user-secrets store or an environment variable after this server started - instead of concluding the " +
        "connection does not exist or asking the user to restart their MCP client. Read-only with respect to " +
        "the database: it opens no connection and runs no query. The active connection selected by " +
        "swap_connection is preserved when it still exists after the reload.")]
    public string ReloadConnections()
        => Execute("reload_connections", ReloadConnectionsCore);

    private string ReloadConnectionsCore()
    {
        var result = connectionRegistry.Reload();

        if (result.ConfigurationError is not null)
        {
            logger.LogError(
                result.ConfigurationError,
                "Connections configuration is invalid after an explicit reload; every MCP tool call will fail until this is fixed: {Message}",
                result.ConfigurationError.Message);
            throw new McpException(result.ConfigurationError.Message);
        }

        logger.LogInformation(
            "Reloaded connection registry. Added={AddedCount} Removed={RemovedCount} Total={TotalCount}",
            result.AddedConnectionNames.Count, result.RemovedConnectionNames.Count, result.Connections.Count);

        return resultFormatter.Format(new
        {
            activeConnection = connectionRegistry.ActiveConnectionName,
            registryLoadedAtUtc = result.LoadedAtUtc.UtcDateTime.ToString("O"),
            addedConnections = result.AddedConnectionNames,
            removedConnections = result.RemovedConnectionNames,
            connections = result.Connections.Select(i => new
            {
                name = i.Name,
                provider = i.Provider?.ToString() ?? "(inferred)",
                accessMode = i.AccessMode.ToString(),
                environment = i.Environment.ToString(),
                source = i.Source.ToString(),
                isProduction = i.IsProduction,
                isActive = i.IsActive,
            }),
        });
    }

    [McpServerTool(Name = "swap_connection", ReadOnly = false, Destructive = false), Description(
        "Swaps the server's active connection to the named connection, changing which connection subsequent " +
        "get_schema/run_query calls default to when no explicit connectionName is supplied. For production " +
        "connections (environment = Production), this is refused unless allowProduction is set to true.")]
    public string SwapConnection(
        [Description("Logical connection name from the server's connection registry to make active.")] string connectionName,
        [Description("Set to true to allow making a production connection active (for intentionally running diagnostics/read-only queries against production).")] bool allowProduction = false)
        => Execute("swap_connection", () => SwapConnectionCore(connectionName, allowProduction));

    private string SwapConnectionCore(string connectionName, bool allowProduction)
    {
        RequireArgument(connectionName, "connectionName");
        try
        {
            connectionRegistry.SetActive(connectionName, allowProduction);
            ToolSessionState.RecordActiveConnection(agentSession, connectionName, allowProduction);
            return resultFormatter.Format(new
            {
                activeConnection = connectionRegistry.ActiveConnectionName,
            });
        }
        catch (ProductionProtectedException ex)
        {
            logger.LogWarning("Refused swap to production connection. Connection={ConnectionName}", ex.ConnectionName);
            throw new McpException(ex.Message);
        }
        catch (UnknownConnectionException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    // Not destructive (#254): apply=true only adds config files the user asked for, behind Onboarding:AllowInstall.
    [McpServerTool(Name = "onboard", ReadOnly = false, Destructive = false), Description(
        "Reports and optionally installs the optional agent integrations that ship with this MCP server: " +
        "lifecycle hooks (announce this server at session start, remind you to validate EF Core LINQ with it " +
        "after writing a query) and agent skills (notably a feedback skill that turns a bad experience with " +
        "this server into a self-contained GitHub issue with no private code in it). Call this with apply=false " +
        "to see what is available and what is already installed - that is read-only and safe. Installing via " +
        "apply=true additionally requires the server-side Onboarding:AllowInstall setting; when it is off, " +
        "report the suggested command and let the user run it themselves. Only use apply=true after the user " +
        "has explicitly asked for the setup, because it writes configuration files into their repository or " +
        "home directory.")]
    public string Onboard(
        [Description("Absolute path to the workspace or repository to inspect or install into. Omit to use the server's working directory.")] string? workspacePath = null,
        [Description("When false (default), only report status. When true, install the selected components.")] bool apply = false,
        [Description("Install destination: 'workspace' (default; repo-local files you can commit for your team) or 'user' (home directory; applies to every repository).")] string scope = "workspace",
        [Description("What to install: 'hooks', 'skills', or 'all' (default). Ignored when apply is false.")] string what = "all",
        [Description("When true, replace an existing dotnet-efcore-mcp install instead of leaving it as-is.")] bool force = false)
        => Execute("onboard", () => OnboardCore(workspacePath, apply, scope, what, force));

    private string OnboardCore(string? workspacePath, bool apply, string scope, string what, bool force)
    {
        var root = string.IsNullOrWhiteSpace(workspacePath)
            ? Directory.GetCurrentDirectory()
            : workspacePath;

        if (!Directory.Exists(root))
        {
            throw new McpException($"Workspace path '{root}' does not exist.");
        }

        root = Path.GetFullPath(root);

        var resolvedScope = scope.Trim().ToLowerInvariant() switch
        {
            "workspace" or "repo" or "" => InstallScope.Workspace,
            "user" or "global" or "home" => InstallScope.User,
            _ => throw new McpException($"Unsupported scope '{scope}'. Use 'workspace' or 'user'."),
        };

        var components = what.Trim().ToLowerInvariant() switch
        {
            "all" or "" => (hooks: true, skills: true),
            "hooks" or "hook" => (hooks: true, skills: false),
            "skills" or "skill" => (hooks: false, skills: true),
            _ => throw new McpException($"Unsupported value '{what}'. Use 'hooks', 'skills', or 'all'."),
        };

        // Installing writes files that the agent's CLI then executes on every tool call, so it is
        // gated server-side like every other tool here that writes outside the process. The tool
        // description also asks the agent to confirm with the user, but a description is a prompt,
        // not a boundary.
        if (apply && !onboardingOptions.AllowInstall)
        {
            throw new McpException(
                "Installing onboarding files over MCP is disabled by default as a safety guard: an installed "
                + "hook adds a command the agent CLI runs on every subsequent tool call. To enable it, set "
                + "Onboarding:AllowInstall to true in the server's configuration and restart the MCP server "
                + "process. Otherwise ask the user to run this themselves: "
                + OnboardingStatus.InstallCommandHint
                + ". Calling this tool with apply=false to report status always works.");
        }

        var hookInstaller = new HookInstaller(HooksCommand.GetPackageVersion());
        var skillInstaller = new SkillInstaller();
        var applied = new List<object>();

        if (apply)
        {
            if (components.hooks)
            {
                foreach (var client in (HookClient[])[HookClient.Claude, HookClient.Copilot, HookClient.Codex])
                {
                    var result = hookInstaller.Install(client, root, resolvedScope, force);
                    applied.Add(new
                    {
                        component = "hooks",
                        target = HookInstaller.ClientName(client),
                        path = result.FilePath,
                        changed = result.Changed,
                        message = result.Message,
                    });
                }
            }

            if (components.skills)
            {
                foreach (var result in skillInstaller.Install(resolvedScope, root, skillName: null, force))
                {
                    applied.Add(new
                    {
                        component = "skills",
                        target = result.SkillName,
                        path = result.Path,
                        changed = result.Changed,
                        message = result.Message,
                    });
                }
            }
        }

        // Status is read after any install so the response reflects the resulting state rather than
        // the state the call started from.
        var status = new OnboardingInspector(hookInstaller, skillInstaller).Inspect(root);

        return resultFormatter.Format(new
        {
            workspace = status.Workspace,
            scope = HookInstaller.ScopeName(resolvedScope),
            applied = apply ? applied : null,
            hooks = status.Hooks.Select(hook => new
            {
                client = HookInstaller.ClientName(hook.Client),
                workspaceInstalled = hook.WorkspaceInstalled,
                workspacePath = hook.WorkspacePath,
                userInstalled = hook.UserInstalled,
                userPath = hook.UserPath,
            }),
            skillsAvailable = status.SkillsAvailable,
            skills = status.Skills.Select(skill => new
            {
                name = skill.SkillName,
                workspaceInstalled = skill.WorkspaceInstalled,
                workspacePath = skill.WorkspacePath,
                userInstalled = skill.UserInstalled,
                userPath = skill.UserPath,
            }),
            fullyOnboarded = status.FullyOnboarded,
            nextStep = status.FullyOnboarded
                ? "Everything available is installed."
                : apply
                    ? "Restart the agent CLI (or reload the window) so it rescans hooks and skills."
                    : "Ask the user before installing; then call this tool again with apply=true, or run "
                      + OnboardingStatus.InstallCommandHint + ".",
            version = DescribeVersion(),
        });
    }

    /// <summary>
    /// Describes the running version and any available update.
    /// </summary>
    /// <remarks>
    /// Reported here, on a read-only tool the agent calls deliberately, rather than appended to
    /// every tool result. Query and schema results are machine-consumed and often large; adding an
    /// update notice to them would inflate context on every call and invite the model to treat
    /// server maintenance as part of the user's task.
    /// </remarks>
    private object DescribeVersion()
    {
        var result = updateNotifications?.Result;

        return new
        {
            current = PackageVersionProvider.GetPackageVersion(),
            installedVia = result is null ? null : InstallMethodName(result.InstallMethod),

            // Null latest means either "not checked yet" or "nothing newer"; checked distinguishes
            // them so the agent does not report an unfinished check as an up-to-date result.
            checkedForUpdates = result?.Checked ?? false,
            latest = result?.LatestVersion,
            updateAvailable = result?.UpdateAvailable ?? false,
            upgradeCommand = result?.UpgradeCommand,

            // Phrased for the agent to relay, not to act on. Upgrading is the user's decision, and
            // this server never installs anything on their behalf.
            notice = result?.Notice,
        };
    }

    private static string InstallMethodName(InstallMethod method) => method switch
    {
        InstallMethod.GlobalTool => "dotnet-tool-global",
        InstallMethod.LocalTool => "dotnet-tool-local",
        InstallMethod.Dnx => "dnx",
        InstallMethod.Npm => "npm",
        _ => "unknown",
    };

    [McpServerTool(Name = "list_loaded_assemblies", ReadOnly = true, Destructive = false, Idempotent = true), Description(
        "Lists every target assembly currently registered on the server, including each target's logical name, " +
        "source path, load timestamp, and whether it is the current default target used when targetName is " +
        "omitted from load_assembly/list_contexts/get_schema/run_query/run_sql_query.")]
    public string ListLoadedAssemblies()
        => Execute("list_loaded_assemblies", ListLoadedAssembliesCore);

    private string ListLoadedAssembliesCore()
    {
        var targets = assemblyLoader.ListTargets();
        return resultFormatter.Format(new
        {
            defaultTargetName = DisplayTargetName(assemblyLoader.CurrentDefaultTargetName),
            targets = targets.Select(t => new
            {
                targetName = DisplayTargetName(t.Name),
                assemblyPath = t.Handle.AssemblyPath,
                loadedAtUtc = t.Handle.LoadedAtUtc,
                isDefault = t.IsDefault,
            }),
        });
    }

    [McpServerTool(Name = "select_target", ReadOnly = false, Destructive = false), Description(
        "Selects which registered target assembly resolves as the default when load_assembly/list_contexts/" +
        "get_schema/run_query/run_sql_query calls omit targetName. Does not unload or otherwise affect any " +
        "other registered target. The target loaded without a targetName is named \"default\"; select it by that name " +
        "to go back to it.")]
    public string SelectTarget(
        [Description("Logical target name previously registered via load_assembly's targetName parameter.")] string targetName)
        => Execute("select_target", () => SelectTargetCore(targetName));

    private string SelectTargetCore(string targetName)
    {
        RequireArgument(targetName, "targetName");
        try
        {
            assemblyLoader.SelectDefault(targetName);
            ToolSessionState.RecordDefaultTarget(agentSession, assemblyLoader.CurrentDefaultTargetName);
            var selected = assemblyLoader.Get();
            var scan = selected is null ? null : DbContextScanner.FindDbContextTypes(selected.Assembly);
            var warnings = scan is { Descriptors.Count: 0 } ? BuildScanWarnings(scan, selected) : [];
            return resultFormatter.Format(new
            {
                defaultTargetName = DisplayTargetName(assemblyLoader.CurrentDefaultTargetName),
                warnings = warnings.Count > 0 ? warnings : null,
            });
        }
        catch (UnknownAssemblyTargetException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    private static string DisplayTargetName(string targetName) =>
        targetName == AssemblyLoaderService.DefaultTargetName ? AssemblyLoaderService.DefaultTargetAlias : targetName;

    private static void RequireArgument([System.Diagnostics.CodeAnalysis.NotNull] string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new McpException($"{parameterName} is required.");
    }

    private T Execute<T>(string operation, Func<T> action)
    {
        var requestId = Guid.NewGuid().ToString("N");
        using var activity = McpActivitySource.Instance.StartActivity(operation);
        activity?.SetTag("mcp.request_id", requestId);
        using var scope = metrics.BeginToolInvocation(operation, requestId);
        try
        {
            var result = action();
            scope.Complete(succeeded: true, errorCategory: null);
            return result;
        }
        catch (McpException)
        {
            scope.Complete(succeeded: false, errorCategory: SafeErrorCategory<McpException>());
            throw;
        }
        catch (Exception ex) when (ex is AccessPolicyDeniedException or ConnectionRegistryConfigurationException)
        {
            // These carry deliberately non-disclosing, already-safe messages (P0 #9) - surface them
            // directly rather than routing through CreateUnexpectedToolException's opaque, generic
            // "failed unexpectedly" path, which would obscure the actionable denial/misconfiguration
            // reason without adding any further safety.
            scope.Complete(succeeded: false, errorCategory: SafeErrorCategory(ex));
            throw new McpException(ex.Message);
        }
        catch (Exception ex)
        {
            scope.Complete(succeeded: false, errorCategory: SafeErrorCategory(ex));
            throw CreateUnexpectedToolException(operation, ex);
        }
    }

    private async Task<T> ExecuteAsync<T>(string operation, Func<Task<T>> action)
    {
        var requestId = Guid.NewGuid().ToString("N");
        using var activity = McpActivitySource.Instance.StartActivity(operation);
        activity?.SetTag("mcp.request_id", requestId);
        using var scope = metrics.BeginToolInvocation(operation, requestId);
        try
        {
            var result = await action();
            scope.Complete(succeeded: true, errorCategory: null);
            return result;
        }
        catch (McpException)
        {
            scope.Complete(succeeded: false, errorCategory: SafeErrorCategory<McpException>());
            throw;
        }
        catch (OperationCanceledException)
        {
            scope.Complete(succeeded: false, errorCategory: SafeErrorCategory<OperationCanceledException>());
            throw;
        }
        catch (Exception ex) when (ex is AccessPolicyDeniedException or ConnectionRegistryConfigurationException)
        {
            scope.Complete(succeeded: false, errorCategory: SafeErrorCategory(ex));
            throw new McpException(ex.Message);
        }
        catch (Exception ex)
        {
            scope.Complete(succeeded: false, errorCategory: SafeErrorCategory(ex));
            throw CreateUnexpectedToolException(operation, ex);
        }
    }

    /// <summary>Maps an exception to a bounded, low-cardinality error category for telemetry - the
    /// exception's CLR type name (e.g. <c>"AccessPolicyDeniedException"</c>), never its message or
    /// stack trace, which could contain caller-supplied values (connection names, query text, etc.).
    /// The set of thrown exception types in this codebase is fixed at compile time, so this cannot
    /// grow unbounded at runtime.</summary>
    private static string SafeErrorCategory(Exception exception) => exception.GetType().Name;

    private static string SafeErrorCategory<TException>() where TException : Exception => typeof(TException).Name;

    private McpException CreateUnexpectedToolException(string operation, Exception exception)
    {
        var errorId = Guid.NewGuid().ToString("N");
        logger.LogError(exception, "Unexpected error invoking MCP tool {ToolName}. ErrorId={ErrorId}", operation, errorId);
        return new McpException(FormatUnexpectedToolFailure(
            operation, exception, errorId, toolDiagnosticsOptions.ExposeSafeErrorDetails));
    }

    /// <summary>Renders a subsystem failure (migrations, assembly loading, ...) as its own message
    /// plus the flattened inner diagnostic, skipping the cause when the wrapper already inlined it
    /// so it is never reported twice. Credential material is removed either way.</summary>
    internal static string FormatSubsystemError(Exception exception)
    {
        var message = exception.Message;
        var cause = QueryExceptionDetail.Unwrap(exception.InnerException);
        var detail = cause?.Message.Trim();

        if (string.IsNullOrEmpty(detail) || message.Contains(detail, StringComparison.Ordinal))
            return SensitiveTextRedactor.Redact(message) ?? message;

        return SensitiveTextRedactor.Redact($"{message} Cause: {cause!.GetType().Name}: {detail}") ?? message;
    }

    /// <summary>Builds the client-facing message for an otherwise-unhandled tool failure, always
    /// including the flattened underlying diagnostic.
    /// <para>This path used to replace the message with an opaque "failed unexpectedly. Error
    /// reference: &lt;id&gt;" unless <c>ToolDiagnostics:ExposeSafeErrorDetails</c> was enabled
    /// <em>and</em> the host was Development - so in a normal deployment an EF Core translation error
    /// or provider SQL error never reached the calling agent, which is exactly the signal it needs to
    /// correct its own query (issue #85). The detail is now always surfaced, with credential material
    /// removed by <see cref="SensitiveTextRedactor"/>; the error reference is still emitted so a
    /// response can be correlated with the full stack trace in the server logs.</para>
    /// <para><paramref name="exposeSafeErrorDetails"/> no longer controls whether the cause is
    /// disclosed. It now adds the <em>outer</em> exception's type, which the flattened cause
    /// deliberately omits and which is informative when the wrapper itself is the interesting part
    /// (an assembly load failure, say). It remains Development-only.</para>
    /// <para><strong>Residual risk, accepted deliberately.</strong> This is the generic catch-all, so
    /// the exception can originate in arbitrary code - target application startup, a result
    /// formatter, a provider extension - and such a message could in principle embed row values or
    /// filesystem paths that a credential-keyword redactor cannot recognize. That is accepted
    /// because an MCP caller reaching this path is already authorized to read rows through
    /// <c>run_query</c>, so echoed row content is not a privilege escalation for it; the narrow
    /// exception is a caller whose access policy denies an entity whose data then appears inside an
    /// unrelated failure message. Operators who cannot accept that should restrict entity access at
    /// the connection level rather than rely on error opacity, which also withheld every
    /// actionable EF Core diagnostic.</para></summary>
    internal static string FormatUnexpectedToolFailure(
        string operation, Exception exception, string errorId, bool exposeSafeErrorDetails = false)
    {
        var detail = SensitiveTextRedactor.Redact(QueryExceptionDetail.Describe(exception));
        var hint = DescribeIfAssemblyIdentitySplit(exception) ?? GenericUnexpectedErrorHint;
        var prefix = $"{operation} failed unexpectedly. Error reference: {errorId}.";
        var category = exposeSafeErrorDetails || string.IsNullOrEmpty(detail)
            ? $" Failure category: {exception.GetType().Name}."
            : string.Empty;

        return string.IsNullOrEmpty(detail)
            ? $"{prefix}{category} Next step: {hint}"
            : $"{prefix}{category} Cause: {detail} Next step: {hint}";
    }

    /// <summary>Recognizes the small family of exceptions ("field/method not found", "type could not be
    /// loaded", "could not load file or assembly") that .NET throws when code in the isolated target
    /// <see cref="System.Runtime.Loader.AssemblyLoadContext"/> touches a type from an assembly that is loaded twice - once in
    /// the default context (shared by the server and, transitively, EF Core) and once as a second,
    /// type-identity-incompatible copy inside the target's own context - instead of resolving to a
    /// single shared copy. This is a server-side <c>SharedFrameworkAssemblyNames.Value</c>
    /// configuration gap, not a problem with the target project, but the raw CLR exception message
    /// (e.g. "Field not found: 'Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.CommandExecuting'")
    /// gives no hint of that, sending anyone debugging it down the wrong path entirely. Returns
    /// <see langword="null"/> for exceptions unrelated to this pattern so they receive the generic,
    /// vetted diagnostic hint instead.</summary>
    private static string? DescribeIfAssemblyIdentitySplit(Exception exception)
    {
        if (FindMissingFile(exception) is { } missingFile)
        {
            return $"The target could not find the dependency '{missingFile}' next to the assembly it was loaded from. " +
                "Build the project that owns it (so its output folder contains its dependencies), then call load_assembly again " +
                "or pass migrationsAssembly as the DLL path of that project's own build output. The file is simply missing; reloading the same build will not help.";
        }

        if (exception is not (MissingFieldException or MissingMethodException or TypeLoadException
            or TypeInitializationException or FileLoadException))
        {
            return null;
        }

        return "This looks like an assembly load context (ALC) type-identity mismatch inside the MCP " +
            "server, not a problem with the target project: the target assembly was loaded into an " +
            "isolated ALC that ended up with its own separate copy of a dependency the shared EF Core " +
            "assemblies also reference (for example Microsoft.Extensions.Logging.Abstractions), instead " +
            "of sharing the server's copy. That produces two type-incompatible copies of the same type, " +
            "which surfaces as a confusing \"field/method not found\" or \"could not load\" error even " +
            "though the member genuinely exists. If this keeps happening for a specific dependency, it " +
            "usually means that assembly's simple name needs to be added to " +
            "SharedFrameworkAssemblyNames.Value in the MCP server itself; retrying or " +
            "reloading the assembly will not help.";
    }

    private static string? FindMissingFile(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is FileNotFoundException { FileName: { Length: > 0 } fileName } notFound
                && IsAssemblyResolutionFailure(notFound, fileName))
            {
                try
                {
                    return new System.Reflection.AssemblyName(fileName).Name ?? fileName;
                }
                catch (Exception ex) when (ex is ArgumentException or FileLoadException)
                {
                    return fileName;
                }
            }
        }

        return null;
    }

    // The runtime reports an unresolved dependency with an assembly display name ("X, Version=...") and a "Could not load file or assembly" message; a missing config or data file is neither.
    private static bool IsAssemblyResolutionFailure(FileNotFoundException exception, string fileName) =>
        fileName.Contains(", Version=", StringComparison.Ordinal)
        || exception.Message.StartsWith("Could not load file or assembly", StringComparison.Ordinal);

    private LoadedAssemblyHandle RequireLoadedAssembly(string? targetName = null)
    {
        try
        {
            return assemblyLoader.Get(targetName)
                ?? throw new McpException(BuildNoTargetLoadedMessage());
        }
        catch (UnknownAssemblyTargetException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    private string BuildNoTargetLoadedMessage()
    {
        // The CLI already discovers in --workspace (or the current directory) before the call runs.
        if (!ReferenceEquals(_surfaceHints, ToolSurfaceHints.Mcp))
            return _surfaceHints.NoTargetLoaded;

        var candidates = FindRecommendedCandidates(out var workspace);
        if (candidates.Count == 0)
            return _surfaceHints.NoTargetLoaded;

        var source = _workspaceRoots.Client is { Count: > 0 } ? "workspace root" : "server's working directory";
        var message = $"{_surfaceHints.NoTargetLoaded} Recommended candidate in the {source} '{workspace}': " +
            $"load_assembly with assemblyPath '{candidates[0].AssemblyPath}' (project '{candidates[0].ProjectPath}').";
        return candidates.Count == 1
            ? message
            : $"{message} Other candidates: " +
              string.Join("; ", candidates.Skip(1).Select(c => $"'{c.AssemblyPath}' (project '{c.ProjectPath}')")) + ".";
    }

    /// <summary>The top-ranked DbContext candidates (one build per project, best first) under the first of the client's
    /// roots (or the working directory) that has any, searched only in repository or solution roots so an error never
    /// triggers a walk of a home or system directory.</summary>
    private IReadOnlyList<AssemblyCandidate> FindRecommendedCandidates(out string? workspace)
    {
        workspace = null;
        try
        {
            foreach (var root in _workspaceRoots.Searchable(WorkingDirectory()))
            {
                var candidates = assemblyDiscovery.Discover(root)
                    .Where(c => c is { LikelyContainsDbContext: true, IsTestProject: false })
                    .DistinctBy(c => c.ProjectPath, StringComparer.OrdinalIgnoreCase)
                    .Take(MaxCandidatesInNoTargetError)
                    .ToArray();
                if (candidates.Length > 0)
                {
                    workspace = root;
                    return candidates;
                }
            }

            return [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Could not look up a recommended target assembly for the no-target-loaded error.");
            return [];
        }
    }
    /// <summary>Schema retrieval shared by <c>get_schema</c>, <c>get_entity_schema</c>, and
    /// <c>search_schema</c>: returns the already-built schema for <paramref name="contextType"/> +
    /// <paramref name="entry"/> if one is cached, otherwise builds it lazily (constructing a
    /// <c>DbContext</c> via <paramref name="entry"/>) and populates the cache so later calls - for
    /// any of these tools, in any order, against the same connection - reuse it. This means
    /// <c>get_entity_schema</c>/<c>search_schema</c> never require a prior explicit
    /// <c>get_schema</c> call to "prime" the cache. The cache is keyed by both the context type and
    /// <see cref="ConnectionRegistryEntry.SchemaCacheKey"/>, so two connections sharing a DbContext
    /// type never reuse each other's schema, and neither does one connection name that was
    /// repointed at a different database by a mid-session configuration reload.</summary>
    private Schema.SchemaDto GetOrBuildSchema(Type contextType, ConnectionRegistryEntry entry)
    {
        // The cache stores the full, unfiltered schema for this (contextType, connection) pair, so
        // the per-connection AccessPolicy filter is applied to a fresh, non-mutating view every
        // call rather than being baked into the cached value.
        return schemaCache.GetOrBuild(contextType, entry.SchemaCacheKey, () =>
        {
            using var context = CreateContext(contextType, entry);
            return Schema.SchemaBuilder.Build(context);
        });
    }

    /// <summary>Resolves a DbContext by name within the currently loaded assembly. Requires the
    /// already-resolved <paramref name="entry"/> (see <see cref="ResolveConnection"/>) so that,
    /// on a no-match/ambiguous-match error, the disclosed list of "choose one of these" context
    /// names can be restricted to <paramref name="entry"/>'s <c>AccessPolicy</c>-reachable contexts
    /// only (mirroring <c>ListContextsCore</c>'s <c>visibleDescriptors</c> filter). Every call site
    /// therefore calls <see cref="ResolveConnection"/> before this method, not after, so a caller
    /// who passes a denied or nonexistent contextName is never told which real context names
    /// exist beyond what their connection's policy already permits them to see (P0 #9
    /// non-disclosure requirement). A denied-but-real match is still returned here and rejected
    /// uniformly afterward by <see cref="EnsureContextReachable"/>, so it produces the exact same
    /// outward message shape as a genuinely nonexistent name.</summary>
    private Type ResolveContextType(string? contextName, ConnectionRegistryEntry entry, string? targetName = null)
    {
        var handle = RequireLoadedAssembly(targetName);
        var scan = DbContextScanner.FindDbContextTypes(handle.Assembly);
        var contexts = scan.Descriptors;
        var visibleContexts = contexts.Where(c => entry.AccessPolicy.IsContextReachable(c.FullName)).ToArray();

        if (string.IsNullOrWhiteSpace(contextName))
        {
            if (contexts.Count == 1)
                return contexts[0].ClrType;

            throw new McpException(BuildContextSelectionError(
                visibleContexts,
                contexts.Count == 0
                    ? "No DbContexts were found in the currently loaded assembly." + scan.DescribeLoadFailures()
                    : "`contextName` is required because the loaded assembly contains multiple DbContexts."));
        }

        var matches = contexts
            .Where(c => string.Equals(c.FullName, contextName, StringComparison.Ordinal) ||
                        string.Equals(c.Name, contextName, StringComparison.Ordinal))
            .ToArray();

        if (matches.Length == 1)
            return matches[0].ClrType;

        var reason = matches.Length > 1
            ? $"DbContext name '{contextName}' is ambiguous."
            : $"No DbContext named '{contextName}' was found in the currently loaded assembly.";
        throw new McpException(BuildContextSelectionError(visibleContexts, reason));
    }

    private static string BuildContextSelectionError(IReadOnlyList<DbContextDescriptor> contexts, string reason)
    {
        var choices = contexts.Count == 0 ? "(none)" : string.Join(", ", contexts.Select(c => c.Name));
        return $"{reason} Choose one of these short context names: {choices}. Next step: call list_contexts, then pass contextName using a listed short name or fully qualified name.";
    }

    /// <summary>Test seam for <see cref="FormatQueryError"/>, which is otherwise reachable only by
    /// provoking a real provider failure.</summary>
    internal static string FormatQueryErrorForTesting(QueryExecutionException exception) => FormatQueryError(exception);

    internal static string FormatSqlQueryErrorForTesting(QueryExecutionException exception) => FormatSqlQueryError(exception);

    private static string FormatQueryError(QueryExecutionException exception)
    {
        // Redact before returning: a provider can embed its own connection details in a translation
        // or execution error, and this path surfaces the cause just like the others.
        var formatted = AppendSchemaDriftHint(FormatQueryErrorCore(exception));
        return SensitiveTextRedactor.Redact(formatted) ?? formatted;
    }

    private const int MaxCandidatesInNoTargetError = 3;

    private const string SchemaDriftHint =
        "If the model expects a column or table the database lacks, the database may be missing migrations: call list_migrations and compare_schema for this connection.";

    private static readonly Regex MissingSchemaObjectPattern = new(
        @"Invalid (column|object) name|no such (column|table)|\b(column|relation)\b[^\r\n]{0,200}?\bdoes not exist",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    /// <summary>Appends a static pointer to the migration diagnostics tools when an already-formatted
    /// error names a missing column or table; no additional provider text is echoed.</summary>
    private static string AppendSchemaDriftHint(string formatted)
    {
        try
        {
            return MissingSchemaObjectPattern.IsMatch(formatted) ? $"{formatted} {SchemaDriftHint}" : formatted;
        }
        catch (RegexMatchTimeoutException)
        {
            return formatted;
        }
    }

    private static string FormatQueryErrorCore(QueryExecutionException exception)
    {
        var message = exception.Message;

        if (message.Contains("could not be compiled", StringComparison.OrdinalIgnoreCase))
        {
            // A reference-set failure is the server's own, so telling the caller to fix a query
            // that is already correct sends them rewriting working code (#122).
            return message.Contains(QueryCompiler.ReferenceSetFailureMarker, StringComparison.Ordinal)
                ? $"{message} Next step: The MCP server could not assemble a complete set of assembly references for this compilation, so do not rewrite the query; report the named assembly to the server operator, and if the query targets one provider but the error names another (e.g. an Npgsql type on a SQL Server connection), note that in the report."
                : $"{message} Next step: Fix the reported compile error(s) in the query expression (Roslyn execution mode accepts full C# syntax rooted at a DbSet property) and retry.";
        }

        if (message.Contains("compilation timed out", StringComparison.OrdinalIgnoreCase))
        {
            return $"{message} Next step: Retry the same query first; the first compilation after load_assembly is slower because Roslyn and the metadata references are still cold, so a retry often succeeds. If it keeps timing out, simplify the query or raise the server's QueryCompilation:CompileTimeoutSeconds setting.";
        }

        if (message.StartsWith("Query timed out after", StringComparison.Ordinal) ||
            message.StartsWith("Query preview timed out after", StringComparison.Ordinal))
        {
            // The isolated host appends the provider's own wording as " Cause: ..."; the timeout is the whole story.
            var causeIndex = message.IndexOf(" Cause: ", StringComparison.Ordinal);
            return $"{(causeIndex < 0 ? message : message[..causeIndex])} Next step: {QueryTimeoutHint}";
        }

        if (message.Contains("cannot be used with the Roslyn query engine", StringComparison.OrdinalIgnoreCase))
        {
            return $"{message} Next step: Add a public parameterless constructor or a DbContextOptions<T> constructor to the DbContext.";
        }

        if (message.Contains("is not an IQueryable and has no SQL to preview", StringComparison.OrdinalIgnoreCase))
        {
            return $"{message} Next step: Rewrite the query so it ends on a translatable IQueryable operator (e.g. Where/Select/OrderBy), or call run_query instead if you actually need the scalar/materialized result.";
        }

        if (message.Contains("QueryExecution:OutOfProcessHostPath", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("out-of-process query host was not found", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("out-of-process query host is missing its dependency file", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("could not be synthesized for out-of-process query execution", StringComparison.OrdinalIgnoreCase))
        {
            return $"{message} Next step: This is a server-side configuration problem with the out-of-process query host, not a problem with the query itself; ask the server operator to check the QueryExecution:OutOfProcessHostPath setting and the target project's build output.";
        }

        if (message.Contains("out-of-process query host failed to execute the query", StringComparison.OrdinalIgnoreCase))
        {
            return $"{message} Next step: The query host process exited unexpectedly while executing the query; the detail above (if any) is the host's captured stderr - consult server logs for the full stack trace if it is not conclusive.";
        }

        if (message.Contains("out-of-process query host returned an invalid response", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("out-of-process query host did not return a result", StringComparison.OrdinalIgnoreCase))
        {
            return $"{message} Next step: This indicates a protocol-level failure between the server and the query host rather than a problem with the query; consult server logs and retry.";
        }

        if (IsCursorInputError(message))
        {
            return message.Contains(CursorPaginationExecutor.PaginationFailedMessage, StringComparison.Ordinal)
                ? $"{message} Next step: restart pagination without a cursor, with an explicit OrderBy on a non-null key."
                : message;
        }

        if (IsIncludeInputError(message))
        {
            return $"{message} Next step: pass navigation names exactly as listed by get_entity_schema for the query's entity, within the configured include limits.";
        }

        if (IsQueryInputError(message))
        {
            return message;
        }

        // Out-of-process modes have no InnerException to read: the isolated host already flattened
        // the cause into its single wire-level Error string (see QueryHost's ErrorWithCause), so the
        // detail arrives inside `message` and must not be duplicated behind a second "Cause:".
        var cause = message.Contains(" Cause: ", StringComparison.Ordinal)
            ? null
            : QueryExceptionDetail.Describe(exception.InnerException);

        if (message.Contains("RowLimitingOperationWithoutOrderBy", StringComparison.OrdinalIgnoreCase) ||
            cause?.Contains("RowLimitingOperationWithoutOrderBy", StringComparison.OrdinalIgnoreCase) == true)
        {
            return RowLimitWithoutOrderByMessage;
        }

        if (string.IsNullOrEmpty(cause))
            return $"{message} Next step: {ResolveCauseHint(message)}";

        return $"{message} Cause: {cause} Next step: {ResolveCauseHint(cause)}";
    }

    /// <summary>Maps a flattened cause onto the most specific remediation hint available, falling
    /// back to the generic schema/syntax hint. The EF Core translation cases are recognized by the
    /// provider's own wording because EF does not expose distinct exception types for them.</summary>
    private static string ResolveCauseHint(string cause)
    {
        if (cause.Contains("DistinctAfterOrderByWithoutRowLimitingOperatorWarning", StringComparison.OrdinalIgnoreCase))
        {
            return "Apply OrderBy after Distinct, or remove the ordering before Distinct, then retry the query.";
        }

        if (cause.Contains("RowLimitingOperationWithoutOrderByWarning", StringComparison.OrdinalIgnoreCase) ||
            (cause.Contains("Skip", StringComparison.OrdinalIgnoreCase) && cause.Contains("Take", StringComparison.OrdinalIgnoreCase)))
        {
            return "Add a deterministic orderBy expression whenever using skip or take, then retry the query.";
        }

        if (cause.Contains("Globalization Invariant Mode is not supported", StringComparison.OrdinalIgnoreCase))
        {
            return "Enable ICU/globalization support in the target .NET runtime or container, then retry the query.";
        }

        if (cause.Contains("projection containing a collection", StringComparison.OrdinalIgnoreCase))
        {
            return "EF Core cannot combine this operator with a projection that contains a collection. " +
                "Apply the operator before projecting the collection, project only scalar columns, or request the " +
                "related rows through run_query's include parameter instead, then retry.";
        }

        if (cause.Contains("doesn't project necessary information required to uniquely identify it", StringComparison.OrdinalIgnoreCase))
        {
            return "This is EF Core rejecting a collection include over a projection or set operation (Concat/Union/Except/Intersect). " +
                "Apply Include()/ThenInclude() to a single, non-combined query before any set operator, or drop the include and fetch " +
                "the related rows with a second query keyed on the parent ids, then retry.";
        }

        if (cause.Contains("could not be translated", StringComparison.OrdinalIgnoreCase))
        {
            return "EF Core could not translate part of this expression to SQL - the cause above names the offending sub-expression. " +
                "Replace it with a server-translatable equivalent (EF.Functions.*, a supported string/date operator, or a simple " +
                "comparison), or materialize first with run_query and filter client-side, then retry.";
        }

        if (cause.Contains("set operations", StringComparison.OrdinalIgnoreCase) ||
            cause.Contains("Concat", StringComparison.Ordinal) ||
            cause.Contains("Union", StringComparison.Ordinal))
        {
            return "EF Core restricts what may be combined through a set operator (Concat/Union/Except/Intersect) - the cause above " +
                "names the conflict. Align the projections on both sides (same shape, same types, no includes), then retry.";
        }

        if (cause.Contains("no suitable method found to override", StringComparison.OrdinalIgnoreCase) ||
            cause.Contains("does not contain a definition for", StringComparison.OrdinalIgnoreCase))
        {
            return $"The expression references a member that does not exist on the entity. {GenericQueryRecoveryHint}";
        }

        return GenericQueryRecoveryHint;
    }

    private const string RowLimitWithoutOrderByMessage =
        "EF Core rejected the query because a row limit (Take/Skip/First) has no OrderBy, so which rows come back would be " +
        "nondeterministic (RowLimitingOperationWithoutOrderBy is configured as an error on this DbContext). " +
        "Next step: add an explicit OrderBy(...) (for example on the primary key) before Take/Skip/First, then retry.";

    private static bool IsCursorInputError(string message) =>
        message.Contains("cursor", StringComparison.OrdinalIgnoreCase) &&
        (message.StartsWith("The cursor", StringComparison.Ordinal) ||
         message.StartsWith("Cursor pagination", StringComparison.Ordinal) ||
         message.StartsWith("`pagination.mode`", StringComparison.Ordinal));

    private static bool IsIncludeInputError(string message) =>
        message.StartsWith("Include ", StringComparison.Ordinal) ||
        message.StartsWith("Included collection", StringComparison.Ordinal);

    private static bool IsQueryInputError(string message) =>
        message.StartsWith("`query` ", StringComparison.Ordinal) ||
        message.StartsWith("Raw `", StringComparison.Ordinal) ||
        message.StartsWith("Query syntax tree", StringComparison.Ordinal) ||
        message.StartsWith("Query contains ", StringComparison.Ordinal);

    private const string QueryTimeoutHint =
        "The database did not finish within the connection's CommandTimeoutSeconds. Narrow the filter (for example a date range on an indexed column), reduce the aggregation, or raise the connection's CommandTimeoutSeconds, then retry.";

    private const string GenericQueryRecoveryHint =
        "verify entity and property names with get_schema, validate LINQ query syntax, and consult server logs if the problem persists.";

    private const string GenericUnexpectedErrorHint =
        "review the cause above; if it is not conclusive, consult the server logs using the error reference, which correlates with the full stack trace (stack traces are intentionally not returned to MCP callers).";

    /// <summary>Adds actionable next-step guidance to raw SQL execution failures, similar in
    /// spirit to <see cref="FormatQueryError"/> for the structured run_query tool. Raw SQL errors
    /// are frequently just the provider's native error message (e.g. a SQL syntax error or a
    /// missing table/column), which is easy to misdiagnose as "the tool is broken" without a
    /// pointer back toward get_schema/list_contexts.</summary>
    private static string FormatSqlQueryError(QueryExecutionException exception)
    {
        const string hint = "Next step: verify the SQL against get_schema's entity/table names, confirm parameter placeholders (@p0, @p1, ...) match the values supplied, and consult server logs if the problem persists.";
        var cause = QueryExceptionDetail.Describe(exception.InnerException);
        var formatted = string.IsNullOrEmpty(cause)
            ? $"{exception.Message} {hint}"
            : $"{exception.Message} Cause: {cause} {hint}";
        formatted = AppendSchemaDriftHint(formatted);

        return SensitiveTextRedactor.Redact(formatted) ?? formatted;
    }

    /// <summary>Turns a <see cref="DbContextScanResult"/>'s type-load diagnostics into
    /// client-facing warning strings, adding an explicit "zero DbContexts found" warning when the
    /// scan came back empty (regardless of whether that was caused by type-load failures) so the
    /// caller never has to infer the problem from an empty list alone.</summary>
    private static List<string> BuildScanWarnings(DbContextScanResult scan, LoadedAssemblyHandle? handle = null)
    {
        var warnings = new List<string>();

        // Dependency diagnostics come first: an unresolvable shared framework is usually the cause
        // of the type-load failures reported below it, so it should not be buried under them.
        if (handle is not null)
        {
            warnings.AddRange(handle.DependencyDiagnostics);
        }

        if (scan.Descriptors.Count == 0)
        {
            warnings.Add(
                "No DbContext-derived types were found in the loaded assembly. If a DbContext is expected here, " +
                "check that the assembly path points at the project actually declaring it (a DbContext may live in a " +
                "referenced assembly, such as a separate data-access project), and that all of its " +
                "runtime dependencies (including any ASP.NET Core shared framework or transitive NuGet packages) " +
                "are present in the output folder.");
        }

        warnings.AddRange(scan.TypeLoadWarnings);
        return warnings;
    }

    private ConnectionRegistryEntry ResolveConnection(string? connectionName, string? targetName = null)
    {
        ConnectionRegistryEntry entry;
        try
        {
            if (string.IsNullOrWhiteSpace(connectionName))
            {
                var active = connectionRegistry.ActiveConnection;
                if (active is null)
                {
                    throw new McpException(_surfaceHints.NoActiveConnection);
                }
                entry = active;
            }
            else
            {
                entry = connectionRegistry.Get(connectionName);
            }
        }
        catch (UnknownConnectionException ex)
        {
            throw new McpException(ex.Message);
        }

        var handle = string.IsNullOrWhiteSpace(targetName) ? assemblyLoader.Current : RequireLoadedAssembly(targetName);
        if (handle is not null)
        {
            var scan = DbContextScanner.FindDbContextTypes(handle.Assembly);
            if (scan.Descriptors.Count == 0)
                throw new McpException(
                    "No DbContexts were found in the loaded target assembly. Check load_assembly and list_contexts for type loading warnings." +
                    scan.DescribeLoadFailures());

            entry.AccessPolicy.EnsureResolvable(entry.Name, scan.Descriptors);
        }
        return entry;
    }

    private static string EncodeSchemaCursor(string contextName, int totalEntityCount, long offset)
        => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{contextName}\n{totalEntityCount}\n{offset}"));

    private static long? DecodeSchemaCursor(string? cursor, string contextName, int totalEntityCount)
    {
        if (string.IsNullOrWhiteSpace(cursor))
            return null;

        try
        {
            var parts = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(cursor)).Split('\n');
            if (parts.Length != 3 ||
                !string.Equals(parts[0], contextName, StringComparison.Ordinal) ||
                !int.TryParse(parts[1], out var cursorEntityCount) || cursorEntityCount != totalEntityCount ||
                !long.TryParse(parts[2], out var offset) || offset < 0)
            {
                throw new FormatException();
            }

            return offset;
        }
        catch (FormatException)
        {
            throw new McpException("`cursor` is invalid or does not match the current schema. Start again from page 1 to obtain a new cursor.");
        }
    }

    internal static Microsoft.EntityFrameworkCore.DbContext CreateContext(Type contextType, ConnectionRegistryEntry entry, System.Reflection.Assembly? migrationsAssembly = null)
    {
        if (entry.Source == ConnectionSource.ApplicationFactory)
        {
            throw new McpException(
                "ApplicationFactory connections cannot construct a DbContext in the MCP server process. " +
                "Use run_query with QueryExecution:Mode set to OutOfProcess, Pooled, or Auto.");
        }

        EnsureContextReachable(contextType, entry);

        var provider = ResolveEffectiveProvider(contextType, entry);
        try
        {
            return DbContextActivator.CreateInstance(contextType, entry, provider, migrationsAssembly);
        }
        catch (DbContextActivationException ex)
        {
            throw new McpException(FormatSubsystemError(ex));
        }
    }

    /// <summary>Resolves the optional <c>migrationsAssembly</c> tool parameter (a simple assembly
    /// name or a path to a compiled DLL) into a loaded <see cref="System.Reflection.Assembly"/>
    /// suitable for <see cref="DbContextActivator.CreateInstance"/>'s <c>migrationsAssembly</c>
    /// parameter - used by <see cref="ListMigrations"/> and
    /// <see cref="GenerateMigrationScript"/> to support migrations that live in a different
    /// assembly than the <see cref="Microsoft.EntityFrameworkCore.DbContext"/> type. Returns
    /// <c>null</c> unchanged when <paramref name="migrationsAssembly"/> is omitted, preserving the
    /// existing same-assembly behavior.</summary>
    private System.Reflection.Assembly? ResolveMigrationsAssembly(string? migrationsAssembly)
    {
        if (string.IsNullOrWhiteSpace(migrationsAssembly))
        {
            return null;
        }

        var handle = RequireLoadedAssembly();
        try
        {
            return assemblyLoader.ResolveMigrationsAssembly(handle, migrationsAssembly);
        }
        catch (AssemblyLoadFailedException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    /// <summary>Enforces the connection's <see cref="ConnectionAccessPolicy"/> at the context level
    /// before a <c>DbContext</c> is constructed or a query is parsed against it (P0 #9). Denied and
    /// unreachable contexts are rejected through the same <see cref="AccessPolicyDeniedException"/>
    /// path so callers cannot distinguish "denied" from "does not exist".</summary>
    private static void EnsureContextReachable(Type contextType, ConnectionRegistryEntry entry)
    {
        var contextFullName = contextType.FullName ?? contextType.Name;
        if (!entry.AccessPolicy.IsContextReachable(contextFullName))
        {
            throw AccessPolicyDeniedException.ForContext(entry.Name, contextFullName);
        }
    }

    /// <summary>Enforces the connection's <see cref="ConnectionAccessPolicy"/> at the entity level
    /// (P0 #9), in addition to the context-level check already performed by
    /// <see cref="EnsureContextReachable"/>. Used wherever a single target entity/DbSet name is known
    /// before a query is parsed or a mutation is executed.</summary>
    private static void EnsureEntityAllowed(Type contextType, ConnectionRegistryEntry entry, string entityName)
    {
        var contextFullName = contextType.FullName ?? contextType.Name;
        if (!entry.AccessPolicy.IsEntityAllowed(contextFullName, entityName))
        {
            throw AccessPolicyDeniedException.ForEntity(entry.Name, contextFullName, entityName);
        }
    }

    /// <summary>Resolves the provider to configure a context with: an explicit
    /// <see cref="ConnectionRegistryEntry.Provider"/> always wins, otherwise it is inferred from the
    /// EF Core provider package referenced by the loaded target assembly that declares
    /// <paramref name="contextType"/>.</summary>
    private static DatabaseProvider ResolveEffectiveProvider(Type contextType, ConnectionRegistryEntry entry)
    {
        if (entry.Provider is { } configured)
        {
            return configured;
        }

        if (!ProviderInference.TryInfer(contextType.Assembly, out var inferred, out var error))
        {
            throw new McpException($"Connection '{entry.Name}' has no configured provider. {error}");
        }

        return inferred;
    }

    [McpServerTool(Name = "test_connection", ReadOnly = true, Destructive = false, Idempotent = true), Description(
        "Runs a bounded, read-only connectivity probe against a registered connection: resolves the connection " +
        "registry entry and constructs the requested DbContext, then checks whether the provider accepts a " +
        "connection within the connection's configured command timeout. Never executes user SQL, never changes " +
        "the active connection, and never returns connection strings or provider error details - only a " +
        "redacted status (healthy/failed/timedOut).")]
    public Task<string> TestConnection(
        [Description("CLR type name of the DbContext, as returned by list_contexts.")] string contextName,
        [Description("Logical connection name from the server's connection registry. Omit to use the active connection selected by swap_connection.")] string? connectionName = null,
        CancellationToken cancellationToken = default)
        => ExecuteAsync("test_connection", () => TestConnectionCore(contextName, connectionName, cancellationToken));

    private async Task<string> TestConnectionCore(string contextName, string? connectionName, CancellationToken cancellationToken)
    {
        var entry = ResolveConnection(connectionName);
        var contextType = ResolveContextType(contextName, entry);
        var provider = ResolveEffectiveProvider(contextType, entry);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        ConnectionHealthStatus status;
        using (var context = CreateContext(contextType, entry))
        {
            status = await ConnectionHealthChecker.CheckAsync(context, entry.CommandTimeoutSeconds, queryExecutionOptions.CancellationMargin, cancellationToken);
        }
        stopwatch.Stop();

        logger.LogInformation(
            "test_connection completed. Context={ContextName} Connection={ConnectionName} Provider={Provider} Environment={Environment} Status={Status} ElapsedMs={ElapsedMs}",
            contextType.Name, entry.Name, provider, entry.Environment, status, stopwatch.ElapsedMilliseconds);

        return resultFormatter.Format(new
        {
            contextName = contextType.Name,
            connectionName = entry.Name,
            provider = provider.ToString(),
            environment = entry.Environment.ToString(),
            status = status switch
            {
                ConnectionHealthStatus.Healthy => "healthy",
                ConnectionHealthStatus.Failed => "failed",
                ConnectionHealthStatus.TimedOut => "timedOut",
                _ => throw new InvalidOperationException($"Unsupported connection health status '{status}'."),
            },
        });
    }

    [McpServerTool(Name = "insert_entity", ReadOnly = false, Destructive = false), Description(
        "Inserts one metadata-validated entity into a Development ReadWrite connection. This destructive tool is " +
        "disabled unless EntityMutations:Enabled is explicitly true; it always rejects Production and ReadOnly connections.")]
    public Task<string> InsertEntity(
        [Description("CLR type name of the DbContext, as returned by list_contexts.")] string contextName,
        [Description("CLR type name of the entity to insert.")] string entity,
        [Description("Values for writable scalar properties.")] Dictionary<string, JsonElement> values,
        [Description("Logical connection name from the server registry. Required whenever more than one connection is registered; if omitted and exactly one connection is registered, that connection is used.")] string? connectionName = null,
        CancellationToken cancellationToken = default)
        => ExecuteAsync("insert_entity", () => MutateEntityCore(contextName, entity, EntityMutationOperation.Insert, null, values, null, connectionName, cancellationToken));

    // Not destructive (#254): the owner's decision reserves the hint for delete_entity and run_sql_query.
    [McpServerTool(Name = "update_entity", ReadOnly = false, Destructive = false), Description(
        "Updates one metadata-validated entity in a Development ReadWrite connection. This destructive tool is " +
        "disabled unless EntityMutations:Enabled is explicitly true; it always rejects Production and ReadOnly connections.")]
    public Task<string> UpdateEntity(
        [Description("CLR type name of the DbContext, as returned by list_contexts.")] string contextName,
        [Description("CLR type name of the entity to update.")] string entity,
        [Description("Complete primary-key values by exact property name.")] Dictionary<string, JsonElement> key,
        [Description("Non-empty values for writable scalar properties to change.")] Dictionary<string, JsonElement> values,
        [Description("Original values for every concurrency-token property, when required.")] Dictionary<string, JsonElement>? concurrency = null,
        [Description("Logical connection name from the server registry. Required whenever more than one connection is registered; if omitted and exactly one connection is registered, that connection is used.")] string? connectionName = null,
        CancellationToken cancellationToken = default)
        => ExecuteAsync("update_entity", () => MutateEntityCore(contextName, entity, EntityMutationOperation.Update, key, values, concurrency, connectionName, cancellationToken));

    [McpServerTool(Name = "delete_entity", ReadOnly = false, Destructive = true), Description(
        "Deletes one metadata-validated entity from a Development ReadWrite connection. This destructive tool is " +
        "disabled unless EntityMutations:Enabled is explicitly true; it always rejects Production and ReadOnly connections.")]
    public Task<string> DeleteEntity(
        [Description("CLR type name of the DbContext, as returned by list_contexts.")] string contextName,
        [Description("CLR type name of the entity to delete.")] string entity,
        [Description("Complete primary-key values by exact property name.")] Dictionary<string, JsonElement> key,
        [Description("Original values for every concurrency-token property, when required.")] Dictionary<string, JsonElement>? concurrency = null,
        [Description("Logical connection name from the server registry. Required whenever more than one connection is registered; if omitted and exactly one connection is registered, that connection is used.")] string? connectionName = null,
        CancellationToken cancellationToken = default)
        => ExecuteAsync("delete_entity", () => MutateEntityCore(contextName, entity, EntityMutationOperation.Delete, key, null, concurrency, connectionName, cancellationToken));

    private async Task<string> MutateEntityCore(
        string contextName,
        string entity,
        EntityMutationOperation operation,
        Dictionary<string, JsonElement>? key,
        Dictionary<string, JsonElement>? values,
        Dictionary<string, JsonElement>? concurrency,
        string? connectionName,
        CancellationToken cancellationToken)
    {
        if (!entityMutationsOptions.Enabled)
        {
            throw new McpException("Entity mutations are disabled by default as a safety guard. To enable them, set EntityMutations:Enabled to true in the server's configuration and restart the MCP server process. Even when enabled, entity mutations refuse Production connections and require a ReadWrite connection.");
        }

        var entry = ResolveConnection(connectionName);
        var contextType = ResolveContextType(contextName, entry);
        if (entry.IsProduction)
        {
            throw new McpException("Entity mutations are not permitted for production connections.");
        }
        if (entry.AccessMode != ConnectionAccessMode.ReadWrite)
        {
            throw new McpException("Entity mutations require a ReadWrite connection.");
        }

        EnsureEntityAllowed(contextType, entry, entity);

        using var context = CreateContext(contextType, entry);
        try
        {
            var result = await entityMutationExecutor.ExecuteAsync(
                context,
                new EntityMutationRequest(operation, entity, key, values, concurrency),
                cancellationToken);
            if (result.IsConflict)
            {
                return resultFormatter.Format(new
                {
                    contextName,
                    connectionName = entry.Name,
                    entity = result.Entity,
                    operation = "not-found-or-concurrency-conflict",
                    affectedRows = 0
                });
            }

            return resultFormatter.Format(new
            {
                contextName,
                connectionName = entry.Name,
                entity = result.Entity,
                operation = result.Operation,
                affectedRows = result.AffectedRows,
                values = result.Values
            });
        }
        catch (MutationExecutionException ex) when (ex.IsConflict)
        {
            return resultFormatter.Format(new
            {
                contextName,
                connectionName = entry.Name,
                entity,
                operation = "not-found-or-concurrency-conflict",
                affectedRows = 0
            });
        }
        catch (MutationExecutionException ex)
        {
            throw new McpException($"{ex.Message} Next step: correct the request using the DbContext schema and retry.");
        }
    }
}
