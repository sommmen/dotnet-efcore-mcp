using System.Diagnostics;
using DotnetEfCoreMcp.Server.DbContextDiscovery;
using Microsoft.Extensions.Logging;

namespace DotnetEfCoreMcp.Server.AssemblyLoading;

/// <summary>The directories lazy discovery may search: the MCP client's roots when it reported any, otherwise the
/// server's working directory, keeping only repository or solution roots so a call never walks a home or system
/// directory.</summary>
public sealed class WorkspaceRoots
{
    private const int MaxWorkspaces = 10;

    private volatile IReadOnlyList<string>? _client;

    /// <summary>The local directories from the client's last <c>roots/list</c> answer, or <see langword="null"/>
    /// when the client does not advertise roots.</summary>
    public IReadOnlyList<string>? Client
    {
        get => _client;
        set => _client = value;
    }

    public static bool LooksLikeWorkspaceRoot(string directory) =>
        Directory.Exists(directory)
        && (Path.Exists(Path.Combine(directory, ".git"))
            || Directory.EnumerateFiles(directory, "*.sln").Any()
            || Directory.EnumerateFiles(directory, "*.slnx").Any());

    public IReadOnlyList<string> Searchable(string workingDirectory) =>
        (Client is { Count: > 0 } roots ? roots : [workingDirectory])
            .Select(Path.GetFullPath)
            .Where(LooksLikeWorkspaceRoot)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxWorkspaces)
            .ToArray();
}

/// <summary>Picks and loads a target from a workspace without an explicit <c>load_assembly</c>: at startup for a
/// configured <c>WorkspacePath</c>, and over MCP on the first call that needs a target and finds none.</summary>
internal sealed class WorkspaceAutoLoader(
    AssemblyDiscoveryService discovery,
    AssemblyLoaderService loader,
    CrossMajorRouter router,
    ILogger<WorkspaceAutoLoader> logger)
{
    internal const int MaxCandidatesToLoad = 10;

    private static readonly TimeSpan TotalProbeBudget = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Loads the best candidate across <paramref name="workspaces"/> when no default target is loaded yet.
    /// Returns the loaded assembly path, or <see langword="null"/> when nothing was loaded.</summary>
    internal async Task<string?> LoadIfNoTargetAsync(IReadOnlyList<string> workspaces, string? contextName, CancellationToken cancellationToken)
    {
        if (workspaces.Count == 0)
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (router.HasTarget(null))
            {
                return null;
            }

            var candidates = new List<AssemblyCandidate>();
            foreach (var workspace in workspaces)
            {
                try
                {
                    candidates.AddRange(discovery.Discover(workspace));
                }
                catch (AssemblyDiscoveryException ex)
                {
                    logger.LogInformation("Could not discover target assemblies under workspace {WorkspacePath}: {Reason}", workspace, ex.Message);
                }
            }

            return await LoadFirstContextAssemblyAsync(candidates, string.Join(", ", workspaces), contextName, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Loads the best-ranked candidate that really contains a DbContext, preferring one that declares
    /// <paramref name="contextName"/>. Discovery's metadata heuristic only ranks, so each plausible candidate is
    /// loaded and scanned, and one that turns out to hold none is unloaded again rather than kept as the target.
    /// Candidates outside <c>AssemblyLoader:AllowedRoots</c> are never touched.</summary>
    internal async Task<string?> LoadFirstContextAssemblyAsync(IReadOnlyList<AssemblyCandidate> discovered, string workspace, string? contextName, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var plausible = discovered
            .Where(candidate => candidate.LikelyContainsDbContext && loader.IsAllowed(candidate.AssemblyPath))
            .ToArray();
        if (!string.IsNullOrWhiteSpace(contextName))
        {
            plausible = plausible
                .OrderByDescending(candidate => AssemblyDiscoveryService.DeclaresType(candidate.AssemblyPath, contextName))
                .ToArray();
        }

        foreach (var candidate in plausible.Take(MaxCandidatesToLoad))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(started) > TotalProbeBudget)
            {
                logger.LogInformation("Stopped probing candidates under workspace {WorkspacePath}: the {Budget} time budget was spent.", workspace, TotalProbeBudget);
                break;
            }

            var (outcome, candidateMajor) = await router.TryRegisterCandidateAsync(candidate.AssemblyPath, cancellationToken);
            if (outcome == CrossMajorRouter.CandidateOutcome.NoDbContext)
            {
                logger.LogInformation("Skipped candidate {AssemblyPath}: the EF Core {Major} build found no DbContext in it.", candidate.AssemblyPath, candidateMajor);
                continue;
            }

            if (outcome == CrossMajorRouter.CandidateOutcome.TargetAlreadyLoaded)
            {
                return null;
            }

            if (outcome == CrossMajorRouter.CandidateOutcome.Registered)
            {
                logger.LogInformation(
                    "Automatically selected target assembly {AssemblyPath} from workspace {WorkspacePath}; it was compiled against EF Core {Major}, so tool calls for it go to the matching build of this server.",
                    candidate.AssemblyPath, workspace, candidateMajor);
                return candidate.AssemblyPath;
            }

            try
            {
                if (loader.LoadIfNoDefault(candidate.AssemblyPath) is not { } handle)
                {
                    return null;
                }

                try
                {
                    if (DbContextScanner.FindDbContextTypes(handle.Assembly).Descriptors.Count > 0)
                    {
                        logger.LogInformation("Automatically selected target assembly {AssemblyPath} from workspace {WorkspacePath}.", candidate.AssemblyPath, workspace);
                        return candidate.AssemblyPath;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogInformation("Skipped candidate {AssemblyPath}: scanning it for a DbContext failed. {Reason}", candidate.AssemblyPath, ex.Message);
                }

                // A concurrent load_assembly or select_target may have replaced the default meanwhile; only drop our own load.
                loader.UnloadIf(handle);
            }
            catch (AssemblyLoadFailedException ex)
            {
                logger.LogInformation("Skipped candidate {AssemblyPath}: it could not be loaded. {Reason}", candidate.AssemblyPath, ex.Message);
            }
        }

        return null;
    }
}
