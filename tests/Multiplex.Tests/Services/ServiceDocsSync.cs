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
/// and a public constant of a Docs class that nothing outside its own file uses.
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

    /// <summary>Description and HelpMessage values in <paramref name="source"/> that are not a Docs member.</summary>
    public static IReadOnlyList<DocsViolation> FindInlineText(string file, string source)
    {
        var root = CSharpSyntaxTree.ParseText(source, path: file).GetCompilationUnitRoot();
        var aliases = Aliases(root);
        var violations = new List<DocsViolation>();

        foreach (var attribute in root.DescendantNodes().OfType<AttributeSyntax>())
        {
            var arguments = attribute.ArgumentList?.Arguments ?? default;
            switch (AttributeName(attribute))
            {
                case "Description":
                    if (arguments.FirstOrDefault(a => a.NameEquals is null && a.NameColon is null) is { } text)
                        Check(text.Expression, "[Description]");
                    break;
                case "Parameter":
                    if (arguments.FirstOrDefault(a => a.NameEquals?.Name.Identifier.ValueText == "HelpMessage") is { } help)
                        Check(help.Expression, "HelpMessage");
                    break;
            }
        }
        return violations;

        void Check(ExpressionSyntax value, string what)
        {
            if (DocsMember(value, aliases) is not null) return;
            var line = value.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            violations.Add(new DocsViolation(file, line,
                $"{what} is {Describe(value)}, not a member of the service's *Docs class."));
        }
    }

    /// <summary>Public constants of a <c>*Docs</c> class that no other file in <paramref name="sources"/> uses.</summary>
    public static IReadOnlyList<DocsViolation> FindUnusedDocs(IReadOnlyDictionary<string, string> sources)
    {
        var trees = sources.ToDictionary(s => s.Key, s => CSharpSyntaxTree.ParseText(s.Value, path: s.Key).GetCompilationUnitRoot());

        var used = new HashSet<(string File, string Type, string Member)>();
        foreach (var (file, root) in trees)
        {
            var aliases = Aliases(root);
            foreach (var access in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
            {
                if (DocsMember(access, aliases) is { } member)
                    used.Add((file, member.Type, member.Member));
            }
        }

        var violations = new List<DocsViolation>();
        foreach (var (file, root) in trees)
        {
            foreach (var docs in root.DescendantNodes().OfType<ClassDeclarationSyntax>().Where(c => IsDocsName(c.Identifier.ValueText)))
            {
                var type = docs.Identifier.ValueText;
                var constants = docs.Members.OfType<FieldDeclarationSyntax>()
                    .Where(f => f.Modifiers.Any(SyntaxKind.ConstKeyword) && f.Modifiers.Any(SyntaxKind.PublicKeyword))
                    .SelectMany(f => f.Declaration.Variables);
                foreach (var variable in constants)
                {
                    var name = variable.Identifier.ValueText;
                    if (used.Any(u => u.Type == type && u.Member == name && u.File != file)) continue;
                    var line = variable.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    violations.Add(new DocsViolation(file, line,
                        $"{type}.{name} is never used outside its own file: use it, or remove it."));
                }
            }
        }
        return violations;
    }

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

    private static string AttributeName(AttributeSyntax attribute)
    {
        var name = LastName(attribute.Name);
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
