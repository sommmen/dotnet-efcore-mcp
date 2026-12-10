namespace DotnetEfCoreMcp.Server.Sample;

/// <summary>The four read-only scenarios, each a handful of <c>cli</c> verbs against the sample's own model.</summary>
internal static class Scenarios
{
    private const string Context = "ShopContext";

    private const string OrderQuery =
        "Orders.Where(o => o.TotalInCents >= 2000).OrderByDescending(o => o.TotalInCents)" +
        ".Select(o => new { o.Reference, Customer = o.Customer!.Name, o.TotalInCents }).Take(3)";

    public static async Task<int> DiscoverAsync()
    {
        await using var shop = await ShopHost.StartAsync();
        var workspace = ShopHost.FindRepositoryRoot();
        var projectName = Path.GetFileNameWithoutExtension(ShopHost.AssemblyPath);

        await shop.RunAsync("list-assembly-candidates", "--workspace", workspace, "--path-filter", projectName);
        await shop.RunAsync("list-contexts", "--assembly", ShopHost.AssemblyPath);
        return shop.ExitCode;
    }

    public static async Task<int> InspectAsync()
    {
        await using var shop = await ShopHost.StartAsync();

        await shop.RunAsync("list-entities", "--assembly", ShopHost.AssemblyPath, "--context-name", Context);
        await shop.RunAsync("get-entity-schema", "--assembly", ShopHost.AssemblyPath, "--context-name", Context, "--entity-name", "Customer");
        await shop.RunAsync("search-schema", "--assembly", ShopHost.AssemblyPath, "--context-name", Context, "--query", "total");
        return shop.ExitCode;
    }

    public static async Task<int> QueryAsync()
    {
        await using var shop = await ShopHost.StartAsync();

        await shop.RunAsync("preview-query-sql", "--assembly", ShopHost.AssemblyPath, "--context-name", Context, "--query", OrderQuery);
        await shop.RunAsync("run-query", "--assembly", ShopHost.AssemblyPath, "--context-name", Context, "--query", OrderQuery);
        return shop.ExitCode;
    }

    public static async Task<int> SessionsAsync()
    {
        await using var shop = await ShopHost.StartAsync();

        // Each call below is its own host, like separate processes; only the session file connects them.
        await shop.RunAsync("load-assembly", "--assembly-path", ShopHost.AssemblyPath, "--target-name", "shop");
        await shop.RunAsync("select-target", "--target-name", "shop");
        await shop.RunAsync("list-loaded-assemblies");
        await shop.RunAsync("list-contexts");
        await shop.RunAsync("run-query", "--context-name", Context, "--query", "Customers.Count()");
        return shop.ExitCode;
    }
}