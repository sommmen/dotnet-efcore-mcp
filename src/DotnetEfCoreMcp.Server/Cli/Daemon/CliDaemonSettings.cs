using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace DotnetEfCoreMcp.Server.Cli.Daemon;

/// <summary>Reads <c>Cli:Daemon</c> (<c>off</c> or <c>auto</c>) and <c>Cli:DaemonIdleMinutes</c> from <c>--config</c> overrides,
/// then from the <c>DOTNETEFCOREMCP_</c> environment.</summary>
internal sealed record CliDaemonSettings(bool Auto, TimeSpan IdleTimeout, string? IdleMinutesText)
{
    internal const string ModeKey = "Cli:Daemon";
    internal const string IdleKey = "Cli:DaemonIdleMinutes";
    internal const string IdleEnvironmentVariable = "DOTNETEFCOREMCP_Cli__DaemonIdleMinutes";
    private const double DefaultIdleMinutes = 15;
    private const double MinIdleMinutes = 0.02;
    private const double MaxIdleMinutes = 7 * 24 * 60;

    internal static bool TryRead(IReadOnlyDictionary<string, string> overrides, out CliDaemonSettings settings, out string? error)
    {
        var configuration = new ConfigurationBuilder()
            .AddEnvironmentVariables(prefix: "DOTNETEFCOREMCP_")
            .AddInMemoryCollection(overrides.Where(static pair => pair.Key.StartsWith("Cli:Daemon", StringComparison.OrdinalIgnoreCase))
                .Select(static pair => new KeyValuePair<string, string?>(pair.Key, pair.Value)))
            .Build();
        settings = new CliDaemonSettings(false, TimeSpan.FromMinutes(DefaultIdleMinutes), null);
        error = null;

        var mode = configuration[ModeKey];
        if (!string.IsNullOrWhiteSpace(mode))
        {
            if (mode.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                settings = settings with { Auto = true };
            }
            else if (!mode.Equals("off", StringComparison.OrdinalIgnoreCase))
            {
                error = $"Unsupported {ModeKey} value '{mode}'. Use 'off' or 'auto'.";
                return false;
            }
        }

        var idle = configuration[IdleKey];
        if (!string.IsNullOrWhiteSpace(idle))
        {
            if (!double.TryParse(idle, NumberStyles.Float, CultureInfo.InvariantCulture, out var minutes) || !double.IsFinite(minutes) || minutes < MinIdleMinutes || minutes > MaxIdleMinutes)
            {
                error = $"Unsupported {IdleKey} value '{idle}'. Use a number of minutes from 0.02 (about one second) up to {MaxIdleMinutes.ToString(CultureInfo.InvariantCulture)}.";
                return false;
            }

            settings = settings with { IdleTimeout = TimeSpan.FromMinutes(minutes), IdleMinutesText = idle };
        }

        return true;
    }

    internal static bool IsSecretBearing(string key) =>
        key.StartsWith("Connections:", StringComparison.OrdinalIgnoreCase)
        || key.Contains("ConnectionString", StringComparison.OrdinalIgnoreCase)
        || key.Contains("Password", StringComparison.OrdinalIgnoreCase)
        || key.Contains("Secret", StringComparison.OrdinalIgnoreCase)
        || key.Contains("Key", StringComparison.OrdinalIgnoreCase);
}
