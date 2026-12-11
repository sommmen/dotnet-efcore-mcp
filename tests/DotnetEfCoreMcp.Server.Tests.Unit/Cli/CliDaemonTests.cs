using System.Diagnostics;
using DotnetEfCoreMcp.Server.Cli;
using DotnetEfCoreMcp.Server.Cli.Daemon;
using DotnetEfCoreMcp.Server.Tests.Unit.TestSupport;

namespace DotnetEfCoreMcp.Server.Tests.Unit.Cli;

public sealed class CliDaemonInProcessTests
{
    private static async Task<CliResult> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await EfCoreSurface.RunAsync(
            ["cli", .. args],
            new EfCoreSurfaceOptions
            {
                Output = output,
                Error = error,
                Input = TextReader.Null,
                SessionStateDirectory = Path.Combine(AppContext.BaseDirectory, "TestData", "daemon-" + Guid.NewGuid().ToString("N")),
                HandleCancelKeyPress = false,
            },
            TestContext.Current.CancellationToken);
        return new CliResult(exitCode, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task Status_DoesNotStartTheDaemon()
    {
        var result = await RunAsync("daemon", "status");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("stopped", result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(string.Empty, result.Error);
    }

    [Fact]
    public async Task UnknownDaemonCommand_IsAUsageError()
    {
        var result = await RunAsync("daemon", "restart");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Usage: daemon", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnsupportedMode_ExitsWithTwoBeforeAnythingStarts()
    {
        var result = await RunAsync("--config", "Cli:Daemon=sometimes", "list-contexts");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Cli:Daemon", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("soon")]
    [InlineData("1e-9")]
    public async Task UnsupportedIdleMinutes_ExitsWithTwo(string value)
    {
        var result = await RunAsync("--config", "Cli:DaemonIdleMinutes=" + value, "daemon", "status");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Cli:DaemonIdleMinutes", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Connections:Prod:ConnectionString=Server=invented;Password=invented")]
    [InlineData("QueryExecution:CursorSigningKey=invented")]
    public async Task SecretBearingConfig_IsRejectedBeforeItIsSent(string pair)
    {
        var result = await RunAsync("--daemon", "--config", pair, "list-contexts");

        Assert.Equal(2, result.ExitCode);
        Assert.Equal(string.Empty, result.Output);
        Assert.Contains("cannot be sent to the daemon", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("invented", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void PipeName_FollowsTheUserAndTheStateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "daemon-root-a");
        var name = DaemonProtocol.PipeName(root, "host\\alice");

        Assert.Equal(name, DaemonProtocol.PipeName(root, "host\\alice"));
        Assert.NotEqual(name, DaemonProtocol.PipeName(root, "host\\bob"));
        Assert.NotEqual(name, DaemonProtocol.PipeName(Path.Combine(Path.GetTempPath(), "daemon-root-b"), "host\\alice"));
        Assert.StartsWith("efcoremcp-", name, StringComparison.Ordinal);
        Assert.DoesNotContain("alice", name, StringComparison.Ordinal);
        Assert.DoesNotContain("daemon-root", name, StringComparison.Ordinal);
    }
}

/// <summary>Runs the built server as real processes, the way an agent's shell tool would, so the daemon, the pipe and the
/// detached spawn are the real thing. Every test owns its state directory and stops the daemon it started.</summary>
[Collection(ApplicationFactoryEnvironmentCollection.Name)]
public sealed class CliDaemonProcessTests : IDisposable
{
    private readonly CliTestHost _host = new();
    private readonly string _stateRoot = Path.Combine(AppContext.BaseDirectory, "TestData", "daemon-proc-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string> _environment = new();
    private readonly string[] _query =
    [
        "run-query", "--assembly", FixturePaths.SampleAppDllPath, "--connection", CliTestHost.ConnectionName,
        "--context-name", "SampleAppDbContext", "--query", "Customers.OrderBy(c => c.Id).Select(c => c.Name)", "--config", "ToolOutput:Format=json",
    ];

    public CliDaemonProcessTests()
    {
        Directory.CreateDirectory(_stateRoot);
        var prefix = "DOTNETEFCOREMCP_Connections__" + CliTestHost.ConnectionName + "__";
        _environment[prefix + "ConnectionString"] = _host.Database.ConnectionString;
        _environment[prefix + "Provider"] = "Sqlite";
        _environment[prefix + "Environment"] = "Development";
        _environment[prefix + "AccessPolicy__AllowContexts__0"] = "SampleApp.SampleAppDbContext";
        _environment["DOTNETEFCOREMCP_QueryExecution__OutOfProcessHostPath"] = FixturePaths.QueryHostDllPath;
    }

    public void Dispose()
    {
        try
        {
            RunAsync(["daemon", "stop"]).GetAwaiter().GetResult();
        }
        finally
        {
            _host.Dispose();
            try
            {
                if (Directory.Exists(_stateRoot))
                {
                    Directory.Delete(_stateRoot, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task PlainCall_StartsNoDaemon()
    {
        var plain = await RunAsync(["list-contexts", "--assembly", FixturePaths.SampleAppDllPath]);
        var status = await RunAsync(["daemon", "status"]);

        Assert.Equal(0, plain.ExitCode);
        Assert.Contains("stopped", status.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Lifecycle_StartStatusStopAndIdempotence()
    {
        var first = await RunAsync(["daemon", "start"]);
        var again = await RunAsync(["daemon", "start"]);
        var running = await RunAsync(["daemon", "status"]);
        var stop = await RunAsync(["daemon", "stop"]);
        var stopped = await RunAsync(["daemon", "status"]);
        var stopAgain = await RunAsync(["daemon", "stop"]);

        Assert.Contains("daemon: started", first.Stdout, StringComparison.Ordinal);
        Assert.Contains("already running", again.Stdout, StringComparison.Ordinal);
        Assert.Contains("daemon: running", running.Stdout, StringComparison.Ordinal);
        Assert.Contains("daemon: stopped", stop.Stdout, StringComparison.Ordinal);
        Assert.Contains("daemon: stopped", stopped.Stdout, StringComparison.Ordinal);
        Assert.Contains("not running", stopAgain.Stdout, StringComparison.Ordinal);
        Assert.All(new[] { first, again, running, stop, stopped, stopAgain }, result => Assert.Equal(0, result.ExitCode));
    }

    [Fact]
    public async Task DaemonFlag_StartsTheDaemonAndMatchesThePlainOutputByteForByte()
    {
        var plain = await RunAsync(_query);
        var viaFlag = await RunAsync(["--daemon", .. _query]);
        var viaTrailingFlag = await RunAsync([.. _query, "--daemon"]);
        var viaConfig = await RunAsync(["--config", "Cli:Daemon=auto", .. _query]);
        var status = await RunAsync(["daemon", "status"]);

        Assert.Equal(0, plain.ExitCode);
        Assert.Equal(plain.Stdout, viaFlag.Stdout);
        Assert.Equal(plain.Stdout, viaTrailingFlag.Stdout);
        Assert.Equal(plain.Stdout, viaConfig.Stdout);
        Assert.All(new[] { viaFlag, viaTrailingFlag, viaConfig }, result => Assert.Equal(0, result.ExitCode));
        Assert.Contains("daemon: running", status.Stdout, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("no-such-operation", 2)]
    [InlineData("list-contexts --no-such-flag x", 2)]
    [InlineData("--assembly missing.dll list-contexts", 1)]
    public async Task DaemonCall_KeepsStdoutStderrAndExitCodeOfThePlainCall(string commandLine, int expectedExitCode)
    {
        var args = commandLine.Split(' ');
        var plain = await RunAsync(args);
        var daemon = await RunAsync(["--daemon", .. args]);

        Assert.Equal(expectedExitCode, plain.ExitCode);
        Assert.Equal(plain.ExitCode, daemon.ExitCode);
        Assert.Equal(plain.Stdout, daemon.Stdout);
        Assert.Equal(plain.Stderr, daemon.Stderr);
    }

    [Fact]
    public async Task KilledDaemon_IsRecoveredByTheNextCall()
    {
        var first = await RunAsync(["--daemon", .. _query]);
        var pid = await ReadRunningPidAsync();
        using (var daemon = Process.GetProcessById(pid))
        {
            daemon.Kill(entireProcessTree: true);
            await daemon.WaitForExitAsync(TestContext.Current.CancellationToken);
        }

        var recovered = await RunAsync(["--daemon", .. _query]);
        var newPid = await ReadRunningPidAsync();

        Assert.Equal(0, recovered.ExitCode);
        Assert.Equal(first.Stdout, recovered.Stdout);
        Assert.NotEqual(pid, newPid);
    }

    [Fact]
    public async Task ChangedTargetBuild_IsReloadedBeforeTheNextCall()
    {
        var copy = Path.Combine(_stateRoot, "sample-copy");
        CopyDirectory(Path.GetDirectoryName(FixturePaths.SampleAppDllPath)!, copy);
        var assembly = Path.Combine(copy, "SampleApp.dll");
        string[] query = [.. _query.Select(arg => arg == FixturePaths.SampleAppDllPath ? assembly : arg)];

        var before = await RunAsync(["--daemon", .. query]);
        var reloadsBefore = ReadReloads((await RunAsync(["daemon", "status"])).Stdout);
        File.SetLastWriteTimeUtc(assembly, DateTime.UtcNow.AddMinutes(5));
        var after = await RunAsync(["--daemon", .. query]);
        var reloadsAfter = ReadReloads((await RunAsync(["daemon", "status"])).Stdout);
        var unchanged = await RunAsync(["--daemon", .. query]);
        var reloadsUnchanged = ReadReloads((await RunAsync(["daemon", "status"])).Stdout);

        Assert.Equal(0, after.ExitCode);
        Assert.Equal(before.Stdout, after.Stdout);
        Assert.Equal(before.Stdout, unchanged.Stdout);
        Assert.Equal(0, reloadsBefore);
        Assert.Equal(1, reloadsAfter);
        Assert.Equal(1, reloadsUnchanged);
    }

    [Fact]
    public async Task DaemonOfAnotherVersion_IsReplaced()
    {
        _environment[DaemonProtocol.IdentityOverrideVariable] = "older-build";
        await RunAsync(["daemon", "start"]);
        var oldPid = await ReadRunningPidAsync();
        _environment.Remove(DaemonProtocol.IdentityOverrideVariable);

        var call = await RunAsync(["--daemon", .. _query]);
        var status = await RunAsync(["daemon", "status"]);

        Assert.Equal(0, call.ExitCode);
        Assert.NotEqual(oldPid, ReadPid(status.Stdout));
        Assert.DoesNotContain("older-build", status.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IdleDaemon_Exits()
    {
        _environment["DOTNETEFCOREMCP_Cli__DaemonIdleMinutes"] = "0.03";
        await RunAsync(["daemon", "start"]);

        var stopped = false;
        for (var attempt = 0; attempt < 60 && !stopped; attempt++)
        {
            await Task.Delay(500, TestContext.Current.CancellationToken);
            stopped = (await RunAsync(["daemon", "status"])).Stdout.Contains("daemon: stopped", StringComparison.Ordinal);
        }

        Assert.True(stopped, "The daemon should exit after the idle timeout.");
    }

    [Fact]
    public async Task ConcurrentFirstCalls_ShareOneDaemon()
    {
        var calls = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => RunAsync(["--daemon", .. _query])));
        var status = await RunAsync(["daemon", "status"]);

        Assert.All(calls, call => Assert.Equal(0, call.ExitCode));
        Assert.Single(calls.Select(call => call.Stdout).Distinct());
        Assert.Contains("daemon: running", status.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlainAndDaemonCalls_ShareTheSessionState()
    {
        string[] followUp = ["run-query", "--connection", CliTestHost.ConnectionName, "--context-name", "SampleAppDbContext", "--query", "Customers.Count()", "--config", "ToolOutput:Format=json"];

        var load = await RunAsync(["load-assembly", "--assembly-path", FixturePaths.SampleAppDllPath]);
        var viaDaemon = await RunAsync(["--daemon", .. followUp]);
        var plain = await RunAsync(followUp);

        Assert.Equal(0, load.ExitCode);
        Assert.Equal(0, viaDaemon.ExitCode);
        Assert.Equal(plain.Stdout, viaDaemon.Stdout);
    }

    [Fact]
    public async Task SessionFromTheCallersEnvironment_ReachesTheDaemon()
    {
        _environment["DOTNET_EFCORE_MCP_SESSION"] = "env-" + Guid.NewGuid().ToString("N");
        var load = await RunAsync(["--daemon", "load-assembly", "--assembly-path", FixturePaths.SampleAppDllPath], withSessionFlag: false);
        var shown = await RunAsync(["session", "show"], withSessionFlag: false);

        Assert.Equal(0, load.ExitCode);
        Assert.Contains(_environment["DOTNET_EFCORE_MCP_SESSION"], shown.Stdout, StringComparison.Ordinal);
        Assert.Contains("targets", shown.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ForegroundRun_WithTheDaemonAlreadyRunning_FailsLoudly()
    {
        await RunAsync(["daemon", "start"]);
        var second = await RunAsync(["daemon", "run"]);

        Assert.NotEqual(0, second.ExitCode);
        Assert.Contains("already be running", second.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StatusAndStop_AfterADaemonCall_ReportAndStopTheDaemon()
    {
        await RunAsync(["daemon", "start"]);
        var call = await RunAsync(["--daemon", .. _query]);
        var status = await RunAsync(["daemon", "status"]);
        var stop = await RunAsync(["daemon", "stop"]);
        var stopped = await RunAsync(["daemon", "status"]);

        Assert.Equal(0, call.ExitCode);
        Assert.Contains("daemon: running", status.Stdout, StringComparison.Ordinal);
        Assert.Contains("daemon: stopped", stop.Stdout, StringComparison.Ordinal);
        Assert.Contains("daemon: stopped", stopped.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StdinInput_IsForwardedToTheDaemon()
    {
        string[] args = ["run-query", "--assembly", FixturePaths.SampleAppDllPath, "--connection", CliTestHost.ConnectionName, "--context-name", "SampleAppDbContext", "--query", "-", "--config", "ToolOutput:Format=json"];
        var plain = await RunAsync(args, stdin: "Customers.Count()");
        var daemon = await RunAsync(["--daemon", .. args], stdin: "Customers.Count()");

        Assert.Equal(0, plain.ExitCode);
        Assert.Equal(plain.Stdout, daemon.Stdout);
        Assert.Contains("3", daemon.Stdout, StringComparison.Ordinal);
    }

    private async Task<int> ReadRunningPidAsync()
    {
        var status = string.Empty;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            status = (await RunAsync(["daemon", "status"])).Stdout;
            if (status.Contains("daemon: running", StringComparison.Ordinal))
            {
                return ReadPid(status);
            }

            await Task.Delay(500, TestContext.Current.CancellationToken);
        }

        throw new InvalidOperationException($"The daemon never reported running. Last status: {status}");
    }

    private static int ReadPid(string status) =>
        int.Parse(status.Split('\n').Single(line => line.StartsWith("pid:", StringComparison.Ordinal))[4..].Trim());

    private static int ReadReloads(string status) =>
        int.Parse(status.Split('\n').Single(line => line.StartsWith("reloads:", StringComparison.Ordinal))[8..].Trim());

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(string[] args, string? stdin = null, bool withSessionFlag = true)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(FixturePaths.ServerDllPath)!,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add(FixturePaths.ServerDllPath);
        startInfo.ArgumentList.Add("cli");
        if (withSessionFlag)
        {
            startInfo.ArgumentList.Add("--session");
            startInfo.ArgumentList.Add(_host.SessionId);
        }

        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        foreach (var key in startInfo.Environment.Keys.Where(key => key.StartsWith("DOTNETEFCOREMCP_", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            startInfo.Environment.Remove(key);
        }

        startInfo.Environment["DOTNET_ENVIRONMENT"] = "Production";
        startInfo.Environment[EfCoreSurface.SessionStateDirectoryVariable] = _stateRoot;
        foreach (var (key, value) in _environment)
        {
            startInfo.Environment[key] = value;
        }

        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (stdin is not null)
        {
            await process.StandardInput.WriteAsync(stdin);
        }

        process.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(180));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        return (process.ExitCode, await stdout, await stderr);
    }
}
