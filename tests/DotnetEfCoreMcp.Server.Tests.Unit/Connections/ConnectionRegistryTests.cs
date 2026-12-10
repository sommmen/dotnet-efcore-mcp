using DotnetEfCoreMcp.Server.Connections;
using Microsoft.Extensions.Configuration;

namespace DotnetEfCoreMcp.Server.Tests.Unit.Connections;

public sealed class ConnectionRegistryTests
{
    private static IConfiguration BuildConfiguration(IDictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [Fact]
    public void Get_KnownConnection_ReturnsEntryWithParsedFields()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Connections:MyApp.Context:Provider"] = "Sqlite",
            ["Connections:MyApp.Context:ConnectionString"] = "Data Source=test.db",
            ["Connections:MyApp.Context:AccessMode"] = "ReadOnly",
            ["Connections:MyApp.Context:CommandTimeoutSeconds"] = "45",
            ["Connections:MyApp.Context:AccessPolicy:AllowContexts:0"] = "MyApp.Context",
        });
        var registry = new ConnectionRegistry(configuration);

        var entry = registry.Get("MyApp.Context");

        Assert.Equal("MyApp.Context", entry.Name);
        Assert.Equal(DatabaseProvider.Sqlite, entry.Provider);
        Assert.Equal("Data Source=test.db", entry.ConnectionString);
        Assert.Equal(ConnectionAccessMode.ReadOnly, entry.AccessMode);
        Assert.Equal(45, entry.CommandTimeoutSeconds);
    }

    [Fact]
    public void Get_ApplicationFactoryConnection_AllowsNoConnectionString()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Connections:FromApplication:Source"] = "ApplicationFactory",
            ["Connections:FromApplication:Provider"] = "Sqlite",
            ["Connections:FromApplication:AccessPolicy:AllowContexts:0"] = "SampleApp.ApplicationFactoryDbContext",
        });
        var registry = new ConnectionRegistry(configuration);

        var entry = registry.Get("FromApplication");

        Assert.Equal(ConnectionSource.ApplicationFactory, entry.Source);
        Assert.Null(entry.ConnectionString);
    }

    [Fact]
    public void Constructor_ApplicationFactoryConnectionWithConnectionString_DoesNotThrow_ButDefersConfigurationException()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Connections:FromApplication:Source"] = "ApplicationFactory",
            ["Connections:FromApplication:Provider"] = "Sqlite",
            ["Connections:FromApplication:ConnectionString"] = "Data Source=test.db",
            ["Connections:FromApplication:AccessPolicy:AllowContexts:0"] = "SampleApp.ApplicationFactoryDbContext",
        });

        // Same lazy-throw contract as the other configuration errors above: the constructor must
        // never throw, so the actionable ConnectionRegistryConfigurationException message surfaces
        // from the tool invocation rather than a generic MCP-framework error.
        var registry = new ConnectionRegistry(configuration);

        Assert.NotNull(registry.ConfigurationError);
        var ex = Assert.Throws<ConnectionRegistryConfigurationException>(() => registry.Get("FromApplication"));
        Assert.Contains("ApplicationFactory", ex.Message);
        Assert.Contains("ConnectionString", ex.Message);
    }

    [Fact]
    public void Get_UnknownConnection_ThrowsUnknownConnectionExceptionListingKnownNames()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Connections:Known:Provider"] = "Sqlite",
            ["Connections:Known:ConnectionString"] = "Data Source=test.db",
            ["Connections:Known:AccessPolicy:AllowContexts:0"] = "Known.Context",
        });
        var registry = new ConnectionRegistry(configuration);

        var ex = Assert.Throws<UnknownConnectionException>(() => registry.Get("DoesNotExist"));

        Assert.Contains("DoesNotExist", ex.Message);
        Assert.Contains("Known", ex.Message);
    }

    [Fact]
    public void TryGet_UnknownConnection_ReturnsFalseRatherThanThrowing()
    {
        var registry = new ConnectionRegistry(BuildConfiguration(new Dictionary<string, string?>()));

        var found = registry.TryGet("Anything", out _);

        Assert.False(found);
    }

    [Fact]
    public void Constructor_MissingProvider_LeavesProviderNullForInference()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Connections:Inferred:ConnectionString"] = "Data Source=test.db",
            ["Connections:Inferred:AccessPolicy:AllowContexts:0"] = "Inferred.Context",
        });

        var registry = new ConnectionRegistry(configuration);
        var entry = registry.Get("Inferred");

        Assert.Null(entry.Provider);
        Assert.Equal("Data Source=test.db", entry.ConnectionString);
    }

    [Fact]
    public void Constructor_MissingConnectionString_DoesNotThrow_ButDefersConfigurationException()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Connections:Bad:Provider"] = "Sqlite",
        });

        // The constructor must never throw: it is resolved lazily as a DI singleton, the first time
        // an MCP tool is invoked, entirely outside of that tool's own exception handling. Throwing
        // here would surface as a generic MCP-framework error instead of this exception's actionable
        // message (see ConnectionRegistry.ConfigurationError's doc comment).
        var registry = new ConnectionRegistry(configuration);

        Assert.NotNull(registry.ConfigurationError);
        Assert.Throws<ConnectionRegistryConfigurationException>(() => registry.Get("Bad"));
        Assert.Throws<ConnectionRegistryConfigurationException>(() => registry.ListConnections());
    }

    [Fact]
    public void Constructor_UnsupportedProvider_DoesNotThrow_ButDefersConfigurationException()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Connections:Bad:Provider"] = "MongoDb",
            ["Connections:Bad:ConnectionString"] = "whatever",
        });

        var registry = new ConnectionRegistry(configuration);

        Assert.NotNull(registry.ConfigurationError);
        Assert.Throws<ConnectionRegistryConfigurationException>(() => registry.Get("Bad"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("not-a-number")]
    public void Constructor_InvalidCommandTimeoutSeconds_DoesNotThrow_ButDefersConfigurationException(string commandTimeoutSeconds)
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Connections:Bad:Provider"] = "Sqlite",
            ["Connections:Bad:ConnectionString"] = "Data Source=test.db",
            ["Connections:Bad:CommandTimeoutSeconds"] = commandTimeoutSeconds,
        });

        var registry = new ConnectionRegistry(configuration);

        Assert.NotNull(registry.ConfigurationError);
        Assert.Throws<ConnectionRegistryConfigurationException>(() => registry.Get("Bad"));
    }

    [Fact]
    public void Constructor_InvalidAccessMode_DoesNotThrow_ButDefersConfigurationException()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Connections:Bad:Provider"] = "Sqlite",
            ["Connections:Bad:ConnectionString"] = "Data Source=test.db",
            ["Connections:Bad:AccessMode"] = "SuperAdmin",
        });

        var registry = new ConnectionRegistry(configuration);

        Assert.NotNull(registry.ConfigurationError);
        Assert.Throws<ConnectionRegistryConfigurationException>(() => registry.Get("Bad"));
    }

    [Fact]
    public void Get_ConnectionWithEnvironment_ParsesEnvironment()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Connections:Staging:Provider"] = "Sqlite",
            ["Connections:Staging:ConnectionString"] = "Data Source=staging.db",
            ["Connections:Staging:Environment"] = "staging",
            ["Connections:Staging:AccessPolicy:AllowContexts:0"] = "Staging.Context",
        });

        var entry = new ConnectionRegistry(configuration).Get("Staging");

        Assert.Equal(EnvironmentType.Staging, entry.Environment);
        Assert.False(entry.IsProduction);
    }

    [Fact]
    public void Constructor_InvalidEnvironment_DoesNotThrow_ButDefersConfigurationExceptionWithDetail()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Connections:Bad:Provider"] = "Sqlite",
            ["Connections:Bad:ConnectionString"] = "Data Source=test.db",
            ["Connections:Bad:Environment"] = "DisasterRecovery",
        });

        var registry = new ConnectionRegistry(configuration);

        Assert.NotNull(registry.ConfigurationError);
        Assert.Contains("Environment", registry.ConfigurationError!.Message);
        Assert.Contains("DisasterRecovery", registry.ConfigurationError.Message);

        var exception = Assert.Throws<ConnectionRegistryConfigurationException>(() => registry.Get("Bad"));
        Assert.Same(registry.ConfigurationError, exception);
    }

    [Fact]
    public void Constructor_ProductionConnection_ForcesReadOnlyAccessMode()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Connections:Production:Provider"] = "Sqlite",
            ["Connections:Production:ConnectionString"] = "Data Source=production.db",
            ["Connections:Production:Environment"] = "Production",
            ["Connections:Production:AccessMode"] = "ReadWrite",
            ["Connections:Production:AccessPolicy:AllowContexts:0"] = "Production.Context",
        });

        var entry = new ConnectionRegistry(configuration).Get("Production");

        Assert.True(entry.IsProduction);
        Assert.Equal(ConnectionAccessMode.ReadOnly, entry.AccessMode);
    }

    [Fact]
    public void Constructor_DefaultsActiveConnectionToFirstNonProductionConnection()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Connections:Production:Provider"] = "Sqlite",
            ["Connections:Production:ConnectionString"] = "Data Source=production.db",
            ["Connections:Production:Environment"] = "Production",
            ["Connections:Production:AccessPolicy:AllowContexts:0"] = "Production.Context",
            ["Connections:Development:Provider"] = "Sqlite",
            ["Connections:Development:ConnectionString"] = "Data Source=development.db",
            ["Connections:Development:Environment"] = "Development",
            ["Connections:Development:AccessPolicy:AllowContexts:0"] = "Development.Context",
        });

        var registry = new ConnectionRegistry(configuration);

        Assert.Equal("Development", registry.ActiveConnectionName);
        Assert.Same(registry.Get("Development"), registry.ActiveConnection);
    }

    [Fact]
    public void Constructor_WithOnlyProductionConnections_HasNoActiveConnection()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Connections:Production:Provider"] = "Sqlite",
            ["Connections:Production:ConnectionString"] = "Data Source=production.db",
            ["Connections:Production:Environment"] = "Production",
            ["Connections:Production:AccessPolicy:AllowContexts:0"] = "Production.Context",
        });

        var registry = new ConnectionRegistry(configuration);

        Assert.Null(registry.ActiveConnectionName);
        Assert.Null(registry.ActiveConnection);
    }

    [Fact]
    public void SetActive_NonProductionConnection_ChangesActiveConnection()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Connections:Development:Provider"] = "Sqlite",
            ["Connections:Development:ConnectionString"] = "Data Source=development.db",
            ["Connections:Development:AccessPolicy:AllowContexts:0"] = "Development.Context",
            ["Connections:Staging:Provider"] = "Sqlite",
            ["Connections:Staging:ConnectionString"] = "Data Source=staging.db",
            ["Connections:Staging:Environment"] = "Staging",
            ["Connections:Staging:AccessPolicy:AllowContexts:0"] = "Staging.Context",
        });
        var registry = new ConnectionRegistry(configuration);

        registry.SetActive("Staging");

        Assert.Equal("Staging", registry.ActiveConnectionName);
        Assert.Same(registry.Get("Staging"), registry.ActiveConnection);
    }

    [Fact]
    public void SetActive_ProductionConnectionWithoutAcknowledgment_ThrowsAndPreservesActiveConnection()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Connections:Development:Provider"] = "Sqlite",
            ["Connections:Development:ConnectionString"] = "Data Source=development.db",
            ["Connections:Development:AccessPolicy:AllowContexts:0"] = "Development.Context",
            ["Connections:Production:Provider"] = "Sqlite",
            ["Connections:Production:ConnectionString"] = "Data Source=production.db",
            ["Connections:Production:Environment"] = "Production",
            ["Connections:Production:AccessPolicy:AllowContexts:0"] = "Production.Context",
        });
        var registry = new ConnectionRegistry(configuration);
        var originalActive = registry.ActiveConnectionName;

        var exception = Assert.Throws<ProductionProtectedException>(() => registry.SetActive("Production"));

        Assert.Equal("Production", exception.ConnectionName);
        Assert.Equal(originalActive, registry.ActiveConnectionName);
    }

    [Fact]
    public void SetActive_ProductionConnectionWithAcknowledgment_ChangesActiveConnection()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Connections:Development:Provider"] = "Sqlite",
            ["Connections:Development:ConnectionString"] = "Data Source=development.db",
            ["Connections:Development:AccessPolicy:AllowContexts:0"] = "Development.Context",
            ["Connections:Production:Provider"] = "Sqlite",
            ["Connections:Production:ConnectionString"] = "Data Source=production.db",
            ["Connections:Production:Environment"] = "Production",
            ["Connections:Production:AccessPolicy:AllowContexts:0"] = "Production.Context",
        });
        var registry = new ConnectionRegistry(configuration);

        registry.SetActive("Production", allowProduction: true);

        Assert.Equal("Production", registry.ActiveConnectionName);
        Assert.True(registry.ActiveConnection!.IsProduction);
        Assert.Equal(ConnectionAccessMode.ReadOnly, registry.ActiveConnection.AccessMode);
    }

    [Fact]
    public void ListConnections_ReturnsRedactedMetadataAndMarksActiveConnection()
    {
        const string secret = "Data Source=super-secret-production.db;Password=hunter2";
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Connections:Development:Provider"] = "Sqlite",
            ["Connections:Development:ConnectionString"] = "Data Source=development.db",
            ["Connections:Development:Environment"] = "Development",
            ["Connections:Development:AccessPolicy:AllowContexts:0"] = "Development.Context",
            ["Connections:Production:Provider"] = "Sqlite",
            ["Connections:Production:ConnectionString"] = secret,
            ["Connections:Production:Environment"] = "Production",
            ["Connections:Production:AccessPolicy:AllowContexts:0"] = "Production.Context",
        });
        var registry = new ConnectionRegistry(configuration);

        var connections = registry.ListConnections();

        Assert.Collection(connections,
            development =>
            {
                Assert.Equal("Development", development.Name);
                Assert.True(development.IsActive);
                Assert.False(development.IsProduction);
            },
            production =>
            {
                Assert.Equal("Production", production.Name);
                Assert.False(production.IsActive);
                Assert.True(production.IsProduction);
                Assert.Equal(ConnectionAccessMode.ReadOnly, production.AccessMode);
            });
        Assert.DoesNotContain(secret, connections.ToString());
        Assert.DoesNotContain("hunter2", connections.ToString());
    }

    [Fact]
    public void Entry_ToString_NeverIncludesRawConnectionString()
    {
        var entry = new ConnectionRegistryEntry
        {
            Name = "Secret",
            Provider = DatabaseProvider.Sqlite,
            ConnectionString = "Data Source=super-secret-path.db;Password=hunter2",
            AccessPolicy = new ConnectionAccessPolicy
            {
                AllowContexts = [],
                DenyContexts = [],
                AllowEntities = [],
                DenyEntities = [],
            },
        };

        var rendered = entry.ToString();

        Assert.DoesNotContain("hunter2", rendered);
        Assert.DoesNotContain("super-secret-path.db", rendered);
        Assert.Contains("REDACTED", rendered);
    }
}
