using DotnetEfCoreMcp.Server.Cli;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DotnetEfCoreMcp.Server.Sample;

/// <summary>A seeded SQLite database and an isolated session folder in a temp directory, plus a runner that calls
/// <c>EfCoreSurface.RunAsync(["cli", ...])</c> in-process and prints what each verb wrote. Disposing deletes the folder.</summary>
internal sealed class ShopHost : IAsyncDisposable
{
    private const string ConnectionName = "Shop";

    private readonly string _directory;
    private readonly string _sessionId = Guid.NewGuid().ToString("N");
    private readonly string[] _globalFlags;

    private ShopHost(string directory, string connectionString)
    {
        _directory = directory;
        _globalFlags =
        [
            "--session", _sessionId,
            "--config", $"Connections:{ConnectionName}:ConnectionString={connectionString}",
            "--config", $"Connections:{ConnectionName}:Provider=Sqlite",
            "--config", $"Connections:{ConnectionName}:Environment=Development",
            "--config", $"Connections:{ConnectionName}:AccessPolicy:AllowContexts:0={typeof(ShopContext).FullName}",
            "--connection", ConnectionName,
        ];
    }

    public static string AssemblyPath => typeof(ShopContext).Assembly.Location;

    /// <summary>The first failing verb's exit code, or 0 when every verb succeeded.</summary>
    public int ExitCode { get; private set; }

    public static async Task<ShopHost> StartAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "dotnet-efcore-mcp-sample-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var connectionString = $"Data Source={Path.Combine(directory, "shop.db")}";
        await SeedAsync(connectionString);
        return new ShopHost(directory, connectionString);
    }

    /// <summary>The checkout the sample runs from: the workspace that <c>list-assembly-candidates</c> searches.</summary>
    public static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "samples", "DotnetEfCoreMcp.Server.Sample", "DotnetEfCoreMcp.Server.Sample.csproj")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Run the sample from a checkout of the repository: its build output is searched under the repository root.");
    }

    public async Task RunAsync(params string[] args)
    {
        Console.WriteLine($"$ dotnet-efcore-mcp cli {string.Join(' ', args.Select(Quote))}");
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await EfCoreSurface.RunAsync(
            ["cli", .. _globalFlags, .. args],
            new EfCoreSurfaceOptions
            {
                Output = output,
                Error = error,
                Input = TextReader.Null,
                SessionStateDirectory = Path.Combine(_directory, "sessions"),
                HandleCancelKeyPress = false,
            });

        Console.Write(output);
        if (error.ToString().Length > 0)
        {
            Console.Error.Write(error);
        }

        Console.WriteLine($"(exit {exitCode})");
        Console.WriteLine();
        if (exitCode != 0 && ExitCode == 0)
        {
            ExitCode = exitCode;
        }
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        return ValueTask.CompletedTask;
    }

    private static string Quote(string argument) => argument.Contains(' ') ? $"\"{argument}\"" : argument;

    private static async Task SeedAsync(string connectionString)
    {
        var options = new DbContextOptionsBuilder<ShopContext>().UseSqlite(connectionString).Options;
        await using var context = new ShopContext(options);
        await context.Database.EnsureCreatedAsync();

        var ada = new Customer { Name = "Ada Lovelace", City = "London" };
        var grace = new Customer { Name = "Grace Hopper", City = "New York" };
        var linus = new Customer { Name = "Linus Torvalds", City = "Portland" };
        context.AddRange(
            new Order { Customer = ada, Reference = "ORD-1001", TotalInCents = 4500 },
            new Order { Customer = ada, Reference = "ORD-1002", TotalInCents = 1200 },
            new Order { Customer = grace, Reference = "ORD-1003", TotalInCents = 9900 },
            new Order { Customer = grace, Reference = "ORD-1004", TotalInCents = 2500 },
            new Order { Customer = linus, Reference = "ORD-1005", TotalInCents = 700 });
        await context.SaveChangesAsync();
    }
}