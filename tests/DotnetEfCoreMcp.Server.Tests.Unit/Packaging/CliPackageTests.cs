using System.Diagnostics;
using System.IO.Compression;
using System.Xml.Linq;
using DotnetEfCoreMcp.Server.Tests.Unit.TestSupport;

namespace DotnetEfCoreMcp.Server.Tests.Unit.Packaging;

/// <summary>Packs the CLI-only flavour (<c>-p:CliOnly=true</c>) and inspects the real nupkg: it is a plain tool with its own
/// id and command, not an MCP server package.</summary>
[Collection(ApplicationFactoryEnvironmentCollection.Name)]
public sealed class CliPackageTests : IClassFixture<CliPackageTests.PackFixture>
{
    private readonly PackFixture _pack;

    public CliPackageTests(PackFixture pack) => _pack = pack;

    [Fact]
    public async Task CliOnlyPackage_IsADotnetToolWithoutTheMcpServerPackageType()
    {
        var major = FixturePaths.TargetFramework["net".Length..].Split('.')[0];
        var (packageId, command) = major == "10"
            ? ("DotNetEfCore.Cli", "efcore-cli")
            : ($"DotNetEfCore.Cli.EfCore{major}", $"efcore-cli-ef{major}");

        var nupkg = await _pack.PackAsync(major);

        using var archive = ZipFile.OpenRead(nupkg);
        var nuspec = XDocument.Load(archive.Entries.Single(entry => entry.FullName.EndsWith(".nuspec", StringComparison.Ordinal) && !entry.FullName.Contains('/', StringComparison.Ordinal)).Open());
        var ns = nuspec.Root!.Name.Namespace;
        var metadata = nuspec.Root.Element(ns + "metadata")!;
        var packageTypes = metadata.Element(ns + "packageTypes")!.Elements(ns + "packageType").Select(type => (string)type.Attribute("name")!).ToArray();
        var settings = XDocument.Load(archive.Entries.Single(entry => entry.Name == "DotnetToolSettings.xml").Open());

        Assert.Equal(packageId, (string)metadata.Element(ns + "id")!);
        Assert.Equal(["DotnetTool"], packageTypes);
        Assert.Equal(command, (string)settings.Descendants("Command").Single().Attribute("Name")!);
        Assert.DoesNotContain(archive.Entries, entry => entry.FullName.StartsWith(".mcp/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CliOnlyPackage_BundlesTheQueryHostAndTheSkillsLikeTheMcpPackage()
    {
        var nupkg = await _pack.PackAsync(FixturePaths.TargetFramework["net".Length..].Split('.')[0]);

        using var archive = ZipFile.OpenRead(nupkg);
        Assert.Contains(archive.Entries, entry => entry.FullName.Contains("/queryhost/DotnetEfCoreMcp.QueryHost.dll", StringComparison.Ordinal));
        Assert.Contains(archive.Entries, entry => entry.FullName.Contains("/skills/", StringComparison.Ordinal));
    }

    private static async Task<string> PackCoreAsync(string major, string output)
    {
        var repository = FindRepositoryRoot();
        var configuration = new DirectoryInfo(Path.GetDirectoryName(FixturePaths.CliOnlyServerDllPath)!).Name;
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = major == "10" ? repository : Path.Combine(repository, "eng", "sdk11"),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in (string[])
        [
            "pack", Path.Combine(repository, "src", "DotnetEfCoreMcp.Server", "DotnetEfCoreMcp.Server.csproj"),
            "--no-build", "-c", configuration, "-p:CliOnly=true", $"-p:EfCoreMajor={major}", "--nologo", "--output", output,
        ])
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        Assert.True(process.ExitCode == 0, await stdout + await stderr);
        return Directory.GetFiles(output, "*.nupkg").Single(path => !path.EndsWith(".symbols.nupkg", StringComparison.Ordinal));
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "dotnet-efcore-mcp.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("dotnet-efcore-mcp.slnx was not found above the test output directory.");
    }

    /// <summary>Packs each EF Core major once for the class and removes the output afterwards.</summary>
    public sealed class PackFixture : IDisposable
    {
        private readonly string _output = Path.Combine(AppContext.BaseDirectory, "TestData", "cli-pack-" + Guid.NewGuid().ToString("N"));
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<string>>> _packed = new();

        public Task<string> PackAsync(string major) =>
            _packed.GetOrAdd(major, key => new Lazy<Task<string>>(() => PackCoreAsync(key, _output))).Value;

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_output))
                {
                    Directory.Delete(_output, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }
}
