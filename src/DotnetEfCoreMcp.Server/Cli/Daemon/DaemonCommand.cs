using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using DotNetAgentSurface.CommandLine;

namespace DotnetEfCoreMcp.Server.Cli.Daemon;

/// <summary>Client side of the daemon: the <c>cli daemon start|stop|status</c> verb and the thin-client path that sends one
/// <c>cli</c> call to the daemon (<c>--daemon</c> or <c>Cli:Daemon=auto</c>).</summary>
internal static class DaemonCommand
{
    internal const string Verb = "daemon";
    internal const string Flag = "--daemon";
    internal const string StateDirectoryVariable = "DOTNETEFCOREMCP_SESSION_STATE_DIR";
    private const string RunVerb = "run";
    private const string DetachedFlag = "--detached";
    private const string SessionVariable = "DOTNET_EFCORE_MCP_SESSION";
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(15);

    private const string Usage = "Usage: daemon <start|stop|status>\n  start    Start the background daemon, or replace one from a different package version.\n  stop     Stop the daemon.\n  status   Show whether the daemon is running; never starts it.\n\nCli:Daemon=auto (or --daemon on one call) sends a cli call to the daemon; Cli:DaemonIdleMinutes sets its idle exit (default 15).";

    /// <summary>Returns the exit code when the call is a daemon verb or goes through the daemon, or <see langword="null"/> when it runs in-process.</summary>
    internal static async Task<int?> TryRunAsync(string[] args, IReadOnlyDictionary<string, string> overrides, EfCoreSurfaceOptions options, CancellationToken cancellationToken)
    {
        if (DaemonWarmState.Current is not null)
        {
            return null;
        }

        var error = options.Error ?? Console.Error;
        var flagSeen = args.Skip(1).Any(static arg => arg == Flag);
        if (!CliDaemonSettings.TryRead(overrides, out var settings, out var settingsError))
        {
            error.WriteLine(settingsError);
            return 2;
        }

        var cliArgs = args.Skip(1).Where(static arg => arg != Flag).ToArray();
        var start = OperationCommandLineAdapter.FindCommandStart(cliArgs, EfCoreSurface.CliGlobalOptions);
        var stateRoot = options.SessionStateDirectory ?? Environment.GetEnvironmentVariable(StateDirectoryVariable);
        if (!string.IsNullOrWhiteSpace(stateRoot))
        {
            stateRoot = Path.GetFullPath(stateRoot);
        }

        if (start < cliArgs.Length && cliArgs[start] == Verb)
        {
            return await RunVerbAsync(cliArgs.Skip(start + 1).ToArray(), settings, stateRoot, options, cancellationToken).ConfigureAwait(false);
        }

        if (!flagSeen && !settings.Auto)
        {
            return null;
        }

        if (overrides.Keys.FirstOrDefault(CliDaemonSettings.IsSecretBearing) is { } secretKey)
        {
            error.WriteLine($"--config {secretKey} cannot be sent to the daemon, because requests never carry connection strings or other secrets. Configure it in user secrets or a DOTNETEFCOREMCP_ environment variable before starting the daemon, or run without --daemon.");
            return 2;
        }

        var forwardedConfig = overrides
            .Where(static pair => !pair.Key.StartsWith("Cli:Daemon", StringComparison.OrdinalIgnoreCase))
            .SelectMany(static pair => new[] { "--config", $"{pair.Key}={pair.Value}" });
        var session = Array.Exists(cliArgs, static arg => arg == "--session" || arg.StartsWith("--session=", StringComparison.Ordinal)) || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SessionVariable))
            ? []
            : new[] { "--session", Environment.GetEnvironmentVariable(SessionVariable)! };
        return await RunThroughDaemonAsync([args[0], .. forwardedConfig, .. session, .. cliArgs], settings, stateRoot, options, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> RunVerbAsync(string[] verbArgs, CliDaemonSettings settings, string? stateRoot, EfCoreSurfaceOptions options, CancellationToken cancellationToken)
    {
        var output = options.Output ?? Console.Out;
        var error = options.Error ?? Console.Error;
        var pipeName = DaemonProtocol.PipeName(stateRoot);
        switch (verbArgs)
        {
            case [RunVerb] or [RunVerb, DetachedFlag]:
            {
                var detached = verbArgs.Length == 2;
                if (detached)
                {
                    Console.SetOut(TextWriter.Null);
                    Console.SetError(TextWriter.Null);
                }

                return await DaemonHost.RunAsync(stateRoot, settings, detached, cancellationToken).ConfigureAwait(false);
            }

            case ["status"]:
            {
                var status = await QueryAsync(pipeName, DaemonProtocol.StatusKind, ProbeTimeout, cancellationToken).ConfigureAwait(false);
                output.WriteLine(status is null
                    ? "daemon: stopped\nnext: cli daemon start"
                    : $"daemon: running\npid: {status.ProcessId}\nidentity: {status.Identity}\nreloads: {status.Reloads}\nnext: cli daemon stop");
                return 0;
            }

            case ["start"]:
            {
                var (status, started) = await EnsureRunningAsync(pipeName, settings, stateRoot, cancellationToken).ConfigureAwait(false);
                if (status is null)
                {
                    error.WriteLine("The daemon did not start. Run it in the foreground with 'cli daemon run' to see why.");
                    return 1;
                }

                output.WriteLine($"daemon: {(started ? "started" : "already running")}\npid: {status.ProcessId}\nnext: cli daemon status");
                return 0;
            }

            case ["stop"]:
            {
                var stopped = await StopAsync(pipeName, cancellationToken).ConfigureAwait(false);
                output.WriteLine(stopped is null ? "daemon: not running" : $"daemon: stopped\npid: {stopped.ProcessId}");
                return 0;
            }

            case ["--help" or "-h"]:
                output.WriteLine(Usage);
                return 0;
            default:
                error.WriteLine($"Unknown daemon command '{string.Join(' ', verbArgs)}'.\n\n{Usage}");
                return 2;
        }
    }

    private static async Task<int> RunThroughDaemonAsync(string[] forwarded, CliDaemonSettings settings, string? stateRoot, EfCoreSurfaceOptions options, CancellationToken cancellationToken)
    {
        var pipeName = DaemonProtocol.PipeName(stateRoot);
        var input = forwarded.Contains("-") ? (options.Input ?? Console.In).ReadToEnd() : null;
        var request = new DaemonRequest(
            DaemonProtocol.Version,
            DaemonProtocol.RunKind,
            DaemonProtocol.Identity,
            forwarded,
            Directory.GetCurrentDirectory(),
            input,
            options.Output is null && !Console.IsOutputRedirected);

        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ConsoleCancelEventHandler? onCancel = null;
        if (options.HandleCancelKeyPress)
        {
            onCancel = (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                cancellation.Cancel();
            };
            Console.CancelKeyPress += onCancel;
        }

        try
        {
            return await SendAsync(request, pipeName, settings, stateRoot, options, cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Emit(options.Error, redirected: Console.IsErrorRedirected, error: true, "Operation was cancelled.\n");
            return 130;
        }
        finally
        {
            if (onCancel is not null)
            {
                Console.CancelKeyPress -= onCancel;
            }

            cancellation.Dispose();
        }
    }

    private static async Task<int> SendAsync(DaemonRequest request, string pipeName, CliDaemonSettings settings, string? stateRoot, EfCoreSurfaceOptions options, CancellationToken cancellationToken)
    {
        var spawned = false;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var connection = await ConnectAsync(pipeName, spawned ? StartupTimeout : ProbeTimeout, cancellationToken).ConfigureAwait(false);
            if (connection is null)
            {
                if (spawned || !Spawn(settings, stateRoot))
                {
                    break;
                }

                spawned = true;
                continue;
            }

            await using (connection.ConfigureAwait(false))
            {
                DaemonResponse accepted;
                try
                {
                    await DaemonProtocol.WriteAsync(connection, request, cancellationToken).ConfigureAwait(false);
                    accepted = await DaemonProtocol.ReadAsync<DaemonResponse>(connection, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or ObjectDisposedException)
                {
                    // Nothing was acknowledged, so the request cannot have run: the daemon is gone or dying, replace it.
                    if (!spawned && Spawn(settings, stateRoot))
                    {
                        spawned = true;
                    }

                    continue;
                }

                if (accepted.ExitCode == DaemonProtocol.NotExecuted)
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                    await StopAsync(pipeName, cancellationToken).ConfigureAwait(false);
                    if (!Spawn(settings, stateRoot))
                    {
                        break;
                    }

                    spawned = true;
                    continue;
                }

                DaemonResponse result;
                try
                {
                    result = await DaemonProtocol.ReadAsync<DaemonResponse>(connection, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or ObjectDisposedException)
                {
                    Emit(options.Error, Console.IsErrorRedirected, error: true, "The daemon connection was lost after the request was accepted, so the operation may or may not have run. Check its effect before repeating it.\n");
                    return 1;
                }

                Emit(options.Output, Console.IsOutputRedirected, error: false, result.Output);
                Emit(options.Error, Console.IsErrorRedirected, error: true, result.Error);
                return result.ExitCode;
            }
        }

        Emit(options.Error, Console.IsErrorRedirected, error: true, "Could not reach or start the daemon. Run the call without --daemon, or start it in the foreground with 'cli daemon run' to see why.\n");
        return 1;
    }

    private static async Task<(DaemonResponse? Status, bool Started)> EnsureRunningAsync(string pipeName, CliDaemonSettings settings, string? stateRoot, CancellationToken cancellationToken)
    {
        var status = await QueryAsync(pipeName, DaemonProtocol.StatusKind, ProbeTimeout, cancellationToken).ConfigureAwait(false);
        if (status is not null && string.Equals(status.Identity, DaemonProtocol.Identity, StringComparison.Ordinal))
        {
            return (status, false);
        }

        if (status is not null)
        {
            await StopAsync(pipeName, cancellationToken).ConfigureAwait(false);
        }

        if (!Spawn(settings, stateRoot))
        {
            return (null, false);
        }

        return (await QueryAsync(pipeName, DaemonProtocol.StatusKind, StartupTimeout, cancellationToken).ConfigureAwait(false), true);
    }

    private static async Task<DaemonResponse?> StopAsync(string pipeName, CancellationToken cancellationToken)
    {
        var response = await QueryAsync(pipeName, DaemonProtocol.StopKind, ProbeTimeout, cancellationToken).ConfigureAwait(false);
        if (response is null)
        {
            return null;
        }

        var deadline = DateTime.UtcNow + StopTimeout;
        while (DateTime.UtcNow < deadline)
        {
            var probe = await ConnectAsync(pipeName, TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
            if (probe is null)
            {
                break;
            }

            await probe.DisposeAsync().ConfigureAwait(false);
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        return response;
    }

    private static async Task<DaemonResponse?> QueryAsync(string pipeName, string kind, TimeSpan connectTimeout, CancellationToken cancellationToken)
    {
        var connection = await ConnectAsync(pipeName, connectTimeout, cancellationToken).ConfigureAwait(false);
        if (connection is null)
        {
            return null;
        }

        await using (connection.ConfigureAwait(false))
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                await DaemonProtocol.WriteAsync(connection, new DaemonRequest(DaemonProtocol.Version, kind, DaemonProtocol.Identity), timeout.Token).ConfigureAwait(false);
                return await DaemonProtocol.ReadAsync<DaemonResponse>(connection, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or ObjectDisposedException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                return null;
            }
        }
    }

    private static async Task<NamedPipeClientStream?> ConnectAsync(string pipeName, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var client = DaemonProtocol.CreateClient(pipeName);
        try
        {
            await client.ConnectAsync(timeout, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }

    private static bool Spawn(CliDaemonSettings settings, string? stateRoot)
    {
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(processPath))
        {
            return false;
        }

        var startInfo = new ProcessStartInfo(processPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetTempPath(),
        };
        if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.ArgumentList.Add(typeof(DaemonCommand).Assembly.Location);
        }

        startInfo.ArgumentList.Add(EfCoreSurface.CliVerb);
        if (settings.IdleMinutesText is { } idle)
        {
            startInfo.ArgumentList.Add("--config");
            startInfo.ArgumentList.Add($"{CliDaemonSettings.IdleKey}={idle}");
        }

        startInfo.ArgumentList.Add(Verb);
        startInfo.ArgumentList.Add(RunVerb);
        startInfo.ArgumentList.Add(DetachedFlag);
        if (stateRoot is not null)
        {
            startInfo.Environment[StateDirectoryVariable] = stateRoot;
        }

        using var detached = NativeHandles.WithoutInheritableStandardHandles();
        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            // The daemon outlives this process, so it must not hold the caller's stdout open: a tool reading until EOF would hang.
            process.StandardInput.Close();
            process.StandardOutput.Close();
            process.StandardError.Close();
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private static void Emit(TextWriter? configured, bool redirected, bool error, string text)
    {
        if (text.Length == 0)
        {
            return;
        }

        if (configured is not null)
        {
            configured.Write(text);
            configured.Flush();
            return;
        }

        if (!redirected)
        {
            var console = error ? Console.Error : Console.Out;
            console.Write(text);
            console.Flush();
            return;
        }

        using var stream = error ? Console.OpenStandardError() : Console.OpenStandardOutput();
        stream.Write(new UTF8Encoding(false).GetBytes(text));
        stream.Flush();
    }
}
