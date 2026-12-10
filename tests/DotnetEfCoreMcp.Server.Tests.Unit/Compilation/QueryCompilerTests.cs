using DotnetEfCoreMcp.Server.AssemblyLoading;
using DotnetEfCoreMcp.Server.Compilation;
using DotnetEfCoreMcp.Server.Connections;
using DotnetEfCoreMcp.Server.DbContextDiscovery;
using DotnetEfCoreMcp.Server.Querying;
using DotnetEfCoreMcp.Server.Tests.Unit.TestSupport;

namespace DotnetEfCoreMcp.Server.Tests.Unit.Compilation;

public sealed class QueryCompilerTests
{
    private static (Type ContextType, LoadedAssemblyHandle Handle) LoadSampleAppDbContext()
    {
        var service = new AssemblyLoaderService();
        var handle = service.Load(FixturePaths.SampleAppDllPath);
        var descriptor = DbContextScanner.FindDbContextTypes(handle.Assembly).Descriptors
            .Single(d => d.Name == "SampleAppDbContext");
        return (descriptor.ClrType, handle);
    }

    [Fact]
    public async Task CompileAsync_ValidExpressionQuery_ProducesLoadablePeAndPdbBytes()
    {
        var (contextType, handle) = LoadSampleAppDbContext();
        var source = UserQuerySourceGenerator.Generate(contextType, "Orders.Where(o => o.Amount > 10)", "compileok1");
        var compiler = new QueryCompiler(new QueryCompilationOptions());

        var compiled = await compiler.CompileAsync(source, handle, DatabaseProvider.Sqlite, CancellationToken.None);

        Assert.NotEmpty(compiled.Pe);
        Assert.NotEmpty(compiled.Pdb);
    }

    [Fact]
    public async Task CompileAsync_QueryReferencingSiblingEntityTypeUnqualified_CompilesSuccessfully()
    {
        // Regression test for the enum/entity qualification ergonomics issue found while
        // live-testing run_query: "Customer" lives in the same namespace as SampleAppDbContext
        // ("SampleApp"), just like a real-world entity/enum (e.g. PartnerType) would live next to
        // its DbContext. Before UserQuerySourceGenerator emitted a "using" for that namespace,
        // referencing the bare type name here would fail with a Roslyn binding error even though
        // the inherited "Customers"/"Orders" DbSet properties already resolved unqualified.
        var (contextType, handle) = LoadSampleAppDbContext();
        var source = UserQuerySourceGenerator.Generate(
            contextType, "Orders.Select(o => o.Customer).OfType<Customer>().Count()", "compileunqualified1");
        var compiler = new QueryCompiler(new QueryCompilationOptions());

        var compiled = await compiler.CompileAsync(source, handle, DatabaseProvider.Sqlite, CancellationToken.None);

        Assert.NotEmpty(compiled.Pe);
    }

    [Theory]
    [InlineData("SampleAppDbContext", "Orders.Where(o => o.CreatedAtUtc > DateTime.UtcNow.AddDays(-7)).Count()")]
    [InlineData("SampleAppDbContext", "Orders.Where(o => o.Id != Guid.Empty.GetHashCode()).Count()")]
    [InlineData("SampleAppDbContext", "Orders.Where(o => o.CreatedAtUtc > new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcDateTime).Count()")]
    [InlineData("ApplicationFactoryDbContext", "Customers.Select(c => new { c.Name, Now = DateTime.UtcNow, Id = Guid.Empty, Span = TimeSpan.Zero, Offset = DateTimeOffset.MinValue })")]
    public async Task CompileAsync_BareSystemTypeNames_CompileInBothGeneratedShapes(string contextName, string query)
    {
        var service = new AssemblyLoaderService();
        var handle = service.Load(FixturePaths.SampleAppDllPath);
        var contextType = DbContextScanner.FindDbContextTypes(handle.Assembly).Descriptors
            .Single(d => d.Name == contextName).ClrType;
        var source = UserQuerySourceGenerator.Generate(contextType, query, "compilesystemtypes1");
        var compiler = new QueryCompiler(new QueryCompilationOptions());

        var compiled = await compiler.CompileAsync(source, handle, DatabaseProvider.Sqlite, CancellationToken.None);

        Assert.NotEmpty(compiled.Pe);
    }

    [Fact]
    public async Task CompileAsync_SyntaxError_ThrowsQueryExecutionExceptionWithSourceRelativeLineNumber()
    {
        var (contextType, handle) = LoadSampleAppDbContext();
        // Missing closing paren - guaranteed syntax error on the query line.
        var source = UserQuerySourceGenerator.Generate(contextType, "Orders.Where(o => o.Total > 10", "compilebad1");
        var compiler = new QueryCompiler(new QueryCompilationOptions());

        var ex = await Assert.ThrowsAsync<QueryExecutionException>(
            () => compiler.CompileAsync(source, handle, DatabaseProvider.Sqlite, CancellationToken.None));

        Assert.Contains("Line 1:", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Orderz.Take(1)")]
    [InlineData("var result = Orderz.Take(1); return result;")]
    public async Task CompileAsync_UnknownQueryRoot_ListsAvailableDbSets(string query)
    {
        var (contextType, handle) = LoadSampleAppDbContext();
        var source = UserQuerySourceGenerator.Generate(contextType, query, "unknownroot");
        var compiler = new QueryCompiler(new QueryCompilationOptions());

        var ex = await Assert.ThrowsAsync<QueryExecutionException>(
            () => compiler.CompileAsync(source, handle, DatabaseProvider.Sqlite, CancellationToken.None));

        Assert.Contains("Available DbSet properties:", ex.Message, StringComparison.Ordinal);
        Assert.Contains("`Orders`", ex.Message, StringComparison.Ordinal);
        Assert.Contains("`Customers`", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SampleAppDbContext", "Order.Select(o => o.Amount)", "Order", "Orders")]
    [InlineData("SampleAppDbContext", "Order.OrderBy(o => o.Amount).Select(o => o.Id)", "Order", "Orders")]
    [InlineData("SampleAppDbContext", "var result = Customer.Select(c => c.Name); return result;", "Customer", "Customers")]
    [InlineData("ApplicationFactoryDbContext", "Customer.Select(c => c.Name)", "Customer", "Customers")]
    public async Task CompileAsync_EntityTypeNameAsQueryRoot_NamesTheDbSetProperty(
        string contextName, string query, string entityName, string dbSetName)
    {
        var service = new AssemblyLoaderService();
        var handle = service.Load(FixturePaths.SampleAppDllPath);
        var contextType = DbContextScanner.FindDbContextTypes(handle.Assembly).Descriptors
            .Single(d => d.Name == contextName).ClrType;
        var source = UserQuerySourceGenerator.Generate(contextType, query, "entityroot");
        var compiler = new QueryCompiler(new QueryCompilationOptions());

        var ex = await Assert.ThrowsAsync<QueryExecutionException>(
            () => compiler.CompileAsync(source, handle, DatabaseProvider.Sqlite, CancellationToken.None));

        Assert.Contains($"`{entityName}` is the entity type, not a query root.", ex.Message, StringComparison.Ordinal);
        Assert.Contains($"`{dbSetName}`", ex.Message, StringComparison.Ordinal);
        Assert.Contains($"`Set<{entityName}>()`", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompileAsync_EntityTypeNameInsideValidQuery_AddsNoEntityRootHint()
    {
        var (contextType, handle) = LoadSampleAppDbContext();
        var source = UserQuerySourceGenerator.Generate(
            contextType, "Orders.Select(o => o.Customer).OfType<Customer>().Missing()", "entitynoroot");
        var compiler = new QueryCompiler(new QueryCompilationOptions());

        var ex = await Assert.ThrowsAsync<QueryExecutionException>(
            () => compiler.CompileAsync(source, handle, DatabaseProvider.Sqlite, CancellationToken.None));

        Assert.DoesNotContain("is the entity type, not a query root", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompileAsync_UnknownNameInLambda_DoesNotSuggestQueryRoots()
    {
        var (contextType, handle) = LoadSampleAppDbContext();
        var source = UserQuerySourceGenerator.Generate(contextType, "Orders.Where(o => missing.Value == 1)", "unknownlambda");
        var compiler = new QueryCompiler(new QueryCompilationOptions());

        var ex = await Assert.ThrowsAsync<QueryExecutionException>(
            () => compiler.CompileAsync(source, handle, DatabaseProvider.Sqlite, CancellationToken.None));

        Assert.DoesNotContain("Available DbSet properties:", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompileAsync_BindingError_ThrowsQueryExecutionException()
    {
        var (contextType, handle) = LoadSampleAppDbContext();
        var source = UserQuerySourceGenerator.Generate(contextType, "Orders.ThisMemberDoesNotExist()", "compilebad2");
        var compiler = new QueryCompiler(new QueryCompilationOptions());

        var ex = await Assert.ThrowsAsync<QueryExecutionException>(
            () => compiler.CompileAsync(source, handle, DatabaseProvider.Sqlite, CancellationToken.None));

        Assert.Contains("could not be compiled", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompileAsync_SameErrorReportedMoreThanOnce_ReportsItOnce()
    {
        // Roslyn emits one diagnostic per occurrence, so a single underlying mistake can be
        // reported many times over - a reference-level binding failure produces one copy per
        // reference that transitively reaches the offending assembly, which concatenated into a
        // ~4 KB single-line error that buried the one fact that mattered in nine duplicates (#118).
        // Two calls to the same unknown member on one line reproduce that duplication in miniature.
        var (contextType, handle) = LoadSampleAppDbContext();
        var source = UserQuerySourceGenerator.Generate(
            contextType, "Orders.ThisMemberDoesNotExist().Concat(Orders.ThisMemberDoesNotExist())", "compiledupe1");
        var compiler = new QueryCompiler(new QueryCompilationOptions());

        var ex = await Assert.ThrowsAsync<QueryExecutionException>(
            () => compiler.CompileAsync(source, handle, DatabaseProvider.Sqlite, CancellationToken.None));

        // Counts this diagnostic specifically rather than every "Line 1:" in the message, which
        // would also count unrelated diagnostics the compilation happens to produce.
        var occurrences = ex.Message.Split("does not contain a definition for 'ThisMemberDoesNotExist'").Length - 1;
        Assert.True(occurrences == 1, ex.Message);
    }

    [Fact]
    public async Task CompileAsync_NonPositiveTimeout_ThrowsInvalidOperationException()
    {
        var (contextType, handle) = LoadSampleAppDbContext();
        var source = UserQuerySourceGenerator.Generate(contextType, "Orders.Count()", "compiletimeout1");
        var compiler = new QueryCompiler(new QueryCompilationOptions { CompileTimeoutSeconds = 0 });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => compiler.CompileAsync(source, handle, DatabaseProvider.Sqlite, CancellationToken.None));
    }

    [Fact]
    public async Task CompileAsync_AlreadyCancelledToken_ThrowsOperationCanceledException()
    {
        var (contextType, handle) = LoadSampleAppDbContext();
        var source = UserQuerySourceGenerator.Generate(contextType, "Orders.Count()", "compilecancel1");
        var compiler = new QueryCompiler(new QueryCompilationOptions());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => compiler.CompileAsync(source, handle, DatabaseProvider.Sqlite, cts.Token));
    }

    [Fact]
    public async Task CompileAsync_UnknownAdditionalReferenceAssemblyName_ThrowsInvalidOperationException()
    {
        var (contextType, handle) = LoadSampleAppDbContext();
        var source = UserQuerySourceGenerator.Generate(contextType, "Orders.Count()", "compilerefbad1");
        var compiler = new QueryCompiler(new QueryCompilationOptions
        {
            AdditionalReferenceAssemblyNames = ["ThisAssemblyDoesNotExistAnywhere"]
        });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => compiler.CompileAsync(source, handle, DatabaseProvider.Sqlite, CancellationToken.None));
    }

    [Fact]
    public async Task CompileAsync_TargetDbContextDerivesFromIdentityDbContext_CompilesSuccessfully()
    {
        // Regression test for a bug found while live-testing run_query's Roslyn engine against
        // OPG Platform's CommerceDbContext (which derives from IdentityDbContext<TUser, ...>).
        // GetReferences previously only added MetadataReferences for the target's own
        // LoadedAssemblyPaths, which deliberately excludes SharedFrameworkAssemblyNames entries
        // like Microsoft.AspNetCore.Identity.EntityFrameworkCore (see that type's doc comment).
        // Every single query against such a context failed to compile - not just ones that
        // reference Identity types directly - because the base class itself couldn't bind.
        var service = new AssemblyLoaderService();
        var handle = service.Load(FixturePaths.IdentityAppDllPath);
        var contextType = handle.Assembly.GetType("IdentityApp.IdentityAppDbContext", throwOnError: true)!;
        var source = UserQuerySourceGenerator.Generate(contextType, "Orders.Count()", "compileidentity1");
        var compiler = new QueryCompiler(new QueryCompilationOptions());

        var compiled = await compiler.CompileAsync(source, handle, DatabaseProvider.Sqlite, CancellationToken.None);

        Assert.NotEmpty(compiled.Pe);
    }

    [Theory]
    [InlineData("System.IO.File.ReadAllText(\"C:/secrets.txt\")", "compileboundaryio1")]
    [InlineData("new System.Net.Http.HttpClient()", "compileboundarynet1")]
    [InlineData("System.Diagnostics.Process.Start(\"cmd.exe\")", "compileboundaryproc1")]
    [InlineData("System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(new System.Reflection.AssemblyName(\"x\"), System.Reflection.Emit.AssemblyBuilderAccess.Run)", "compileboundaryemit1")]
    public async Task CompileAsync_QueryReferencingSandboxedNamespace_ThrowsQueryExecutionException(string query, string token)
    {
        // These namespaces are deliberately excluded from QueryCompiler's curated reference
        // allowlist (see BuiltInReferenceAssemblyNames), so a query referencing any type from
        // them must fail to bind at compile time rather than execute.
        var (contextType, handle) = LoadSampleAppDbContext();
        var source = UserQuerySourceGenerator.Generate(contextType, query, token);
        var compiler = new QueryCompiler(new QueryCompilationOptions());

        var ex = await Assert.ThrowsAsync<QueryExecutionException>(
            () => compiler.CompileAsync(source, handle, DatabaseProvider.Sqlite, CancellationToken.None));

        Assert.Contains("could not be compiled", ex.Message, StringComparison.Ordinal);
    }
}
