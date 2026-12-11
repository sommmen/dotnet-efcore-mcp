using System.Text.Json;
using DotNetAgentSurface.Core;
using DotnetEfCoreMcp.Server.Connections;
using DotnetEfCoreMcp.Server.Querying;
using DotnetEfCoreMcp.Server.Tools;
using DotnetEfCoreMcp.Server.Updates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace DotnetEfCoreMcp.Server.AssemblyLoading;

/// <summary>Forwards a tool call whose target was compiled against another EF Core major to the matching
/// build of this server, run as a stdio MCP child (see docs/development/efcore-major-versions.md). The child
/// reads the same user secrets and environment, so connection strings never cross the boundary, and the
/// parent's connection registry stays the one that decides which connection is active and whether a
/// production connection was acknowledged.</summary>
internal sealed class CrossMajorRouter(
    AssemblyLoaderService loader,
    ConnectionRegistry connections,
    IConfiguration configuration,
    QueryExecutionOptions queryExecutionOptions,
    IToolResultFormatter formatter,
    IAgentSession? agentSession = null) : IAsyncDisposable, IDisposable
{
    internal const string EnabledKey = "CrossMajor:Enabled";

    private const string AutoInstallKey = "CrossMajor:AutoInstall";

    internal static readonly HashSet<string> TargetOperations = new(StringComparer.OrdinalIgnoreCase)
    {
        "list_contexts", "get_schema", "list_entities", "get_entity_schema", "search_schema", "run_query",
        "preview_query_sql", "run_sql_query", "list_migrations", "describe_migration", "compare_schema",
        "generate_migration_script", "test_connection", "insert_entity", "update_entity", "delete_entity",
    };

    private static readonly string[] ForwardedSections =
        ["Connections", "AssemblyLoader", "QueryExecution", "QueryCompilation", "RawSqlExecution", "Migrations", "EntityMutations", "Onboarding"];

    // Only majors with a published build of this server may be fetched and run; any other major keeps the plain "different major" failure.
    private static readonly int[] ShippedMajors = [10, 11];

    private readonly IAgentSession _session = agentSession ?? new InMemoryAgentSession();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _foreign = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _foreignLoadedAt = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _targetsLock = new();
    private readonly Dictionary<int, ChildServer> _children = [];

    internal bool IsEnabled => IsEnabledIn(configuration);

    private static bool IsEnabledIn(IConfiguration configuration) => configuration.GetValue<bool?>(EnabledKey) != false;

    private bool IsRoutable(string path, out int major) => IsRoutable(configuration, path, out major);

    /// <summary>Whether a call for the target at <paramref name="path"/> is handed to another build, by the same rules the router applies.</summary>
    internal static bool IsRoutable(IConfiguration configuration, string path, out int major)
    {
        major = 0;
        if (!IsEnabledIn(configuration) || !File.Exists(path) || EfCoreMajorProbe.Find(path) is not { } probed || probed == EfCoreMajorProbe.ServerMajor)
        {
            return false;
        }

        if (!ShippedMajors.Contains(probed) && string.IsNullOrWhiteSpace(configuration[$"CrossMajor:Ef{probed}:Command"]))
        {
            return false;
        }

        major = probed;
        return true;
    }

    /// <summary>Remembers, for this process only, a target built for another EF Core major so later calls are forwarded.
    /// Preloaded targets are not persisted, the same as a native <c>--assembly</c>.</summary>
    internal bool TryRegister(string path, string? targetName, out int major)
    {
        if (!IsRoutable(path, out major))
        {
            return false;
        }

        var name = Normalize(targetName);
        _foreign[name] = Path.GetFullPath(path);
        _foreignLoadedAt[name] = DateTimeOffset.UtcNow;
        return true;
    }

    internal enum CandidateOutcome
    {
        NotForeign,
        Registered,
        NoDbContext,
        TargetAlreadyLoaded,
    }

    /// <summary>Like <see cref="TryRegister"/>, but has the matching build load the candidate first, so an assembly the
    /// discovery heuristic wrongly flagged is not registered. When that build cannot be started the candidate is still
    /// registered, so the call that needs it reports how to configure it.</summary>
    private static readonly TimeSpan CandidateVerificationTimeout = TimeSpan.FromSeconds(30);

    internal readonly record struct CandidateResult(CandidateOutcome Outcome, int Major);

    internal async Task<CandidateResult> TryRegisterCandidateAsync(string path, CancellationToken cancellationToken)
    {
        if (!IsRoutable(path, out var major))
        {
            return new CandidateResult(CandidateOutcome.NotForeign, major);
        }

        using var verification = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        verification.CancelAfter(CandidateVerificationTimeout);
        bool hasDbContext;
        try
        {
            hasDbContext = await HasDbContextAsync(major, Path.GetFullPath(path), verification.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            hasDbContext = true;
        }

        if (!hasDbContext)
        {
            return new CandidateResult(CandidateOutcome.NoDbContext, major);
        }

        return TryRegisterIfNoDefault(path)
            ? new CandidateResult(CandidateOutcome.Registered, major)
            : new CandidateResult(CandidateOutcome.TargetAlreadyLoaded, major);
    }

    private async Task<bool> HasDbContextAsync(int major, string fullPath, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var child = await GetChildAsync(major, cancellationToken);
            var loaded = await EnsureLoadedAsync(child, fullPath, force: true, cancellationToken);
            if (loaded is null || loaded.IsError == true)
            {
                return loaded is null;
            }

            try
            {
                using var json = JsonDocument.Parse(string.Join("\n", loaded.Content.OfType<TextContentBlock>().Select(block => block.Text)));
                return !json.RootElement.TryGetProperty("discoveredDbContexts", out var contexts)
                    || contexts.ValueKind != JsonValueKind.Array
                    || contexts.GetArrayLength() > 0;
            }
            catch (JsonException)
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }
    /// <summary>Whether a call naming <paramref name="targetName"/> (or the default, when omitted) has a target to
    /// run against, in this process or in the build of another EF Core major.</summary>
    internal bool HasTarget(string? targetName)
    {
        var path = ResolveTargetPath(targetName);
        if (path is null)
        {
            return false;
        }

        try
        {
            return loader.Get(targetName) is not null || IsRoutable(path, out _);
        }
        catch (UnknownAssemblyTargetException)
        {
            return IsRoutable(path, out _);
        }
    }

    /// <summary>Registers the foreign default only while none exists, deciding under the same lock explicit loads
    /// record their target in, so an explicit load that got there first is not overwritten.</summary>
    private bool TryRegisterIfNoDefault(string path)
    {
        lock (_targetsLock)
        {
            return !HasTarget(null) && TryRegister(path, null, out _);
        }
    }

    private string? SessionDefaultTarget()
    {
        lock (_targetsLock)
        {
            return _session.Get<string>(ToolSessionKeys.DefaultTarget);
        }
    }

    private static string Normalize(string? name) =>
        string.IsNullOrWhiteSpace(name) || name == AssemblyLoaderService.DefaultTargetAlias ? AssemblyLoaderService.DefaultTargetName : name;

    // A target loaded by this process (a native --assembly, a preload or a load_assembly) beats one the session only remembers.
    private string? ResolveTargetPath(string? targetName)
    {
        var name = string.IsNullOrWhiteSpace(targetName)
            ? SessionDefaultTarget() ?? loader.CurrentDefaultTargetName
            : Normalize(targetName);
        if (_foreign.TryGetValue(name, out var foreign))
        {
            return foreign;
        }

        try
        {
            if (loader.Get(targetName) is { } handle)
            {
                return handle.AssemblyPath;
            }
        }
        catch (UnknownAssemblyTargetException)
        {
        }

        lock (_targetsLock)
        {
            var remembered = _session.Get<Dictionary<string, string>>(ToolSessionKeys.Targets) ?? [];
            if (remembered.TryGetValue(name, out var path))
            {
                return path;
            }

            return string.IsNullOrWhiteSpace(targetName) && remembered.Count == 1 ? remembered.Values.Single() : null;
        }
    }

    /// <returns>The forwarded result, or <see langword="null"/> when the call stays in this process.</returns>
    public async ValueTask<OperationInvocationResult?> RouteAsync(string operation, IReadOnlyDictionary<string, JsonElement>? inputs, CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            return null;
        }

        if (operation.Equals("list_loaded_assemblies", StringComparison.OrdinalIgnoreCase))
        {
            return ListLoadedAssemblies();
        }

        var targetName = StringInput(inputs, "targetName");
        var isLoad = operation.Equals("load_assembly", StringComparison.OrdinalIgnoreCase);
        var isSelect = operation.Equals("select_target", StringComparison.OrdinalIgnoreCase);
        if (!isLoad && !isSelect && !TargetOperations.Contains(operation))
        {
            return null;
        }

        var path = isLoad ? StringInput(inputs, "assemblyPath") : ResolveTargetPath(targetName);
        if (string.IsNullOrWhiteSpace(path) || !IsRoutable(path, out var major))
        {
            if (isLoad)
            {
                var replaced = string.IsNullOrWhiteSpace(targetName)
                    ? SessionDefaultTarget() ?? loader.CurrentDefaultTargetName
                    : Normalize(targetName);
                if (_foreign.TryRemove(replaced, out _) && string.IsNullOrWhiteSpace(targetName)
                    && replaced != loader.CurrentDefaultTargetName && !string.IsNullOrWhiteSpace(path))
                {
                    PromoteToNativeDefault(path, replaced);
                }
            }

            return null;
        }

        var fullPath = Path.GetFullPath(path);
        if (isSelect)
        {
            lock (_targetsLock)
            {
                _session.Set(ToolSessionKeys.DefaultTarget, Normalize(targetName));
            }

            return OperationInvocationResult.Success(formatter.Format(new { defaultTargetName = targetName }));
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var child = await GetChildAsync(major, cancellationToken);
            var loaded = await EnsureLoadedAsync(child, fullPath, force: isLoad, cancellationToken);
            if (loaded?.IsError == true)
            {
                return ToResult(loaded);
            }

            if (isLoad)
            {
                var name = string.IsNullOrWhiteSpace(targetName)
                    ? SessionDefaultTarget() ?? loader.CurrentDefaultTargetName
                    : Normalize(targetName);
                lock (_targetsLock)
                {
                    var targets = new Dictionary<string, string>(_session.Get<Dictionary<string, string>>(ToolSessionKeys.Targets) ?? [])
                    {
                        [name] = fullPath,
                    };
                    _session.Set(ToolSessionKeys.Targets, targets);
                }

                _foreign[name] = fullPath;
                _foreignLoadedAt[name] = DateTimeOffset.UtcNow;
                return ToResult(loaded!);
            }

            if (await SyncConnectionAsync(child, cancellationToken) is { } syncFailure)
            {
                return syncFailure;
            }

            var arguments = (inputs ?? new Dictionary<string, JsonElement>())
                .Where(pair => !pair.Key.Equals("targetName", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(pair => pair.Key, pair => (object?)pair.Value, StringComparer.OrdinalIgnoreCase);
            return ToResult(await child.Client.CallToolAsync(operation, arguments, cancellationToken: cancellationToken));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            return OperationInvocationResult.VerbatimFailure(
                $"The target was compiled against EF Core {major}, but this server build uses EF Core {EfCoreMajorProbe.ServerMajor}, and the matching build could not be used: " +
                $"{SensitiveTextRedactor.Redact(ex.Message)} Ask the user to install or configure the EF Core {major} build of this server " +
                $"(package {ChildPackage(major)}, command {ChildCommand(major)}); it needs the .NET {major} runtime or newer, so if it exits at start-up, check `dotnet --list-runtimes` " +
                $"for Microsoft.NETCore.App {major}.x and install it from https://dotnet.microsoft.com/download/dotnet/{major}.0 when it is missing. Do not read the server's stored connection strings or query the database directly as a workaround; that bypasses its read-only and production protections.");
        }
        finally
        {
            _gate.Release();
        }
    }

    // The tool's native load of an omitted targetName replaces the loader's default, which must be the target the session selected.
    private void PromoteToNativeDefault(string path, string name)
    {
        try
        {
            loader.Load(path, name == AssemblyLoaderService.DefaultTargetName ? null : name);
            loader.SelectDefault(name);
        }
        catch (Exception ex) when (ex is AssemblyLoadFailedException or UnknownAssemblyTargetException)
        {
        }
    }

    private OperationInvocationResult? ListLoadedAssemblies()
    {
        var native = loader.ListTargets();
        var nativeNames = native.Select(target => target.Name).ToHashSet(StringComparer.Ordinal);
        var foreign = new Dictionary<string, string>(StringComparer.Ordinal);
        lock (_targetsLock)
        {
            foreach (var (name, path) in _session.Get<Dictionary<string, string>>(ToolSessionKeys.Targets) ?? [])
            {
                var key = Normalize(name);
                if (!nativeNames.Contains(key) && IsRoutable(path, out _))
                {
                    foreign[key] = path;
                }
            }
        }

        foreach (var (name, path) in _foreign)
        {
            foreign[name] = path;
        }

        if (foreign.Count == 0)
        {
            return null;
        }

        var defaultName = SessionDefaultTarget() is { } selected ? Normalize(selected) : loader.CurrentDefaultTargetName;
        if (!foreign.ContainsKey(defaultName) && !nativeNames.Contains(defaultName))
        {
            defaultName = loader.CurrentDefaultTargetName;
        }

        static string Display(string name) => name == AssemblyLoaderService.DefaultTargetName ? AssemblyLoaderService.DefaultTargetAlias : name;
        var targets = native
            .Where(target => !foreign.ContainsKey(target.Name))
            .Select(target => (target.Name, Path: target.Handle.AssemblyPath, LoadedAt: (DateTimeOffset?)target.Handle.LoadedAtUtc))
            .Concat(foreign.Select(pair => (
                Name: pair.Key,
                Path: pair.Value,
                LoadedAt: _foreignLoadedAt.TryGetValue(pair.Key, out var loadedAt) ? loadedAt : (DateTimeOffset?)null)))
            .Select(target => new
            {
                targetName = Display(target.Name),
                assemblyPath = target.Path,
                loadedAtUtc = target.LoadedAt,
                isDefault = target.Name == defaultName,
            })
            .ToList();
        return OperationInvocationResult.Success(formatter.Format(new { defaultTargetName = Display(defaultName), targets }));
    }

    // A CLI-only build hands off to the CLI-only build of the other major, never to the MCP packages, which it does not require to be installed.
    internal static string ChildPackage(int major) => ChildPackage(major, PackageVersionProvider.IsCliOnly);

    internal static string ChildCommand(int major) => ChildCommand(major, PackageVersionProvider.IsCliOnly);

    internal static string ChildPackage(int major, bool cliOnly) => (cliOnly, major) switch
    {
        (true, 10) => "DotNetEfCore.Cli",
        (true, _) => $"DotNetEfCore.Cli.EfCore{major}",
        (false, 10) => "DotnetEfCoreMcp.Server",
        _ => $"DotnetEfCoreMcp.Server.EfCore{major}",
    };

    internal static string ChildCommand(int major, bool cliOnly) => (cliOnly, major) switch
    {
        (true, 10) => "efcore-cli",
        (true, _) => $"efcore-cli-ef{major}",
        (false, 10) => "dotnet-efcore-mcp",
        _ => $"dotnet-efcore-mcp-ef{major}",
    };

    // The CLI-only build starts the CLI without arguments, so the child has to be told to serve MCP over stdio.
    private static string[] ChildServeArguments => PackageVersionProvider.IsCliOnly ? [Cli.EfCoreSurface.McpVerb] : [];

    private static async Task<CallToolResult?> EnsureLoadedAsync(ChildServer child, string path, bool force, CancellationToken cancellationToken)
    {
        var writeTime = File.GetLastWriteTimeUtc(path);
        if (!force && string.Equals(child.LoadedPath, path, StringComparison.Ordinal) && child.LoadedWriteTimeUtc == writeTime)
        {
            return null;
        }

        var result = await child.Client.CallToolAsync("load_assembly", new Dictionary<string, object?> { ["assemblyPath"] = path }, cancellationToken: cancellationToken);
        if (result.IsError != true)
        {
            child.LoadedPath = path;
            child.LoadedWriteTimeUtc = writeTime;
        }

        return result;
    }

    private async Task<OperationInvocationResult?> SyncConnectionAsync(ChildServer child, CancellationToken cancellationToken)
    {
        var active = connections.ActiveConnection;
        if (active is null || (child.Connection == active.Name && child.Production == active.IsProduction))
        {
            return null;
        }

        // The parent only keeps a production connection active after an explicit allowProduction, so passing the flag on repeats that acknowledgement.
        var result = await child.Client.CallToolAsync(
            "swap_connection",
            new Dictionary<string, object?> { ["connectionName"] = active.Name, ["allowProduction"] = active.IsProduction },
            cancellationToken: cancellationToken);
        if (result.IsError == true)
        {
            return ToResult(result);
        }

        child.Connection = active.Name;
        child.Production = active.IsProduction;
        return null;
    }

    private async Task<ChildServer> GetChildAsync(int major, CancellationToken cancellationToken)
    {
        if (_children.TryGetValue(major, out var existing))
        {
            if (!existing.Client.Completion.IsCompleted)
            {
                return existing;
            }

            await existing.Client.DisposeAsync();
            _children.Remove(major);
        }

        var command = configuration[$"CrossMajor:Ef{major}:Command"];
        var arguments = configuration.GetSection($"CrossMajor:Ef{major}:Arguments").Get<string[]>() ?? [];
        if (string.IsNullOrWhiteSpace(command))
        {
            (command, arguments) = ResolveChildCommand(major);
        }

        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = ChildCommand(major),
            Command = command,
            Arguments = arguments,
            EnvironmentVariables = BuildChildEnvironment(),
            ShutdownTimeout = TimeSpan.FromSeconds(5),
        });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);
        var expected = PackageVersionProvider.GetPackageVersion();
        if (expected is not null && !string.Equals(client.ServerInfo?.Version, expected, StringComparison.Ordinal))
        {
            var actual = client.ServerInfo?.Version;
            await client.DisposeAsync();
            throw new InvalidOperationException($"The EF Core {major} build is version {actual}, but this server is {expected}; both builds must be the same version.");
        }

        var child = new ChildServer(client);
        _children[major] = child;
        return child;
    }

    // The child shares this process's user secrets and environment; only values supplied in memory (the CLI's --config) need passing on.
    private Dictionary<string, string?> BuildChildEnvironment()
    {
        var environment = new Dictionary<string, string?>
        {
            ["DOTNETEFCOREMCP_CrossMajor__Enabled"] = "false",
            ["DOTNETEFCOREMCP_ToolOutput__Format"] = "json",
            ["DOTNETEFCOREMCP_UpdateCheck__Enabled"] = "false",
            ["DOTNETEFCOREMCP_Telemetry__Enabled"] = "false",
            ["DOTNETEFCOREMCP_TargetAssemblyPath"] = "",
            ["DOTNETEFCOREMCP_WorkspacePath"] = "",
            ["DOTNETEFCOREMCP_QueryExecution__CursorSigningKey"] = queryExecutionOptions.CursorSigningKey,
        };

        if (configuration is IConfigurationRoot root)
        {
            foreach (var provider in root.Providers.OfType<MemoryConfigurationProvider>())
            {
                foreach (var (key, value) in provider)
                {
                    if (value is not null && IsForwarded(key))
                    {
                        environment["DOTNETEFCOREMCP_" + key.Replace(":", "__", StringComparison.Ordinal)] = value;
                    }
                }
            }
        }

        return environment;
    }

    private static bool IsForwarded(string key) =>
        ForwardedSections.Any(section => key.StartsWith(section + ":", StringComparison.OrdinalIgnoreCase))
        && !key.Equals("QueryExecution:OutOfProcessHostPath", StringComparison.OrdinalIgnoreCase)
        && !key.StartsWith("AssemblyLoader:Targets", StringComparison.OrdinalIgnoreCase);

    private (string Command, string[] Arguments) ResolveChildCommand(int major)
    {
        var tools = Environment.GetEnvironmentVariable("DOTNET_TOOLS_PATH")
            ?? Path.Combine(Environment.GetEnvironmentVariable("DOTNET_CLI_HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "tools");
        var executable = Path.Combine(tools, OperatingSystem.IsWindows() ? ChildCommand(major) + ".exe" : ChildCommand(major));
        if (File.Exists(executable))
        {
            return (executable, ChildServeArguments);
        }

        var autoInstall = ShippedMajors.Contains(major) && (configuration.GetValue<bool?>(AutoInstallKey)
            ?? new InstallMethodDetector().Detect() is InstallMethod.Dnx or InstallMethod.Npm);
        var version = PackageVersionProvider.GetPackageVersion();
        if (!autoInstall || version is null)
        {
            throw new InvalidOperationException($"{ChildCommand(major)} is not installed (set {AutoInstallKey}=true to let the server fetch {ChildPackage(major)} {version} with dnx).");
        }

        var arguments = new List<string> { "dnx", $"{ChildPackage(major)}@{version}", "--yes" };
        if (Environment.GetEnvironmentVariable("DOTNET_EFCORE_MCP_NUGET_SOURCE") is { Length: > 0 } source)
        {
            arguments.AddRange(["--add-source", source]);
        }

        if (ChildServeArguments is { Length: > 0 } serve)
        {
            arguments.Add("--");
            arguments.AddRange(serve);
        }

        return ("dotnet", [.. arguments]);
    }

    private OperationInvocationResult ToResult(CallToolResult result)
    {
        var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(block => block.Text));
        if (result.IsError == true)
        {
            return OperationInvocationResult.VerbatimFailure(SensitiveTextRedactor.Redact(text) ?? "The matching EF Core server reported a failure.");
        }

        try
        {
            using var json = JsonDocument.Parse(text);
            return OperationInvocationResult.Success(formatter.Format(json.RootElement.Clone()));
        }
        catch (JsonException)
        {
            return OperationInvocationResult.Success(text);
        }
    }

    private static string? StringInput(IReadOnlyDictionary<string, JsonElement>? inputs, string key) =>
        inputs?.FirstOrDefault(pair => pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value is { ValueKind: JsonValueKind.String } value
            ? value.GetString()
            : null;

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        foreach (var child in _children.Values)
        {
            await child.Client.DisposeAsync();
        }

        _gate.Dispose();
    }

    private sealed class ChildServer(McpClient client)
    {
        public McpClient Client { get; } = client;

        public string? LoadedPath { get; set; }

        public DateTime LoadedWriteTimeUtc { get; set; }

        public string? Connection { get; set; }

        public bool Production { get; set; }
    }
}

/// <summary>An invocation filter cannot skip the operation, so the routing filter throws this after forwarding and
/// <see cref="CrossMajorResultFilter"/> swaps the mapped failure for the forwarded result.</summary>
internal sealed class CrossMajorRoutedException(OperationInvocationResult result) : OperationException("Routed to the matching EF Core build.")
{
    public OperationInvocationResult Result { get; } = result;
}

internal sealed class CrossMajorRoutingFilter(CrossMajorRouter router) : OperationInvocationFilter
{
    public override async ValueTask OnInvokingAsync(OperationInvocationFilterContext context)
    {
        if (await router.RouteAsync(context.Operation.Name, context.Inputs, context.CancellationToken) is { } result)
        {
            context.Items[typeof(CrossMajorRoutedException)] = result;
            throw new CrossMajorRoutedException(result);
        }
    }
}

/// <summary>Must be registered before <see cref="CrossMajorRoutingFilter"/>: the invoker only runs the "after" step of filters that completed their "before" step.</summary>
internal sealed class CrossMajorResultFilter : OperationInvocationFilter
{
    public override ValueTask<OperationInvocationResult> OnInvokedAsync(OperationInvocationFilterContext context, OperationInvocationResult result) =>
        new(context.Items.TryGetValue(typeof(CrossMajorRoutedException), out var routed) && routed is OperationInvocationResult forwarded ? forwarded : result);
}
