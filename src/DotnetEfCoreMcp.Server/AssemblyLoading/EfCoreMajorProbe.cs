using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace DotnetEfCoreMcp.Server.AssemblyLoading;

/// <summary>Reads the EF Core major a compiled target was built against without loading it, so a target
/// for another major can be handed to the matching build of this server instead of failing to load.</summary>
internal static class EfCoreMajorProbe
{
    internal static int ServerMajor => typeof(DbContext).Assembly.GetName().Version!.Major;

    internal static bool IsForeign(string assemblyPath) => Find(assemblyPath) is { } major && major != ServerMajor;

    internal static int? Find(string assemblyPath)
    {
        var depsPath = Path.ChangeExtension(assemblyPath, ".deps.json");
        if (File.Exists(depsPath))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(depsPath));
                if (document.RootElement.TryGetProperty("libraries", out var libraries))
                {
                    var majors = libraries.EnumerateObject()
                        .Where(p => p.Name.StartsWith("Microsoft.EntityFrameworkCore/", StringComparison.OrdinalIgnoreCase))
                        .Select(p => Version.TryParse(p.Name[(p.Name.IndexOf('/') + 1)..].Split('-')[0], out var version) ? version.Major : (int?)null)
                        .Where(major => major.HasValue).Distinct().ToArray();
                    if (majors.Length == 1)
                    {
                        return majors[0];
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }

        try
        {
            var path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(assemblyPath))!, "Microsoft.EntityFrameworkCore.dll");
            return File.Exists(path) ? AssemblyName.GetAssemblyName(path).Version?.Major : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return null;
        }
    }
}
