// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Loader;

namespace SamplesIntegrationTests.Infrastructure;

/// <summary>
/// Loads sample AppHost assemblies so their dependencies resolve from the AppHost's own deps.json.
/// </summary>
/// <remarks>
/// File-based AppHosts are built next to the test assembly but aren't project references, so their
/// dependencies aren't in the test's deps.json. Without this, a dependency with platform-specific
/// assets (such as Microsoft.Data.SqlClient) would load its platform-neutral stub from the output
/// directory unless another sample's AppHost project happened to reference it.
/// </remarks>
internal static class AppHostAssemblyLoader
{
    private static readonly ConcurrentDictionary<string, AssemblyDependencyResolver> s_resolvers = new(StringComparer.OrdinalIgnoreCase);

    static AppHostAssemblyLoader()
    {
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            foreach (var resolver in s_resolvers.Values)
            {
                if (resolver.ResolveAssemblyToPath(name) is { } path)
                {
                    return context.LoadFromAssemblyPath(path);
                }
            }

            // Same probing as Assembly.LoadFrom: an assembly next to the AppHost in the output directory.
            var candidate = Path.Combine(AppContext.BaseDirectory, $"{name.Name}.dll");
            return File.Exists(candidate) ? context.LoadFromAssemblyPath(candidate) : null;
        };
    }

    public static Assembly Load(string appHostAssemblyPath)
    {
        var fullPath = Path.GetFullPath(appHostAssemblyPath, AppContext.BaseDirectory);
        s_resolvers.GetOrAdd(fullPath, path => new AssemblyDependencyResolver(path));
        return AssemblyLoadContext.Default.LoadFromAssemblyPath(fullPath);
    }
}
