using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;

namespace Multiplex.Web.Providers;

/// <summary>
/// Loads an installed provider's assembly into the default load context, with one dependency resolver per provider
/// folder. The default context looks in Multiplex's own files first, so the host's copy of every library it has
/// wins; a provider's folder only supplies what Multiplex lacks (#186).
/// </summary>
internal static class ProviderAssemblies
{
    private static readonly Lock Gate = new();
    private static readonly List<AssemblyDependencyResolver> Resolvers = [];
    private static readonly HashSet<string> Folders = new(StringComparer.Ordinal);
    private static bool _hooked;

    /// <summary>The name and version of each assembly <paramref name="path"/> references, read without loading it.</summary>
    public static IReadOnlyList<AssemblyName> ReferencesOf(string path)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        return [.. metadata.AssemblyReferences.Select(h => metadata.GetAssemblyReference(h).GetAssemblyName())];
    }

    /// <summary>The version of <paramref name="name"/> this Multiplex runs with, or null when it has none.</summary>
    public static Version? HostVersionOf(string name)
    {
        try
        {
            return AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(name)).GetName().Version;
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Loads the provider's main assembly. Loading the same file again (a second host in one process, as in tests)
    /// returns the assembly already loaded; another file of the same name is refused.
    /// </summary>
    public static Assembly Load(string mainPath)
    {
        var full = Path.GetFullPath(mainPath);
        var name = AssemblyName.GetAssemblyName(full).Name;
        lock (Gate)
        {
            var loaded = AssemblyLoadContext.Default.Assemblies.FirstOrDefault(a =>
                string.Equals(a.GetName().Name, name, StringComparison.OrdinalIgnoreCase));
            if (loaded is not null)
            {
                return string.Equals(loaded.Location, full, StringComparison.Ordinal)
                    ? loaded
                    : throw new ProviderException($"an assembly named {name} is already loaded from {loaded.Location}");
            }

            if (Folders.Add(Path.GetDirectoryName(full)!)) Resolvers.Add(new AssemblyDependencyResolver(full));
            if (!_hooked)
            {
                AssemblyLoadContext.Default.Resolving += Resolve;
                AssemblyLoadContext.Default.ResolvingUnmanagedDll += ResolveNative;
                _hooked = true;
            }
            return AssemblyLoadContext.Default.LoadFromAssemblyPath(full);
        }
    }

    /// <summary>Called only for what the default context could not find in Multiplex's own files.</summary>
    private static Assembly? Resolve(AssemblyLoadContext context, AssemblyName name)
    {
        AssemblyDependencyResolver[] resolvers;
        lock (Gate) resolvers = [.. Resolvers];
        foreach (var resolver in resolvers)
        {
            if (resolver.ResolveAssemblyToPath(name) is { } path) return context.LoadFromAssemblyPath(path);
        }
        return null;
    }

    private static nint ResolveNative(Assembly assembly, string name)
    {
        AssemblyDependencyResolver[] resolvers;
        lock (Gate) resolvers = [.. Resolvers];
        foreach (var resolver in resolvers)
        {
            if (resolver.ResolveUnmanagedDllToPath(name) is { } path) return System.Runtime.InteropServices.NativeLibrary.Load(path);
        }
        return 0;
    }
}
