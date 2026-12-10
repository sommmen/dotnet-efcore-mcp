using System.Reflection;
using DotnetEfCoreMcp.Server.Tools;
using ModelContextProtocol.Server;

namespace DotnetEfCoreMcp.Server.Tests.Tools;

/// <summary>Every tool declares its MCP annotations explicitly. <c>McpServerToolAttribute.Destructive</c>
/// defaults to <c>true</c> in the SDK and an unset hint is not advertised at all, so a tool added without
/// <c>ReadOnly</c>/<c>Destructive</c> would tell clients nothing about whether to ask before calling it.
/// This checks the config-gated tools too, which the <c>tools/list</c> snapshot hides.</summary>
public sealed class McpToolAnnotationTests
{
    private enum Kind
    {
        /// <summary>Reads only: read-only and idempotent.</summary>
        Read,
        /// <summary>Changes server process state only: neither read-only nor destructive.</summary>
        ProcessState,
        /// <summary>Writes to the database without being treated as destructive: not read-only, not destructive.</summary>
        Write,
        /// <summary>Can remove or overwrite data (rows or files): not read-only, destructive.</summary>
        Destructive,
    }

    private static readonly Dictionary<string, Kind> Expected = new(StringComparer.Ordinal)
    {
        ["list_assembly_candidates"] = Kind.Read,
        ["load_assembly"] = Kind.ProcessState,
        ["list_contexts"] = Kind.Read,
        ["get_schema"] = Kind.Read,
        ["list_entities"] = Kind.Read,
        ["get_entity_schema"] = Kind.Read,
        ["search_schema"] = Kind.Read,
        ["run_query"] = Kind.Read,
        ["preview_query_sql"] = Kind.Read,
        ["run_sql_query"] = Kind.Destructive,
        ["list_migrations"] = Kind.Read,
        ["describe_migration"] = Kind.Read,
        ["compare_schema"] = Kind.Read,
        ["generate_migration_script"] = Kind.Read,
        ["list_connections"] = Kind.Read,
        ["reload_connections"] = Kind.ProcessState,
        ["swap_connection"] = Kind.ProcessState,
        ["onboard"] = Kind.Destructive,
        ["list_loaded_assemblies"] = Kind.Read,
        ["select_target"] = Kind.ProcessState,
        ["test_connection"] = Kind.Read,
        ["insert_entity"] = Kind.Write,
        ["update_entity"] = Kind.Destructive,
        ["delete_entity"] = Kind.Destructive,
    };

    [Fact]
    public void EveryTool_HasAnExpectedAnnotationEntry() =>
        Assert.Equal(Expected.Keys.Order(StringComparer.Ordinal), ToolsByName().Keys.Order(StringComparer.Ordinal));

    [Fact]
    public void EveryTool_SetsReadOnlyAndDestructiveExplicitly()
    {
        foreach (var (name, tool) in ToolsByName())
        {
            var annotations = tool.ProtocolTool.Annotations;
            Assert.True(annotations?.ReadOnlyHint is not null, $"{name} leaves ReadOnly at the default.");
            Assert.True(annotations?.DestructiveHint is not null, $"{name} leaves Destructive at the default.");
        }
    }

    [Fact]
    public void EveryTool_DeclaresTheAnnotationsOfItsKind()
    {
        foreach (var (name, tool) in ToolsByName())
        {
            var annotations = tool.ProtocolTool.Annotations;
            Assert.NotNull(annotations);

            var kind = Expected[name];
            Assert.True(kind == Kind.Read == annotations.ReadOnlyHint, $"{name}: readOnlyHint is {annotations.ReadOnlyHint}.");
            Assert.True(kind == Kind.Destructive == annotations.DestructiveHint, $"{name}: destructiveHint is {annotations.DestructiveHint}.");
            if (kind == Kind.Read)
            {
                Assert.True(annotations.IdempotentHint, $"{name}: a read-only tool is idempotent.");
            }
        }
    }

    private static Dictionary<string, McpServerTool> ToolsByName() =>
        typeof(EfCoreMcpTools)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(method => method.GetCustomAttribute<McpServerToolAttribute>() is not null)
            .Select(method => McpServerTool.Create(method, _ => throw new NotSupportedException("The annotations are read without invoking the tool.")))
            .ToDictionary(tool => tool.ProtocolTool.Name, StringComparer.Ordinal);
}
