using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Multiplex.Web.Sites;
using Multiplex.Web.Auth;
using Multiplex.Web.SignIn;

namespace Multiplex.Web.Providers;

/// <summary>One provider Multiplex serves, built in or installed.</summary>
/// <param name="Provider">The provider itself.</param>
/// <param name="Assembly">The assembly whose tool classes it serves: a built-in provider's own, an installed one's folder assembly.</param>
/// <param name="Folder">Where an installed provider was loaded from; null for a built-in one.</param>
public sealed record LoadedProvider(IMultiplexProvider Provider, Assembly Assembly, string? Folder)
{
    public bool IsBuiltIn => Folder is null;

    /// <summary>An installed provider's folder name; a built-in provider's slugs.</summary>
    public string Name => Folder is null ? string.Join(", ", (Provider.Services ?? []).Select(s => s.Slug)) : Path.GetFileName(Folder);

    /// <summary>How a message names it.</summary>
    public string Description => IsBuiltIn ? $"built-in provider {Provider.GetType().Name}" : $"provider '{Name}' ({Folder})";
}

/// <summary>
/// Every provider Multiplex serves (#186). Each service comes from a provider: the built-in ones, named by
/// <c>[assembly: MultiplexProvider]</c> on Multiplex itself, and the installed ones, one per subfolder of
/// <c>Multiplex:Providers:Path</c>. Both kinds pass the same checks and are registered the same way.
/// </summary>
/// <remarks>
/// A built-in provider can be removed: its slug listed in <c>Multiplex:Providers:Disabled</c>, or in the
/// <c>Disabled</c> list of <c>providers.json</c> in the providers folder, where Remove-MultiplexProvider.ps1 records it
/// so that a deploy keeps it off. A provider that does not fit stops startup with a <see cref="ProviderException"/>
/// naming every problem.
/// </remarks>
public sealed class ProviderCatalog
{
    public const string Section = "Multiplex:Providers";

    /// <summary>The file in the providers folder that lists the built-in providers removed there.</summary>
    public const string SettingsFile = "providers.json";

    private readonly Dictionary<string, string> _iconFiles;

    private ProviderCatalog(IReadOnlyList<LoadedProvider> providers, IReadOnlyList<string> removed, string path)
    {
        Providers = providers;
        Removed = removed;
        Path = path;
        _iconFiles = providers.Where(p => !p.IsBuiltIn)
            .SelectMany(p => p.Provider.Services.Select(s => (s.Slug, File: IconPath(p.Folder!, s.IconFile!))))
            .ToDictionary(x => x.Slug, x => x.File, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The providers served, built-in ones first.</summary>
    public IReadOnlyList<LoadedProvider> Providers { get; }

    /// <summary>The slugs of the built-in providers that were removed.</summary>
    public IReadOnlyList<string> Removed { get; }

    /// <summary>The folder installed providers are loaded from.</summary>
    public string Path { get; }

    /// <summary>Every service served, in order.</summary>
    public IEnumerable<MultiplexService> Services => Providers.SelectMany(p => p.Provider.Services);

    /// <summary>The MCP address of every service: <c>/{slug}/mcp</c>.</summary>
    public IReadOnlyList<string> EndpointPaths => [.. Services.Select(s => $"/{s.Slug}/mcp")];

    /// <summary>The full path of an installed service's icon; null for a built-in service, whose icon is in wwwroot.</summary>
    public string? IconFileOf(string slug) => _iconFiles.GetValueOrDefault(slug);

    /// <summary>The installed services' icons, by slug.</summary>
    public IReadOnlyDictionary<string, string> InstalledIcons => _iconFiles;

    /// <summary>Finds, loads and checks every provider. Throws <see cref="ProviderException"/> when any does not fit.</summary>
    public static ProviderCatalog Load(IConfiguration configuration, Assembly builtIn)
    {
        var path = configuration[$"{Section}:Path"] is { Length: > 0 } configured
            ? System.IO.Path.GetFullPath(configured)
            : System.IO.Path.Combine(AppContext.BaseDirectory, "providers");
        var problems = new List<string>();

        var disabled = new HashSet<string>(configuration.GetSection($"{Section}:Disabled").Get<string[]>() ?? [], StringComparer.OrdinalIgnoreCase);
        disabled.UnionWith(ReadDisabled(path, problems));

        var builtIns = CreateProviders(builtIn, folder: null, problems, out _);
        var builtInSlugs = builtIns.SelectMany(p => p.Provider.Services.Select(s => s.Slug)).ToHashSet(StringComparer.Ordinal);
        problems.AddRange(CheckEndpoints(builtIn, builtInSlugs, "Multiplex itself"));
        var removed = builtIns.Where(p => p.Provider.Services.Any(s => disabled.Contains(s.Slug))).ToList();

        var providers = builtIns.Except(removed).ToList();
        if (Directory.Exists(path))
        {
            foreach (var folder in Directory.GetDirectories(path).Where(f => !System.IO.Path.GetFileName(f).StartsWith('.')).Order(StringComparer.Ordinal))
            {
                providers.AddRange(LoadFolder(folder, problems));
            }
        }

        foreach (var provider in providers) problems.AddRange(Check(provider).Select(p => $"{provider.Description}: {p}"));
        problems.AddRange(Duplicates(providers));

        if (problems.Count > 0) throw Failure(problems);
        return new ProviderCatalog(providers, [.. removed.SelectMany(p => p.Provider.Services.Select(s => s.Slug))], path);
    }

    /// <summary>A catalog of exactly these providers, for tests of what only a built server can check.</summary>
    internal static ProviderCatalog For(IReadOnlyList<LoadedProvider> providers) => new(providers, [], "");

    /// <summary>Every problem <see cref="Load"/> finds in one provider on its own.</summary>
    internal static IEnumerable<string> ProblemsOf(LoadedProvider provider) => Check(provider);

    /// <summary>Every slug and tool name that more than one of <paramref name="providers"/> serves.</summary>
    internal static IEnumerable<string> DuplicatesOf(IReadOnlyList<LoadedProvider> providers) => Duplicates(providers);

    /// <summary>
    /// What only the built server can show: each service's sign-in definition is created (from DI, so it may need
    /// what its provider registered) and signs in to that service's slug, and every tool can be created. With
    /// <paramref name="hostedServices"/>, the background services are created too, as starting the server would.
    /// </summary>
    public IEnumerable<string> ServiceProblems(IServiceProvider services, bool hostedServices = false)
    {
        var problems = new List<string>();
        IReadOnlyList<ISiteSignInDefinition>? definitions = null;
        try
        {
            definitions = [.. services.GetServices<ISiteSignInDefinition>()];
        }
        catch (Exception e)
        {
            problems.Add($"a sign-in definition cannot be created, so the server cannot start: {Innermost(e).Message}");
        }
        foreach (var provider in definitions is null ? [] : Providers)
        {
            foreach (var service in provider.Provider.Services.Where(s => s.SignIn is not null))
            {
                // The catalog registers every named definition itself, so only its slug can be wrong here. (A host that
                // replaces a definition, as the tests do with a stub for the same site, is not a provider's mistake.)
                var definition = definitions!.FirstOrDefault(d => d.GetType() == service.SignIn);
                if (definition is not null && !string.Equals(definition.Slug, service.Slug, StringComparison.Ordinal))
                {
                    problems.Add($"{provider.Description}: service '{service.Slug}': its sign-in definition signs in to '{definition.Slug}', not '{service.Slug}'");
                }
            }
        }
        try
        {
            _ = services.GetServices<ModelContextProtocol.Server.McpServerTool>().ToList();
        }
        catch (Exception e)
        {
            problems.Add($"a tool cannot be created, so the server cannot start: {Innermost(e).Message}");
        }
        if (hostedServices)
        {
            try
            {
                _ = services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().ToList();
            }
            catch (Exception e)
            {
                problems.Add($"a background service cannot be created, so the server cannot start: {Innermost(e).Message}");
            }
        }
        return problems;
    }

    /// <summary>Throws <see cref="ProviderException"/> naming every <see cref="ServiceProblems"/>.</summary>
    public void Verify(IServiceProvider services, bool hostedServices = false)
    {
        var problems = ServiceProblems(services, hostedServices).ToList();
        if (problems.Count > 0) throw Failure(problems);
    }

    private static ProviderException Failure(IEnumerable<string> problems) => new(
        $"Multiplex cannot start: a provider does not fit.{Environment.NewLine}" + string.Join(Environment.NewLine, problems.Select(p => $"- {p}")));

    private static Exception Innermost(Exception e)
    {
        while (e.InnerException is not null) e = e.InnerException;
        return e;
    }

    /// <summary>
    /// Registers every service's sign-in, its sign-in definition, what the provider registers itself, and its tools:
    /// one registration per provider, of the tool classes in its assembly that serve its slugs.
    /// </summary>
    public void Register(IServiceCollection services, IConfiguration configuration, MultiplexAuthBuilder auth, SiteSignInBuilder signIn,
        IMcpServerBuilder mcp)
    {
        // What every provider may take from the host, whichever providers are served (IMultiplexProvider.Register).
        services.AddMultiplexDataProtection();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ConfirmTokens>();
        foreach (var provider in Providers)
        {
            var slugs = provider.Provider.Services.Select(s => s.Slug).ToHashSet(StringComparer.Ordinal);
            foreach (var service in provider.Provider.Services)
            {
                auth.RequireAuthFor(service.Slug, service.DisplayName, service.NeedsSiteAccount, service.WebsiteUrl, service.Stage, service.Warning);
                if (service.SignIn is { } definition) signIn.AddSite(definition);
            }
            provider.Provider.Register(services, configuration);
            mcp.WithTools(ProviderRules.ToolTypes(TypesOf(provider.Assembly, [])).Where(t => t.Slug is not null && slugs.Contains(t.Slug)).Select(t => t.Type));
        }
    }

    /// <summary>What <c>--check-providers</c> prints: every provider served, and every built-in one removed.</summary>
    public string Report()
    {
        var report = new StringBuilder($"Providers (installed ones from {Path}):").AppendLine();
        foreach (var provider in Providers)
        {
            var services = string.Join(", ", provider.Provider.Services.Select(s => s.Stage == ServiceStage.Beta ? $"{s.Slug} (Beta)" : s.Slug));
            report.AppendLine(provider.IsBuiltIn ? $"  built in: {services}" : $"  installed '{provider.Name}': {services}");
        }
        foreach (var slug in Removed) report.AppendLine($"  removed: {slug}");
        return report.ToString().TrimEnd();
    }

    private static IEnumerable<string> ReadDisabled(string path, List<string> problems)
    {
        var file = System.IO.Path.Combine(path, SettingsFile);
        if (!File.Exists(file)) return [];
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("Its top level is not an object.");
            return document.RootElement.TryGetProperty("Disabled", out var list) && list.ValueKind == JsonValueKind.Array
                ? [.. list.EnumerateArray().Select(e => e.GetString()).OfType<string>()]
                : [];
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            problems.Add($"{file} cannot be read: {e.Message} It is {{ \"Disabled\": [ \"<slug>\", ... ] }}.");
            return [];
        }
    }

    /// <summary>One installed provider folder: exactly one built provider, its dotnet publish output.</summary>
    private static IEnumerable<LoadedProvider> LoadFolder(string folder, List<string> problems)
    {
        var name = $"provider folder '{System.IO.Path.GetFileName(folder)}' ({folder})";
        var deps = Directory.GetFiles(folder, "*.deps.json");
        if (deps.Length != 1)
        {
            problems.Add(deps.Length == 0
                ? $"{name}: it has no *.deps.json; a provider folder holds one built provider (its dotnet publish output)"
                : $"{name}: it has {deps.Length} *.deps.json files ({string.Join(", ", deps.Select(System.IO.Path.GetFileName).Order(StringComparer.Ordinal))}); " +
                  "a provider folder holds one built provider");
            return [];
        }
        var main = deps[0][..^".deps.json".Length] + ".dll";
        if (!File.Exists(main))
        {
            problems.Add($"{name}: {System.IO.Path.GetFileName(deps[0])} has no {System.IO.Path.GetFileName(main)} beside it");
            return [];
        }

        var versionProblems = new List<string>();
        try
        {
            var references = ProviderAssemblies.ReferencesOf(main);
            if (!references.Any(r => string.Equals(r.Name, "Multiplex.Hosting", StringComparison.OrdinalIgnoreCase)))
            {
                versionProblems.Add("it does not reference Multiplex.Hosting, so it names no provider");
            }
            foreach (var reference in references.Where(r => r.Name is not null && ProviderRules.IsShared(r.Name)))
            {
                var host = ProviderAssemblies.HostVersionOf(reference.Name!);
                var problem = host is null
                    ? $"it needs {reference.Name}, which this Multiplex does not have"
                    : ProviderRules.VersionProblem(reference.Name!, host, reference.Version ?? new Version(0, 0));
                if (problem is not null) versionProblems.Add(problem);
            }
        }
        catch (Exception e) when (e is BadImageFormatException or InvalidOperationException)
        {
            versionProblems.Add($"{System.IO.Path.GetFileName(main)} is not a .NET assembly");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            versionProblems.Add($"{System.IO.Path.GetFileName(main)} cannot be read: {e.Message}");
        }
        if (versionProblems.Count > 0)
        {
            problems.AddRange(versionProblems.Select(p => $"{name}: {p}"));
            return [];
        }

        Assembly assembly;
        try
        {
            assembly = ProviderAssemblies.Load(main);
        }
        catch (Exception e) when (e is ProviderException or FileLoadException or BadImageFormatException or IOException or UnauthorizedAccessException)
        {
            problems.Add($"{name}: {e.Message}");
            return [];
        }

        var providers = CreateProviders(assembly, folder, problems, out var named);
        if (!named)
        {
            problems.Add($"{name}: {assembly.GetName().Name} names no provider; add [assembly: MultiplexProvider(typeof(YourProvider))]");
        }
        return providers;
    }

    /// <summary>Creates each provider an assembly names with <see cref="MultiplexProviderAttribute"/>.</summary>
    private static List<LoadedProvider> CreateProviders(Assembly assembly, string? folder, List<string> problems, out bool named)
    {
        var where = folder is null ? "Multiplex itself" : $"provider folder '{System.IO.Path.GetFileName(folder)}' ({folder})";
        var attributes = assembly.GetCustomAttributes<MultiplexProviderAttribute>().ToList();
        named = attributes.Count > 0;
        var providers = new List<LoadedProvider>();
        foreach (var type in attributes.Select(a => a.ProviderType))
        {
            if (!typeof(IMultiplexProvider).IsAssignableFrom(type))
            {
                problems.Add($"{where}: {type.FullName} does not implement IMultiplexProvider");
                continue;
            }
            try
            {
                // A built-in provider's tools are in its OWN assembly: its host piece may be a project of its own
                // (services/<Name>/, #83) that Multiplex names but does not contain. An installed provider's stay in
                // the assembly its folder installed, whatever type its attribute names.
                providers.Add(new LoadedProvider((IMultiplexProvider)Activator.CreateInstance(type)!,
                    folder is null ? type.Assembly : assembly, folder));
            }
            catch (Exception e) when (e is MissingMethodException or TargetInvocationException or MemberAccessException)
            {
                problems.Add($"{where}: {type.FullName} could not be created: {(e.InnerException ?? e).Message}");
            }
        }
        return providers;
    }

    /// <summary>Everything one provider must satisfy on its own.</summary>
    private static IEnumerable<string> Check(LoadedProvider provider)
    {
        var services = provider.Provider.Services ?? [];
        if (services.Count == 0) yield return "it declares no service";
        var slugs = services.Select(s => s.Slug).ToHashSet(StringComparer.Ordinal);

        foreach (var service in services)
        {
            // The same rules a registration enforces, checked here so every problem is reported at once.
            string? registration = null;
            try
            {
                new MultiplexAuthBuilder(new ServiceCollection()).RequireAuthFor(service.Slug, service.DisplayName, service.NeedsSiteAccount,
                    service.WebsiteUrl, service.Stage, service.Warning);
            }
            catch (ArgumentException e)
            {
                registration = $"service '{service.Slug}': {e.Message.Split(" (Parameter")[0]}";
            }
            if (registration is not null) yield return registration;
            if (string.IsNullOrWhiteSpace(service.WebsiteUrl)) yield return $"service '{service.Slug}' names no website";

            if (service.NeedsSiteAccount && service.SignIn is null)
                yield return $"service '{service.Slug}' acts on a site account but names no sign-in definition (SignIn)";
            if (!service.NeedsSiteAccount && service.SignIn is not null)
                yield return $"service '{service.Slug}' acts for no one, so it takes no sign-in definition";
            if (service.SignIn is { } signIn && !(typeof(ISiteSignInDefinition).IsAssignableFrom(signIn) && signIn is { IsClass: true, IsAbstract: false }))
                yield return $"service '{service.Slug}': {signIn.FullName} is not an ISiteSignInDefinition class";

            if (!provider.IsBuiltIn && IconProblem(provider.Folder!, service) is { } icon) yield return icon;
        }

        if (provider.IsBuiltIn) yield break;
        foreach (var problem in CheckEndpoints(provider.Assembly, slugs, "it")) yield return problem;
        foreach (var (type, slug) in ProviderRules.ToolTypes(TypesOf(provider.Assembly, [])).Where(t => t.Slug is not null && slugs.Contains(t.Slug)))
        {
            foreach (var name in ProviderRules.ToolNames(type))
            {
                if (ProviderRules.ToolNameProblem(slug!, name) is { } problem) yield return problem;
            }
        }
    }

    /// <summary>Every tool class serves a slug, and only one the provider declares.</summary>
    private static IEnumerable<string> CheckEndpoints(Assembly assembly, IReadOnlySet<string> slugs, string who)
    {
        var loadProblems = new List<string>();
        var types = TypesOf(assembly, loadProblems);
        foreach (var problem in loadProblems) yield return $"{(who == "it" ? "" : who + ": ")}{problem}".TrimStart();
        foreach (var (type, slug) in ProviderRules.ToolTypes(types))
        {
            if (slug is null) yield return $"{(who == "it" ? "its" : who + "'s")} tool class {type.FullName} names no [McpEndpoint]";
            else if (!slugs.Contains(slug)) yield return $"{who} serves '{slug}', which it does not declare ({type.FullName})";
        }
    }

    /// <summary>An installed service's icon: a PNG inside its provider's folder.</summary>
    private static string? IconProblem(string folder, MultiplexService service)
    {
        if (string.IsNullOrWhiteSpace(service.IconFile)) return $"service '{service.Slug}' names no icon (IconFile)";
        var file = IconPath(folder, service.IconFile);
        var root = System.IO.Path.GetFullPath(folder) + System.IO.Path.DirectorySeparatorChar;
        if (!file.StartsWith(root, StringComparison.Ordinal) || !File.Exists(file))
            return $"service '{service.Slug}': its icon '{service.IconFile}' is not in its folder";
        Span<byte> header = stackalloc byte[8];
        using var stream = File.OpenRead(file);
        if (stream.ReadAtLeast(header, 8, throwOnEndOfStream: false) != 8 || !header.SequenceEqual(PngSignature))
            return $"service '{service.Slug}': its icon '{service.IconFile}' is not a PNG";
        // ChatGPT takes an uploaded icon of at most 10 KB (#138), and the same file is the one uploaded there.
        return stream.Length > MaxIconBytes ? $"service '{service.Slug}': its icon '{service.IconFile}' is over 10 KB ({stream.Length} bytes)" : null;
    }

    private const int MaxIconBytes = 10 * 1024;

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static string IconPath(string folder, string iconFile) => System.IO.Path.GetFullPath(System.IO.Path.Combine(folder, iconFile));

    /// <summary>No slug, and no tool name, may come from two providers.</summary>
    private static IEnumerable<string> Duplicates(IReadOnlyList<LoadedProvider> providers)
    {
        foreach (var group in providers.SelectMany(p => (p.Provider.Services ?? []).Select(s => (s.Slug, p)))
                     .GroupBy(x => x.Slug, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            yield return $"'{group.Key}' is served by more than one provider: {string.Join(" and ", group.Select(x => x.p.Description))}";
        }
        // A tool name is global to the MCP server, whichever endpoint lists it: two would clash.
        foreach (var group in providers.SelectMany(p => ToolsOf(p).Select(name => (Name: name, p)))
                     .GroupBy(x => x.Name, StringComparer.Ordinal).Where(g => g.Select(x => x.p).Distinct().Count() > 1))
        {
            yield return $"tool '{group.Key}' is served by more than one provider: {string.Join(" and ", group.Select(x => x.p.Description).Distinct())}";
        }
    }

    /// <summary>The names of the tools a provider serves: those of its assembly's tool classes for its own slugs.</summary>
    private static IEnumerable<string> ToolsOf(LoadedProvider provider)
    {
        var slugs = (provider.Provider.Services ?? []).Select(s => s.Slug).ToHashSet(StringComparer.Ordinal);
        return ProviderRules.ToolTypes(TypesOf(provider.Assembly, [])).Where(t => t.Slug is not null && slugs.Contains(t.Slug))
            .SelectMany(t => t.Type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(m => (Method: m, Attribute: m.GetCustomAttribute<ModelContextProtocol.Server.McpServerToolAttribute>()))
                .Where(x => x.Attribute is not null)
                .Select(x => x.Attribute!.Name ?? x.Method.Name));
    }

    /// <summary>An assembly's types; a type that cannot load is reported, not thrown.</summary>
    private static IReadOnlyList<Type> TypesOf(Assembly assembly, List<string> problems)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            problems.AddRange(e.LoaderExceptions.OfType<Exception>().Select(x => x.Message).Distinct().Take(3)
                .Select(m => $"some of its types cannot load: {m}"));
            return [.. e.Types.OfType<Type>()];
        }
    }
}
