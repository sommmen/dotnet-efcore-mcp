using DotNetAgentSurface.CommandLine;
using DotNetAgentSurface.Core;
using DotNetAgentSurface.Hosting;
using DotNetAgentSurface.Mcp;
using DotnetEfCoreMcp.Server.Cli.Daemon;
using DotnetEfCoreMcp.Server.Hooks;
using DotnetEfCoreMcp.Server.Hosting;
using DotnetEfCoreMcp.Server.Onboarding;
using DotnetEfCoreMcp.Server.Tools;
using DotnetEfCoreMcp.Server.Updates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DotnetEfCoreMcp.Server.Cli;

/// <summary>Streams and state location for a run; tests override them, the process entry point uses the defaults.</summary>
public sealed record EfCoreSurfaceOptions
{
    public TextWriter? Output { get; init; }

    public TextWriter? Error { get; init; }

    public TextReader? Input { get; init; }

    public string? SessionStateDirectory { get; init; }

    public bool HandleCancelKeyPress { get; init; } = true;

    public bool? TerminateOutputWithNewline { get; init; }
}

/// <summary>Hosts the one tool set as an MCP server (no arguments) and as a plain CLI
/// (<c>dotnet-efcore-mcp cli &lt;operation&gt; ...</c>) on dotnet-agent-surface. The CLI-only build
/// (<c>efcore-cli &lt;operation&gt; ...</c>) makes the CLI the default surface.</summary>
public static class EfCoreSurface
{
    public const string ExecutableName = "dotnet-efcore-mcp";

    public const string CliVerb = "cli";

    /// <summary>Verb that starts the stdio MCP server in the CLI-only build, where no argument means the CLI. The cross-major
    /// hand-off uses it to reach the matching build; it is not part of the CLI contract.</summary>
    public const string McpVerb = "mcp";

    /// <summary>Session state lives under one name for every build, so the packages share sessions.</summary>
    private const string SessionAppName = ExecutableName;

    private static readonly string[] HostVerbs = [HooksCommand.VerbName, OnboardCommand.VerbName, VersionCommand.VerbName, McpVerb];

    /// <summary>Overrides the per-user state root that holds CLI sessions. Windows ignores LOCALAPPDATA
    /// overrides, so a spawned process can only be isolated through this variable.</summary>
    internal const string SessionStateDirectoryVariable = "DOTNETEFCOREMCP_SESSION_STATE_DIR";

    private const string ConfigFlag = "--config";

    internal static IReadOnlyList<CommandLineGlobalOption> CliGlobalOptions => [.. GlobalOptions, new CommandLineGlobalOption("--session")];

    private static readonly CommandLineGlobalOption[] GlobalOptions =
    [
        new("--assembly", ConfigKey: "TargetAssemblyPath", Description: "Compiled target project DLL to load. Fails the command when it cannot be loaded."),
        new("--workspace", InjectAs: "workspacePath", ConfigKey: "WorkspacePath", Description: "Directory to discover target assemblies in; also the default workspace-path of list-assembly-candidates. Defaults to the current directory when --assembly is not given."),
        new("--target", InjectAs: "targetName", Description: "Named target assembly to use."),
        new("--connection", InjectAs: "connectionName", ConfigKey: EfCoreSessionInitializer.ConnectionOverrideKey, Description: "Logical connection name to use; also the active connection for operations without a connection-name parameter, for this command only."),
        new(ConfigFlag, Description: "Configuration override as Key=Value, for example --config ToolOutput:Format=json. Repeatable."),
    ];

    public static async Task<int> RunAsync(string[] args, EfCoreSurfaceOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new EfCoreSurfaceOptions();
        if (PackageVersionProvider.IsCliOnly && !StartsWithHostVerb(args))
        {
            args = [CliVerb, .. args];
        }

        var isCli = args.Length > 0 && args[0].Equals(CliVerb, StringComparison.OrdinalIgnoreCase);

        Dictionary<string, string> configOverrides = new(StringComparer.OrdinalIgnoreCase);
        if (isCli && !TryExtractConfigOverrides(args, configOverrides, out args, out var configError))
        {
            (options.Error ?? Console.Error).WriteLine(configError);
            return 2;
        }

        if (isCli && await DaemonCommand.TryRunAsync(args, configOverrides, options, cancellationToken) is { } daemonExitCode)
        {
            return daemonExitCode;
        }

        var effectiveArgs = args;
        return await AgentSurfaceApplication.RunAsync(
            effectiveArgs,
            app => Configure(app, effectiveArgs, isCli, configOverrides, options),
            cancellationToken);
    }

    private static void Configure(
        AgentSurfaceApplication app,
        string[] args,
        bool isCli,
        Dictionary<string, string> configOverrides,
        EfCoreSurfaceOptions options)
    {
        var cliOnly = PackageVersionProvider.IsCliOnly;
        var command = PackageVersionProvider.GetToolCommand();
        app.ExecutableName = command;
        app.CliVerb = CliVerb;
        app.McpVerb = cliOnly ? McpVerb : null;
        app.DefaultSurface = cliOnly ? AgentSurface.Cli : AgentSurface.Mcp;
        app.SkillName = cliOnly ? command : "dotnet-efcore-mcp-cli";
        app.SkillDescription = $"Query an existing EF Core application's database and inspect its EF Core model with the {command} CLI.";
        app.Output = options.Output;
        app.Error = options.Error;
        app.Input = options.Input;
        app.HandleCancelKeyPress = options.HandleCancelKeyPress;
        app.TerminateOutputWithNewline = options.TerminateOutputWithNewline;
        app.ConfigureSession(session =>
        {
            session.AppName = SessionAppName;
            session.StateDirectory = options.SessionStateDirectory ?? Environment.GetEnvironmentVariable(SessionStateDirectoryVariable);
            session.SensitiveKeys.Add(ToolSessionKeys.CursorKey);
        });
        app.BindOutputFormat("ToolOutput:Format");

        foreach (var global in GlobalOptions)
        {
            app.AddGlobalOption(global.Name, global.InjectAs, global.ConfigKey, global.Description);
        }

        app.AddVerb(HooksCommand.VerbName, verbArgs => Task.FromResult(HooksCommand.Run([HooksCommand.VerbName, .. verbArgs], Console.Out, Console.Error, Console.In)));
        app.AddVerb(OnboardCommand.VerbName, verbArgs => Task.FromResult(OnboardCommand.Run([OnboardCommand.VerbName, .. verbArgs], Console.Out, Console.Error)));
        app.AddVerb(VersionCommand.VerbName, verbArgs => VersionCommand.RunAsync([VersionCommand.VerbName, .. verbArgs], Console.Out, Console.Error));

        if (isCli)
        {
            ConfigureCli(app, args, configOverrides);
        }
        else
        {
            app.ConfigureServices(builder =>
            {
                builder.Services.AddSingleton<IHostedService>(services => CreatePreloadService(services, failOnConfiguredAssemblyError: false));
                ServerComposition.AddEfCoreServices(builder);
            });
            app.ConfigureMcp(mcp => ServerComposition.AddEfCoreMcpServer(mcp.Services));
        }

        app.ConfigureCatalog((services, catalog) => catalog.AddMcpServerTools(
            typeof(EfCoreMcpTools).Assembly,
            targetFactory: type => services.GetRequiredService(type),
            catalogOptions =>
            {
                catalogOptions.SafetyMapping = McpToolSafetyMapping.None;
                catalogOptions.ResolveTargetsFromServices = true;
            }));
    }

    private static bool StartsWithHostVerb(string[] args) =>
        args.Length > 0
        && (args[0].Equals(CliVerb, StringComparison.OrdinalIgnoreCase)
            || args[0] is "--version" or "-v"
            || HostVerbs.Contains(args[0], StringComparer.Ordinal));

    private static void ConfigureCli(AgentSurfaceApplication app, string[] args, Dictionary<string, string> configOverrides)
    {
        var cliArgs = args.Skip(1).ToArray();
        var globals = GlobalOptions.Append(new CommandLineGlobalOption("--session")).ToArray();
        var flagValues = OperationCommandLineAdapter.ReadConfigurationValues(cliArgs, globals);
        var explicitAssembly = flagValues.ContainsKey("TargetAssemblyPath");

        var start = OperationCommandLineAdapter.FindCommandStart(cliArgs, globals);
        var command = start < cliArgs.Length ? cliArgs[start] : null;
        var runsOperation = command is not null
            && command is not ("skill" or "session" or "--help" or "-h")
            && !cliArgs.Any(static arg => arg is "--help" or "-h");

        var overrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Logging:LogLevel:Default"] = "Warning",
        };
        foreach (var (key, value) in flagValues.Where(static pair => pair.Key is "TargetAssemblyPath" or "WorkspacePath" or EfCoreSessionInitializer.ConnectionOverrideKey))
        {
            overrides[key] = value;
        }

        foreach (var (key, value) in configOverrides)
        {
            overrides[key] = value;
        }

        app.ConfigureServices(builder =>
        {
            if (runsOperation)
            {
                builder.Services.AddSingleton<IHostedService>(services => CreatePreloadService(services, failOnConfiguredAssemblyError: explicitAssembly, Directory.GetCurrentDirectory()));
            }

            ServerComposition.AddEfCoreServices(
                builder,
                includeHostedServices: false,
                cursorSigningKeyFactory: services => ToolSessionState.GetOrCreateCursorKey(services.GetRequiredService<IAgentSession>()),
                overrideConfiguration: configuration =>
                {
                    configuration.AddInMemoryCollection(overrides);

                    // A pool would spawn a persistent worker only to tear it down when the process exits.
                    if (DaemonWarmState.Current is not null && DaemonWarmState.UsesPool(configuration))
                    {
                        configuration["QueryExecution:Mode"] = "Pooled";
                    }
                    else if (string.Equals(configuration["QueryExecution:Mode"], "Pooled", StringComparison.OrdinalIgnoreCase))
                    {
                        configuration["QueryExecution:Mode"] = "Auto";
                    }
                });
            DaemonWarmState.Current?.Configure(builder.Services, builder.Configuration);
            ServerComposition.AddCrossMajorFilters(builder.Services);
            builder.Services.AddSingleton(services => new OperationInvoker(
                services,
                policies: services.GetServices<IOperationInvocationPolicy>(),
                options: CreateInvokerOptions(services)));
            builder.Services.AddSingleton(ToolSurfaceHints.Cli);
            builder.Services.AddSingleton<IAgentSessionInitializer, EfCoreSessionInitializer>();
            builder.Services.AddSingleton<EfCoreMcpTools>();
        });
    }

    private static OperationInvokerOptions CreateInvokerOptions(IServiceProvider services)
    {
        var options = new OperationInvokerOptions();
        foreach (var filter in services.GetServices<IOperationInvocationFilter>())
        {
            options.Filters.Add(filter);
        }

        return options;
    }

    private static TargetPreloadService CreatePreloadService(IServiceProvider services, bool failOnConfiguredAssemblyError, string? implicitWorkspacePath = null) =>
        new(
            services,
            services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<ILoggerFactory>(),
            failOnConfiguredAssemblyError,
            implicitWorkspacePath);

    private static bool TryExtractConfigOverrides(
        string[] args,
        Dictionary<string, string> overrides,
        out string[] remaining,
        out string? error)
    {
        var kept = new List<string> { args[0] };
        error = null;
        for (var index = 1; index < args.Length; index++)
        {
            string? pair;
            if (args[index].Equals(ConfigFlag, StringComparison.OrdinalIgnoreCase))
            {
                pair = index + 1 < args.Length ? args[++index] : null;
            }
            else if (args[index].StartsWith(ConfigFlag + "=", StringComparison.OrdinalIgnoreCase))
            {
                pair = args[index][(ConfigFlag.Length + 1)..];
            }
            else
            {
                kept.Add(args[index]);
                continue;
            }

            var separator = pair?.IndexOf('=') ?? -1;
            if (separator <= 0)
            {
                remaining = args;
                error = "--config requires a Key=Value argument, for example --config ToolOutput:Format=json.";
                return false;
            }

            overrides[pair![..separator]] = pair[(separator + 1)..];
        }

        remaining = [.. kept];
        return true;
    }
}
