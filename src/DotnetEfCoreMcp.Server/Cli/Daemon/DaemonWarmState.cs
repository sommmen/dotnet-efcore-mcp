using DotnetEfCoreMcp.Server.AssemblyLoading;
using DotnetEfCoreMcp.Server.Querying;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DotnetEfCoreMcp.Server.Cli.Daemon;

/// <summary>Services the daemon keeps across requests and lends to each per-request host. They are registered as
/// instances, which the container never disposes; each request still gets its own loader so one session's targets
/// cannot leak into another.</summary>
internal sealed class DaemonWarmState : IAsyncDisposable
{
    private static readonly AsyncLocal<DaemonWarmState?> CurrentState = new();
    private readonly Dictionary<string, FileSignature> _signatures = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly List<AssemblyLoaderService> _loaders = [];
    private readonly Dictionary<string, (QueryHostPool Pool, QueryExecutionOptions Options)> _pools = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly Dictionary<string, long> _lastUsed = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private long _useCounter;
    private int _reloads;

    private const int MaxPools = 4;

    internal static DaemonWarmState? Current => CurrentState.Value;

    internal int Reloads => Volatile.Read(ref _reloads);

    internal bool ServedRun { get; set; }

    internal IDisposable Enter()
    {
        var previous = CurrentState.Value;
        CurrentState.Value = this;
        return new Scope(() => CurrentState.Value = previous);
    }

    internal static bool UsesPool(IConfiguration configuration) =>
        configuration["QueryExecution:Mode"] is null or "" || configuration["QueryExecution:Mode"] is { } mode
        && (mode.Equals("Auto", StringComparison.OrdinalIgnoreCase) || mode.Equals("Pooled", StringComparison.OrdinalIgnoreCase));

    internal void Configure(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<AssemblyLoaderService>(provider =>
        {
            var loader = new AssemblyLoaderService(provider.GetRequiredService<AssemblyLoaderOptions>());
            loader.AssemblyLoaded += OnLoaded;
            lock (_loaders) _loaders.Add(loader);
            return loader;
        });

        if (!UsesPool(configuration))
        {
            return;
        }

        var options = configuration.GetSection("QueryExecution").Get<QueryExecutionOptions>() ?? new QueryExecutionOptions();
        if (string.IsNullOrWhiteSpace(options.OutOfProcessHostPath))
        {
            options = options with { OutOfProcessHostPath = QueryHostLocator.TryGetBundledHostPath() };
        }

        var shared = options with { CursorSigningKey = "", Mode = QueryExecutionMode.Pooled };
        // Workers inherit the daemon's working directory when spawned, so each caller directory gets its own pool.
        var directory = Directory.GetCurrentDirectory();
        if (!_pools.TryGetValue(directory, out var entry) || shared != entry.Options)
        {
            if (entry.Pool is not null)
            {
                entry.Pool.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            var created = new QueryHostPool(shared, new OutOfProcessRoslynQueryExecutor(shared), NullLogger<QueryHostPool>.Instance);
            created.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
            _pools[directory] = entry = (created, shared);
        }

        _lastUsed[directory] = ++_useCounter;
        EvictStalePools(directory);

        var pool = entry.Pool;
        services.AddSingleton(pool);
        services.AddSingleton(provider => new PooledOutOfProcessRoslynQueryExecutor(pool, provider.GetRequiredService<QueryExecutionOptions>() with { Mode = QueryExecutionMode.Pooled }));
    }

    internal async Task BeginRequestAsync(CancellationToken token)
    {
        foreach (var (path, previous) in _signatures.ToArray())
        {
            if (FileSignature.Read(path) != previous)
            {
                await RetireAsync(path, token).ConfigureAwait(false);
            }
        }
    }

    internal void EndRequest()
    {
        lock (_loaders)
        {
            foreach (var loader in _loaders)
            {
                foreach (var target in loader.ListTargets())
                {
                    target.Handle.Unload();
                }
            }

            _loaders.Clear();
        }
    }

    public async ValueTask DisposeAsync()
    {
        EndRequest();
        foreach (var (pool, _) in _pools.Values)
        {
            await pool.DisposeAsync().ConfigureAwait(false);
        }

        _pools.Clear();
        _lastUsed.Clear();
    }

    private void EvictStalePools(string keep)
    {
        var others = _pools.Keys.Where(key => !_pools.Comparer.Equals(key, keep)).ToArray();
        foreach (var directory in others.Where(key => !Directory.Exists(key)))
        {
            EvictPool(directory);
        }

        while (_pools.Count > MaxPools)
        {
            var oldest = _pools.Keys.Where(key => !_pools.Comparer.Equals(key, keep))
                .OrderBy(key => _lastUsed.GetValueOrDefault(key))
                .First();
            EvictPool(oldest);
        }
    }

    private void EvictPool(string directory)
    {
        if (_pools.Remove(directory, out var evicted))
        {
            evicted.Pool.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        _lastUsed.Remove(directory);
    }

    private void OnLoaded(AssemblyLoadedEventArgs args)
    {
        var path = args.Handle.AssemblyPath;
        var current = FileSignature.Read(path);
        if (_signatures.TryGetValue(path, out var previous) && previous != current)
        {
            RetireAsync(path, CancellationToken.None).GetAwaiter().GetResult();
        }

        _signatures[path] = current;
    }

    private async Task RetireAsync(string path, CancellationToken token)
    {
        Interlocked.Increment(ref _reloads);
        _signatures.Remove(path);
        foreach (var (pool, _) in _pools.Values.ToArray())
        {
            await pool.RetireTargetAsync(path, token).ConfigureAwait(false);
        }
    }

    private sealed record FileSignature(bool Exists, long Length, DateTime WriteTimeUtc)
    {
        internal static FileSignature Read(string path)
        {
            var info = new FileInfo(path);
            return info.Exists ? new FileSignature(true, info.Length, info.LastWriteTimeUtc) : new FileSignature(false, 0, default);
        }
    }

    private sealed class Scope(Action end) : IDisposable
    {
        public void Dispose() => end();
    }
}
