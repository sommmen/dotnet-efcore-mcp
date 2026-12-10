using DotnetEfCoreMcp.Server.Sample;

var scenarios = new Dictionary<string, Scenario>(StringComparer.OrdinalIgnoreCase)
{
    ["discover"] = new("Find the sample's own build output and the DbContext it holds.", "discover", Scenarios.DiscoverAsync),
    ["inspect"] = new("Read the EF Core model: entities, one entity's schema, and a schema search.", "inspect", Scenarios.InspectAsync),
    ["query"] = new("Run a LINQ query (projection, filter, limit) and preview the SQL without executing it.", "query", Scenarios.QueryAsync),
    ["sessions"] = new("Load an assembly and select a target in separate invocations; the session carries the target.", "sessions", Scenarios.SessionsAsync),
};

if (args.Length == 0 || args[0] is "--help" or "-h")
{
    PrintScenarios(Console.Out);
    return 0;
}

if (!scenarios.TryGetValue(args[0], out var scenario))
{
    Console.Error.WriteLine($"Unknown command '{args[0]}'.");
    PrintScenarios(Console.Error);
    return 2;
}

var options = args[1..];
if (options is ["--help" or "-h"])
{
    Console.WriteLine($"Usage: {scenario.Usage}");
    Console.WriteLine(scenario.Summary);
    return 0;
}

try
{
    if (options.Length > 0)
    {
        throw new UsageException($"Unexpected options: {string.Join(' ', options)}");
    }

    return await scenario.Run();
}
catch (UsageException ex)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine($"Usage: {scenario.Usage}");
    return 2;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"{args[0]} failed: {ex.Message}");
    return 1;
}

void PrintScenarios(TextWriter writer)
{
    writer.WriteLine("Usage: <command> [options]   (<command> --help for details)");
    writer.WriteLine();
    foreach (var (name, entry) in scenarios)
    {
        writer.WriteLine($"  {name,-10} {entry.Summary}");
    }
}

internal sealed record Scenario(string Summary, string Usage, Func<Task<int>> Run);

internal sealed class UsageException(string message) : Exception(message);