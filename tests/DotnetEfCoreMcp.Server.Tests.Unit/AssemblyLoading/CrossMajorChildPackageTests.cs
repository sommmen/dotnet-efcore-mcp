using DotnetEfCoreMcp.Server.AssemblyLoading;

namespace DotnetEfCoreMcp.Server.Tests.Unit.AssemblyLoading;

/// <summary>The cross-major hand-off names the build that matches the running package family, so a CLI-only install
/// never asks for the MCP server packages and the reverse.</summary>
public sealed class CrossMajorChildPackageTests
{
    [Theory]
    [InlineData(10, false, "DotnetEfCoreMcp.Server", "dotnet-efcore-mcp")]
    [InlineData(11, false, "DotnetEfCoreMcp.Server.EfCore11", "dotnet-efcore-mcp-ef11")]
    [InlineData(10, true, "DotNetEfCore.Cli", "efcore-cli")]
    [InlineData(11, true, "DotNetEfCore.Cli.EfCore11", "efcore-cli-ef11")]
    public void Child_NamesThePackageAndCommandOfTheSameFamily(int major, bool cliOnly, string package, string command)
    {
        Assert.Equal(package, CrossMajorRouter.ChildPackage(major, cliOnly));
        Assert.Equal(command, CrossMajorRouter.ChildCommand(major, cliOnly));
    }
}
