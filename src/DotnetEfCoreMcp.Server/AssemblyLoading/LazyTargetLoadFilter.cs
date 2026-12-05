using System.Text.Json;
using DotNetAgentSurface.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace DotnetEfCoreMcp.Server.AssemblyLoading;

/// <summary>On an MCP call that needs a target when none is loaded, loads one from the client's roots or the
/// server's working directory before the call runs. Registered ahead of <see cref="CrossMajorRoutingFilter"/> so a
/// target built for another EF Core major is forwarded in the same call.</summary>
internal sealed class LazyTargetLoadFilter(
    WorkspaceAutoLoader autoLoader,
    WorkspaceRoots roots,
    CrossMajorRouter router,
    IConfiguration configuration,
    ILogger<LazyTargetLoadFilter> logger,
    Func<string>? workingDirectory = null) : OperationInvocationFilter
{
    private static readonly TimeSpan RootsTimeout = TimeSpan.FromSeconds(5);

    private readonly Func<string> _workingDirectory = workingDirectory ?? Directory.GetCurrentDirectory;

    public override async ValueTask OnInvokingAsync(OperationInvocationFilterContext context)
    {
        if (context.Surface != AgentSurface.Mcp
            || !CrossMajorRouter.TargetOperations.Contains(context.Operation.Name)
            || !string.IsNullOrWhiteSpace(StringInput(context.Inputs, "targetName"))
            || TargetConfigured()
            || router.HasTarget(null))
        {
            return;
        }

        if (context.InvocationContext.Services?.GetService(typeof(McpServer)) is McpServer server)
        {
            try
            {
                await RefreshClientRootsAsync(server, context.CancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !context.CancellationToken.IsCancellationRequested)
            {
                logger.LogInformation(ex, "Could not read the client's workspace roots; searching the last known roots or the working directory.");
            }
        }

        try
        {
            await autoLoader.LoadIfNoTargetAsync(
                roots.Searchable(_workingDirectory()),
                StringInput(context.Inputs, "contextName"),
                context.CancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !context.CancellationToken.IsCancellationRequested)
        {
            logger.LogInformation(ex, "Could not load a target automatically for {Operation}; the call reports that none is loaded.", context.Operation.Name);
        }
    }

    // A configured target that failed to load must keep failing visibly rather than be swapped for a guess.
    private bool TargetConfigured() =>
        !string.IsNullOrWhiteSpace(configuration["TargetAssemblyPath"])
        || !string.IsNullOrWhiteSpace(configuration["WorkspacePath"])
        || configuration.GetSection("AssemblyLoader:Targets").GetChildren().Any();

    // Roots is deprecated from MCP spec 2026-07-28 (SEP-2577), but clients on earlier versions still send it; without
    // the capability this is skipped and the working directory is searched instead.
#pragma warning disable MCP9005
    private async Task RefreshClientRootsAsync(McpServer server, CancellationToken cancellationToken)
    {
        if (server.ClientCapabilities?.Roots is null)
        {
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RootsTimeout);
        var result = await server.RequestRootsAsync(new(), timeout.Token);
        roots.Client = result.Roots
            .Select(root => Uri.TryCreate(root.Uri, UriKind.Absolute, out var uri) && uri.IsFile ? uri.LocalPath : null)
            .OfType<string>()
            .ToArray();
    }
#pragma warning restore MCP9005

    private static string? StringInput(IReadOnlyDictionary<string, JsonElement>? inputs, string name)
    {
        if (inputs is null)
        {
            return null;
        }

        foreach (var (key, value) in inputs)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase) && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }
        }

        return null;
    }
}
