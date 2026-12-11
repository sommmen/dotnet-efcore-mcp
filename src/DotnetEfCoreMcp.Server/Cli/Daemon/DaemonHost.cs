using System.IO.Pipes;

namespace DotnetEfCoreMcp.Server.Cli.Daemon;

/// <summary>The long-lived process behind <c>cli daemon start</c>. Connections are accepted concurrently so <c>status</c> and
/// <c>stop</c> answer while a call runs, but calls run one at a time through the same <see cref="EfCoreSurface"/> pipeline as a
/// plain call. It exits when idle or told to stop.</summary>
internal static class DaemonHost
{
    private static readonly TimeSpan RequestReadTimeout = TimeSpan.FromSeconds(10);

    internal static async Task<int> RunAsync(string? stateRoot, CliDaemonSettings settings, bool spawned, CancellationToken cancellationToken)
    {
        var pipeName = DaemonProtocol.PipeName(stateRoot);
        NamedPipeServerStream listener;
        try
        {
            DaemonProtocol.RemoveStaleSocket(pipeName);
            listener = DaemonProtocol.CreateServer(pipeName, first: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (spawned)
            {
                return 0;
            }

            Console.Error.WriteLine($"The daemon pipe could not be created, another daemon may already be running: {ex.Message}");
            return 1;
        }

        await using var warm = new DaemonWarmState();
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var runLock = new SemaphoreSlim(1, 1);
        var state = new ServerState();
        var handlers = new List<Task>();
        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                using (var idle = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token))
                {
                    var remaining = state.LastActivity + settings.IdleTimeout - DateTime.UtcNow;
                    if (Volatile.Read(ref state.Running) == 0 && remaining <= TimeSpan.Zero)
                    {
                        return 0;
                    }

                    idle.CancelAfter(Volatile.Read(ref state.Running) == 0 ? remaining : settings.IdleTimeout);
                    try
                    {
                        await listener.WaitForConnectionAsync(idle.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (idle.IsCancellationRequested && !shutdown.IsCancellationRequested)
                    {
                        continue;
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (IOException)
                    {
                        listener.Dispose();
                        listener = DaemonProtocol.CreateServer(pipeName, first: false);
                        continue;
                    }
                }

                // The next instance exists before this connection is served, so the pipe never disappears between requests.
                var connection = listener;
                listener = DaemonProtocol.CreateServer(pipeName, first: false);
                handlers.RemoveAll(static task => task.IsCompleted);
                handlers.Add(HandleAsync(connection, warm, runLock, state, stateRoot, shutdown));
            }
        }
        finally
        {
            listener.Dispose();
            await Task.WhenAll(handlers).ConfigureAwait(false);
        }

        return 0;
    }

    private static async Task HandleAsync(NamedPipeServerStream connection, DaemonWarmState warm, SemaphoreSlim runLock, ServerState state, string? stateRoot, CancellationTokenSource shutdown)
    {
        try
        {
            await using (connection.ConfigureAwait(false))
            {
                DaemonRequest request;
                using (var read = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token))
                {
                    read.CancelAfter(RequestReadTimeout);
                    request = await DaemonProtocol.ReadAsync<DaemonRequest>(connection, read.Token).ConfigureAwait(false);
                }

                var pid = Environment.ProcessId;
                var identity = DaemonProtocol.Identity;
                switch (request.Kind)
                {
                    case DaemonProtocol.StatusKind:
                        await DaemonProtocol.WriteAsync(connection, new DaemonResponse(DaemonProtocol.Version, identity, pid, warm.Reloads), shutdown.Token).ConfigureAwait(false);
                        break;
                    case DaemonProtocol.StopKind:
                        await DaemonProtocol.WriteAsync(connection, new DaemonResponse(DaemonProtocol.Version, identity, pid, warm.Reloads), shutdown.Token).ConfigureAwait(false);
                        await shutdown.CancelAsync().ConfigureAwait(false);
                        break;
                    case DaemonProtocol.RunKind:
                        await ServeRunAsync(connection, request, warm, runLock, state, stateRoot, shutdown.Token).ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (Exception)
        {
            // One bad request must never fault the handler task or take the daemon down.
        }
    }

    private static async Task ServeRunAsync(NamedPipeServerStream connection, DaemonRequest request, DaemonWarmState warm, SemaphoreSlim runLock, ServerState state, string? stateRoot, CancellationToken shutdown)
    {
        var pid = Environment.ProcessId;
        var identity = DaemonProtocol.Identity;
        if (request.Protocol != DaemonProtocol.Version || !string.Equals(request.Identity, identity, StringComparison.Ordinal))
        {
            await DaemonProtocol.WriteAsync(connection, new DaemonResponse(DaemonProtocol.Version, identity, pid, ExitCode: DaemonProtocol.NotExecuted), shutdown).ConfigureAwait(false);
            return;
        }

        Interlocked.Increment(ref state.Running);
        await runLock.WaitAsync(shutdown).ConfigureAwait(false);
        try
        {
            using var clientGone = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            await DaemonProtocol.WriteAsync(connection, new DaemonResponse(DaemonProtocol.Version, identity, pid), shutdown).ConfigureAwait(false);

            // The client sends nothing after its request, so a finished read means it disconnected (Ctrl+C or killed).
            var watcher = WatchDisconnectAsync(connection, clientGone);
            DaemonResponse response;
            try
            {
                response = await RunRequestAsync(request, warm, stateRoot, clientGone.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                response = new DaemonResponse(DaemonProtocol.Version, identity, pid, warm.Reloads, ExitCode: 1, Error: $"The daemon failed to run the call: {ex.Message}\n");
            }
            finally
            {
                state.LastActivity = DateTime.UtcNow;
            }

            var delivered = !clientGone.IsCancellationRequested;
            if (delivered)
            {
                await DaemonProtocol.WriteAsync(connection, response, shutdown).ConfigureAwait(false);
            }

            await clientGone.CancelAsync().ConfigureAwait(false);
            await watcher.ConfigureAwait(false);
        }
        finally
        {
            runLock.Release();
            Interlocked.Decrement(ref state.Running);
        }
    }

    private static async Task WatchDisconnectAsync(NamedPipeServerStream connection, CancellationTokenSource clientGone)
    {
        try
        {
            var buffer = new byte[1];
            if (await connection.ReadAsync(buffer, clientGone.Token).ConfigureAwait(false) == 0)
            {
                await clientGone.CancelAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            await clientGone.CancelAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task<DaemonResponse> RunRequestAsync(DaemonRequest request, DaemonWarmState warm, string? stateRoot, CancellationToken cancellationToken)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var previousDirectory = Directory.GetCurrentDirectory();
        int exitCode;
        try
        {
            if (!string.IsNullOrEmpty(request.WorkingDirectory) && Directory.Exists(request.WorkingDirectory))
            {
                Directory.SetCurrentDirectory(request.WorkingDirectory);
            }

            await warm.BeginRequestAsync(cancellationToken).ConfigureAwait(false);
            using (warm.Enter())
            {
                exitCode = await EfCoreSurface.RunAsync(
                    request.Arguments ?? [],
                    new EfCoreSurfaceOptions
                    {
                        Output = output,
                        Error = error,
                        Input = new StringReader(request.Input ?? string.Empty),
                        SessionStateDirectory = stateRoot,
                        HandleCancelKeyPress = false,
                        TerminateOutputWithNewline = request.Interactive ? true : null,
                    },
                    cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            warm.EndRequest();
            Directory.SetCurrentDirectory(previousDirectory);
        }

        return new DaemonResponse(DaemonProtocol.Version, DaemonProtocol.Identity, Environment.ProcessId, warm.Reloads, exitCode, output.ToString(), error.ToString());
    }

    private sealed class ServerState
    {
        internal int Running;

        internal DateTime LastActivity = DateTime.UtcNow;
    }
}
