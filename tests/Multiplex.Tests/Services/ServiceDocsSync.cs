using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Multiplex.Tests.Services;

/// <summary>One place where a service's AI-facing text breaks the one-Docs-class rule (#305).</summary>
internal sealed record DocsViolation(string File, int Line, string Message)
{
    public override string ToString() => $"{File}:{Line}: {Message}";
}

/// <summary>
/// Reads service source as Roslyn syntax trees and finds AI-facing text that does not come from the service's
/// <c>&lt;Service&gt;Docs</c> class: a <c>[Description(...)]</c> argument or a <c>[Parameter(HelpMessage = ...)]</c>
/// value that is not a member of a type named <c>*Docs</c> (directly, or through a <c>using X = ...Docs</c> alias),
/// a public constant of a Docs class that no [Description] or HelpMessage outside its own file uses, and a <c>*Docs</c>
/// class a host keeps for itself (nested, or outside <c>services/&lt;Name&gt;/src/&lt;Name&gt;/&lt;Name&gt;Docs.cs</c>, or its
/// <c>&lt;Name&gt;.Multiplex</c> project when the service has no client library).
/// </summary>
internal static class ServiceDocsSync
{
    private const string Suffix = "Docs";

    /// <summary>The service source the rule covers: every .cs under services/*/src and src/Multiplex.Web/Services.</summary>
    public static IEnumerable<string> SourceFiles(string repoRoot)
    {
        var roots = Directory.EnumerateDirectories(Path.Combine(repoRoot, "services"))
            .Select(service => Path.Combine(service, "src"))
            .Append(Path.Combine(repoRoot, "src", "Multiplex.Web", "Services"))
            .Where(Directory.Exists);
        return roots
            .SelectMany(root => Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            .Select(file => Relative(repoRoot, file))
            .Where(file => !file.Split('/').Any(part => part is "obj" or "bin"))
            .Order(StringComparer.Ordinal);
    }

    public static string Relative(string repoRoot, string file) =>
        Path.GetRelativePath(repoRoot, file).Replace('\\', '/');

    /// <summary>
    /// Every place a file puts AI-facing text: the first positional argument of a <c>[Description]</c> and the
    /// <c>HelpMessage</c> of a <c>[Parameter]</c>, however the attribute is named (qualified, with or without its
    /// <c>Attribute</c> suffix, or through a using alias).
    /// </summary>
    private static IEnumerable<(string What, ExpressionSyntax Value)> TextSlots(CompilationUnitSyntax root, IReadOnlyDictionary<string, string> aliases)
    {
        foreach (var attribute in root.DescendantNodes().OfType<AttributeSyntax>())
        {
            var arguments = attribute.ArgumentList?.Arguments ?? default;
            switch (AttributeName(attribute, aliases))
            {
                case "Description":
                    if (arguments.FirstOrDefault(a => a.NameEquals is null) is { } text)
                        yield return ("[Description]", text.Expression);
                    break;
                case "Parameter":
                    if (arguments.FirstOrDefault(a => a.NameEquals?.Name.Identifier.ValueText == "HelpMessage") is { } help)
                        yield return ("HelpMessage", help.Expression);
                    break;
            }
        }
    }

    /// <summary>Description and HelpMessage values in <paramref name="source"/> that are not a Docs member.</summary>
    public static IReadOnlyList<DocsViolation> FindInlineText(string file, string source)
    {
        var root = Parse(file, source);
        var aliases = Aliases(root);
        return TextSlots(root, aliases)
            .Where(slot => DocsMember(slot.Value, aliases) is null)
            .Select(slot => new DocsViolation(file, Line(slot.Value),
                $"{slot.What} is {Describe(slot.Value)}, not a member of the service's *Docs class."))
            .ToList();
    }

    /// <summary>
    /// Public constants of a <c>*Docs</c> class that no <c>[Description]</c> or <c>HelpMessage</c> in another file of
    /// <paramref name="sources"/> uses. A fragment only composed into other constants is private, so it is not listed.
    /// </summary>
    public static IReadOnlyList<DocsViolation> FindUnusedDocs(IReadOnlyDictionary<string, string> sources)
    {
        var trees = sources.ToDictionary(s => s.Key, s => Parse(s.Key, s.Value));

        var used = new HashSet<(string File, string Type, string Member)>();
        foreach (var (file, root) in trees)
        {
            var aliases = Aliases(root);
            foreach (var (_, value) in TextSlots(root, aliases))
            {
                if (DocsMember(value, aliases) is { } member)
                    used.Add((file, member.Type, member.Member));
            }
        }

        var violations = new List<DocsViolation>();
        foreach (var (file, root) in trees)
        {
            foreach (var docs in DocsClasses(root))
            {
                var type = docs.Identifier.ValueText;
                var constants = docs.Members.OfType<FieldDeclarationSyntax>()
                    .Where(f => f.Modifiers.Any(SyntaxKind.ConstKeyword) && f.Modifiers.Any(SyntaxKind.PublicKeyword))
                    .SelectMany(f => f.Declaration.Variables);
                foreach (var variable in constants)
                {
                    var name = variable.Identifier.ValueText;
                    if (used.Any(u => u.Type == type && u.Member == name && u.File != file)) continue;
                    violations.Add(new DocsViolation(file, Line(variable),
                        $"{type}.{name} is never used by a [Description] or HelpMessage outside its own file: use it, " +
                        "make it private if it is only part of another text, or remove it."));
                }
            }
        }
        return violations;
    }

    /// <summary>
    /// <c>*Docs</c> classes a host could use to keep its own text: one that is nested, or declared anywhere but
    /// <c>services/&lt;Name&gt;/src/&lt;Name&gt;/&lt;Name&gt;Docs.cs</c> (the service's client library, or its Multiplex project when it has no client library); and a
    /// <c>[Description]</c> or <c>HelpMessage</c> naming a <c>*Docs</c> type that no such file declares.
    /// </summary>
    public static IReadOnlyList<DocsViolation> FindMisplacedDocs(IReadOnlyDictionary<string, string> sources)
    {
        var trees = sources.ToDictionary(s => s.Key, s => Parse(s.Key, s.Value));
        var violations = new List<DocsViolation>();
        var declared = new HashSet<string>(StringComparer.Ordinal);
        var withClientLibrary = sources.Keys
            .Select(file => file.Split('/'))
            .Where(parts => parts is ["services", var service, "src", var library, ..] && library == service && parts.Length >= 5)
            .Select(parts => parts[1])
            .ToHashSet(StringComparer.Ordinal);

        foreach (var (file, root) in trees)
        {
            foreach (var docs in DocsClasses(root))
            {
                var type = docs.Identifier.ValueText;
                if (docs.Parent is TypeDeclarationSyntax)
                    violations.Add(new DocsViolation(file, Line(docs),
                        $"{type} is nested in another type: a service's descriptions live in one top-level <Service>Docs class."));
                else if (!IsClientLibraryDocsFile(file, type, withClientLibrary))
                    violations.Add(new DocsViolation(file, Line(docs),
                        $"{type} is not the service's client-library Docs class: move its text to " +
                        "services/<Name>/src/<Name>/<Name>Docs.cs (or services/<Name>/src/<Name>.Multiplex/<Name>Docs.cs when the " +
                        "service has no client library)."));
                else
                    declared.Add(type);
            }
        }

        foreach (var (file, root) in trees)
        {
            var aliases = Aliases(root);
            foreach (var (what, value) in TextSlots(root, aliases))
            {
                if (DocsMember(value, aliases) is { } member && !declared.Contains(member.Type))
                    violations.Add(new DocsViolation(file, Line(value),
                        $"{what} uses {member.Type}, which is not a service's client-library Docs class."));
            }
        }
        return violations;
    }

    /// <summary>
    /// <c>services/Delta/src/Delta/DeltaDocs.cs</c> declaring <c>DeltaDocs</c>. A service with no client library
    /// (no <c>services/&lt;Name&gt;/src/&lt;Name&gt;/</c> project, only its Multiplex host) keeps it in that host
    /// instead: <c>services/LinkedIn/src/LinkedIn.Multiplex/LinkedInDocs.cs</c>.
    /// </summary>
    private static bool IsClientLibraryDocsFile(string file, string type, IReadOnlySet<string> withClientLibrary)
    {
        var parts = file.Split('/');
        return parts is ["services", var service, "src", var library, var name]
            && (library == service || (library == service + ".Multiplex" && !withClientLibrary.Contains(service)))
            && type == service + Suffix
            && name == type + ".cs";
    }

    private static IEnumerable<ClassDeclarationSyntax> DocsClasses(CompilationUnitSyntax root) =>
        root.DescendantNodes().OfType<ClassDeclarationSyntax>().Where(c => IsDocsName(c.Identifier.ValueText));

    private static CompilationUnitSyntax Parse(string file, string source) =>
        CSharpSyntaxTree.ParseText(source, path: file).GetCompilationUnitRoot();

    private static int Line(SyntaxNode node) => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    /// <summary><c>Docs.X</c> or <c>Some.Namespace.ServiceDocs.X</c>, resolved through a using alias, else null.</summary>
    private static (string Type, string Member)? DocsMember(ExpressionSyntax value, IReadOnlyDictionary<string, string> aliases)
    {
        if (value is not MemberAccessExpressionSyntax access) return null;
        var type = access.Expression switch
        {
            IdentifierNameSyntax id => aliases.TryGetValue(id.Identifier.ValueText, out var target) ? target : id.Identifier.ValueText,
            MemberAccessExpressionSyntax qualified => qualified.Name.Identifier.ValueText,
            AliasQualifiedNameSyntax global => global.Name.Identifier.ValueText,
            _ => null,
        };
        return type is not null && IsDocsName(type) ? (type, access.Name.Identifier.ValueText) : null;
    }

    private static bool IsDocsName(string type) =>
        type.Length > Suffix.Length && type.EndsWith(Suffix, StringComparison.Ordinal);

    /// <summary>Each <c>using Alias = Some.Type;</c> in the file, as the alias and the type's own (last) name.</summary>
    private static Dictionary<string, string> Aliases(CompilationUnitSyntax root)
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var directive in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
        {
            if (directive.Alias is null || directive.NamespaceOrType is not { } target) continue;
            aliases[directive.Alias.Name.Identifier.ValueText] = LastName(target);
        }
        return aliases;
    }

    private static string LastName(SyntaxNode name) => name switch
    {
        QualifiedNameSyntax q => q.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax a => a.Name.Identifier.ValueText,
        SimpleNameSyntax s => s.Identifier.ValueText,
        _ => name.ToString(),
    };

    private static string AttributeName(AttributeSyntax attribute, IReadOnlyDictionary<string, string> aliases)
    {
        var name = LastName(attribute.Name);
        if (attribute.Name is IdentifierNameSyntax && aliases.TryGetValue(name, out var target)) name = target;
        return name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^"Attribute".Length] : name;
    }

    private static string Describe(ExpressionSyntax value) => value switch
    {
        LiteralExpressionSyntax => "a string literal",
        InterpolatedStringExpressionSyntax => "an interpolated string",
        BinaryExpressionSyntax => "a concatenation",
        IdentifierNameSyntax id => $"the local constant {id.Identifier.ValueText}",
        _ => $"'{value}'",
    };
}
