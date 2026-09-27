using System.Runtime.InteropServices;
using ClrDebug;

namespace DotnetDebug.Mcp.Debugging;

/// <summary>
/// Locates and loads the native <c>dbgshim.dll</c> that ships with the
/// <c>Microsoft.Diagnostics.DbgShim.win-x64</c> package, then hands back a
/// <see cref="DbgShim"/> wrapper. The native asset can live next to the app
/// (under <c>runtimes/win-x64/native</c>) or in the NuGet package cache, so we
/// search both.
/// </summary>
internal static class DbgShimLoader
{
    private const string PackageId = "microsoft.diagnostics.dbgshim.win-x64";

    private static DbgShim? s_instance;
    private static readonly object s_gate = new();

    /// <summary>Loads dbgshim once per process and returns a shared wrapper.</summary>
    public static DbgShim Load()
    {
        lock (s_gate)
        {
            if (s_instance is not null)
                return s_instance;

            var path = FindDbgShim()
                ?? throw new FileNotFoundException(
                    "dbgshim.dll not found. Ensure the Microsoft.Diagnostics.DbgShim.win-x64 package is restored.");

            var handle = NativeLibrary.Load(path);
            s_instance = new DbgShim(handle);
            return s_instance;
        }
    }

    private static string? FindDbgShim()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(baseDir, "runtimes", "win-x64", "native", "dbgshim.dll"),
            Path.Combine(baseDir, "dbgshim.dll"),
        };

        foreach (var root in NuGetPackageRoots())
        {
            var pkgDir = Path.Combine(root, PackageId);
            if (!Directory.Exists(pkgDir))
                continue;

            // Highest installed version wins.
            foreach (var versionDir in Directory.EnumerateDirectories(pkgDir)
                         .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add(Path.Combine(versionDir, "runtimes", "win-x64", "native", "dbgshim.dll"));
            }
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    private static IEnumerable<string> NuGetPackageRoots()
    {
        var overridden = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (!string.IsNullOrEmpty(overridden))
            yield return overridden;

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(userProfile))
            yield return Path.Combine(userProfile, ".nuget", "packages");
    }
}
