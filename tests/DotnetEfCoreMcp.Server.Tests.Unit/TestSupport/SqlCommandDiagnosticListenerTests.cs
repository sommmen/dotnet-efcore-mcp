using System.Collections.Concurrent;
using DotnetEfCoreMcp.Server.AssemblyLoading;
using DotnetEfCoreMcp.Server.Connections;
using DotnetEfCoreMcp.Server.DbContextDiscovery;
using Microsoft.EntityFrameworkCore;

namespace DotnetEfCoreMcp.Server.Tests.Unit.TestSupport;

public sealed class SqlCommandDiagnosticListenerTests
{
    [Fact]
    public void Commands_ReadWhileOtherThreadsIssueSql_NeverThrows()
    {
        var handle = new AssemblyLoaderService().Load(FixturePaths.SampleAppDllPath);
        var contextType = DbContextScanner.FindDbContextTypes(handle.Assembly).Descriptors.Single(d => d.Name == "SampleAppDbContext").ClrType;
        using var db = new SqliteTestDatabase();
        using (var seed = DbContextActivator.CreateInstance(contextType, db.ToRegistryEntry(), DatabaseProvider.Sqlite))
        {
            seed.Database.EnsureCreated();
        }
        using var listener = new SqlCommandDiagnosticListener();
        using var stop = new CancellationTokenSource();
        var errors = new ConcurrentQueue<Exception>();
        var writer = new Thread(() =>
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    using var context = DbContextActivator.CreateInstance(contextType, db.ToRegistryEntry(), DatabaseProvider.Sqlite);
                    context.Database.ExecuteSqlRaw("SELECT 1");
                }
            }
            catch (Exception ex)
            {
                errors.Enqueue(ex);
            }
        });
        writer.Start();

        var deadline = DateTime.UtcNow.AddSeconds(3);
        var reads = 0;
        try
        {
            while (DateTime.UtcNow < deadline)
            {
                foreach (var command in listener.Commands)
                {
                    reads += command.Length > 0 ? 1 : 0;
                }
            }
        }
        finally
        {
            stop.Cancel();
            writer.Join();
        }

        Assert.Empty(errors);
        Assert.True(listener.Commands.Count > 0);
    }
}
