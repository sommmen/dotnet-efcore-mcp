using DotnetEfCoreMcp.Server.Connections;

namespace DotnetEfCoreMcp.Server.Tests.Unit.TestSupport;

/// <summary>A throwaway SQLite database file under the test project's own output directory (not
/// the OS temp folder), deleted on <see cref="Dispose"/>. File-based (rather than the `:memory:`
/// keyword) so that separate <see cref="Microsoft.EntityFrameworkCore.DbContext"/> instances /
/// connections opened during a test can all see the same data, matching how a real target
/// project's database behaves.</summary>
public sealed class SqliteTestDatabase : IDisposable
{
    public SqliteTestDatabase()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "TestData");
        Directory.CreateDirectory(directory);
        Path_ = Path.Combine(directory, $"efcoremcp_test_{Guid.NewGuid():N}.db");
        ConnectionString = $"Data Source={Path_}";
    }

    private string Path_ { get; }

    public string ConnectionString { get; }

    public ConnectionRegistryEntry ToRegistryEntry(
        string name = "TestConnection",
        int commandTimeoutSeconds = 30,
        ConnectionAccessMode accessMode = ConnectionAccessMode.ReadOnly,
        EnvironmentType environment = EnvironmentType.Unspecified,
        ConnectionAccessPolicy? accessPolicy = null,
        ConnectionSource source = ConnectionSource.Explicit) => new()
        {
            Name = name,
            Provider = DatabaseProvider.Sqlite,
            Source = source,
            ConnectionString = source == ConnectionSource.Explicit ? ConnectionString : null,
            AccessMode = accessMode,
            CommandTimeoutSeconds = commandTimeoutSeconds,
            Environment = environment,
            // DbContextActivator (the only consumer of entries built this way) never consults
            // AccessPolicy - it is purely MCP tool-layer enforcement - so an empty, unused-by-default
            // policy keeps these lower-level fixtures decoupled from policy concerns unless a test
            // explicitly supplies one.
            AccessPolicy = accessPolicy ?? new ConnectionAccessPolicy
            {
                AllowContexts = [],
                DenyContexts = [],
                AllowEntities = [],
                DenyEntities = [],
            },
        };

    public void Dispose()
    {
        // SQLite can keep the file briefly locked after the last connection using it is disposed
        // (pooling); best-effort cleanup rather than failing the test run over a leftover temp
        // file.
        try
        {
            if (File.Exists(Path_))
            {
                File.Delete(Path_);
            }
        }
        catch (IOException)
        {
        }
    }
}
