// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Reflection;
using System.Runtime.Loader;

namespace SamplesIntegrationTests.Infrastructure;

/// <summary>
/// Loads sample AppHost assemblies along with the platform-specific assets their deps.json selects.
/// </summary>
/// <remarks>
/// File-based AppHosts are built next to the test assembly but aren't project references, so their
/// dependencies aren't in the test's deps.json and the test host resolves them from the output directory.
/// For a package with platform-specific assets (such as Microsoft.Data.SqlClient) that's the
/// platform-neutral stub, which throws <see cref="PlatformNotSupportedException"/>. Loading the asset
/// the AppHost's deps.json selects first means later references bind to it instead.
/// </remarks>
internal static class AppHostAssemblyLoader
{
    private static readonly HashSet<string> s_trustedAssemblies = new(
        ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(Path.GetFileNameWithoutExtension)!,
        StringComparer.OrdinalIgnoreCase);

    private static readonly Lock s_lock = new();

    static AppHostAssemblyLoader()
    {
        // The test executable's deps.json doesn't list the AppHosts' dependencies, so fall back to the
        // output directory they're copied into (VSTest's testhost used to probe it for us).
        AssemblyLoadContext.Default.Resolving += static (context, name) =>
        {
            var candidate = Path.Combine(AppContext.BaseDirectory, $"{name.Name}.dll");
            return File.Exists(candidate) ? context.LoadFromAssemblyPath(candidate) : null;
        };
    }

    public static Assembly Load(string appHostAssemblyPath)
    {
        var fullPath = Path.GetFullPath(appHostAssemblyPath, AppContext.BaseDirectory);
        var runtimesDirectory = Path.Combine(AppContext.BaseDirectory, "runtimes");

        if (Directory.Exists(runtimesDirectory))
        {
            var resolver = new AssemblyDependencyResolver(fullPath);

            lock (s_lock)
            {
                var loaded = AssemblyLoadContext.Default.Assemblies.Select(a => a.GetName().Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var name in Directory.EnumerateFiles(runtimesDirectory, "*.dll", SearchOption.AllDirectories)
                    .Select(Path.GetFileNameWithoutExtension).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (name is null || s_trustedAssemblies.Contains(name) || loaded.Contains(name))
                    {
                        continue;
                    }

                    if (resolver.ResolveAssemblyToPath(new AssemblyName(name)) is { } path
                        && path.StartsWith(runtimesDirectory, StringComparison.OrdinalIgnoreCase))
                    {
                        AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
                    }
                }
            }
        }

        return AssemblyLoadContext.Default.LoadFromAssemblyPath(fullPath);
    }
}
