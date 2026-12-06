namespace Multiplex.Tests.Services;

/// <summary>
/// Every AI-facing description a service shows (MCP tool and parameter <c>[Description]</c>, cmdlet
/// <c>[Description]</c> and <c>HelpMessage</c>, the client method behind a tool) comes from one
/// <c>&lt;Service&gt;Docs</c> class in the service's client library, so the API, PowerShell and MCP front ends
/// cannot drift apart (#305). The rule is in <c>.github/instructions/project.instructions.md</c>.
/// </summary>
public class ServiceDocsSyncTests
{
    /// <summary>
    /// Files not moved to a Docs class yet, each with the issue that moves it. The list can only shrink: a listed
    /// file that is already clean fails <see cref="Every_allowlisted_file_still_has_inline_text"/>.
    /// </summary>
    private static readonly Dictionary<string, int> NotMigratedYet = new(StringComparer.Ordinal)
    {
        // #312: GrammarlyDocs.
        ["services/Grammarly/src/Grammarly.Multiplex/GrammarlyTools.cs"] = 312,
        ["services/Grammarly/src/Grammarly.Multiplex/GrammarlyProTools.cs"] = 312,
        // #313: LinkedInDocs.
        ["services/LinkedIn/src/LinkedIn.Multiplex/LinkedInInvitationTools.cs"] = 313,
        ["services/LinkedIn/src/LinkedIn.Multiplex/LinkedInMessagingTools.cs"] = 313,
    };

    private static readonly string RepoRoot = FindRepoRoot();

    [Fact]
    public void Service_descriptions_come_only_from_a_Docs_class()
    {
        var violations = ServiceDocsSync.SourceFiles(RepoRoot)
            .Where(file => !NotMigratedYet.ContainsKey(file))
            .SelectMany(file => ServiceDocsSync.FindInlineText(file, Read(file)))
            .ToList();

        Assert.True(violations.Count == 0,
            "Move this text into the service's <Service>Docs class (see 'Service descriptions' in project.instructions.md):\n" +
            string.Join('\n', violations));
    }

    [Fact]
    public void Every_Docs_constant_is_used_outside_its_own_file()
    {
        var sources = ServiceDocsSync.SourceFiles(RepoRoot).ToDictionary(file => file, Read);

        var unused = ServiceDocsSync.FindUnusedDocs(sources);

        Assert.True(unused.Count == 0, string.Join('\n', unused));
    }

    [Fact]
    public void Docs_classes_live_only_in_each_service_client_library()
    {
        var sources = ServiceDocsSync.SourceFiles(RepoRoot).ToDictionary(file => file, Read);

        var misplaced = ServiceDocsSync.FindMisplacedDocs(sources);

        Assert.True(misplaced.Count == 0, string.Join('\n', misplaced));
    }

    [Fact]
    public void Every_allowlisted_file_still_has_inline_text()
    {
        var problems = new List<string>();
        foreach (var (file, issue) in NotMigratedYet)
        {
            if (!File.Exists(Path.Combine(RepoRoot, file)))
                problems.Add($"{file} (#{issue}) no longer exists: remove it from the allowlist.");
            else if (ServiceDocsSync.FindInlineText(file, Read(file)).Count == 0)
                problems.Add($"{file} (#{issue}) is already clean: remove it from the allowlist.");
        }

        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    [Fact]
    public void The_scan_covers_the_client_library_and_both_hosts()
    {
        var files = ServiceDocsSync.SourceFiles(RepoRoot).ToList();

        Assert.Contains("services/Delta/src/Delta/DeltaDocs.cs", files);
        Assert.Contains("services/Delta/src/Delta.PowerShell/DeltaCmdlets.cs", files);
        Assert.Contains("src/Multiplex.Web/Services/Delta/DeltaTools.cs", files);
    }

    [Fact]
    public void A_literal_description_is_caught_with_its_line()
    {
        const string source = """
            using System.ComponentModel;

            public static class SomeTools
            {
                [Description("Finds a thing.")]
                public static string Find() => "";
            }
            """;

        var violation = Assert.Single(ServiceDocsSync.FindInlineText("services/Some/src/SomeTools.cs", source));

        Assert.Equal("services/Some/src/SomeTools.cs", violation.File);
        Assert.Equal(5, violation.Line);
        Assert.Contains("string literal", violation.Message);
    }

    [Fact]
    public void A_host_local_constant_a_concatenation_and_a_literal_HelpMessage_are_caught()
    {
        const string source = """
            using System.ComponentModel;
            using System.Management.Automation;
            using Docs = Some.SomeDocs;

            public sealed class SomeTools
            {
                private const string ConfirmTokenHelp = "Leave empty on the first call.";

                public string Run(
                    [Description(ConfirmTokenHelp)] string? confirm_token,
                    [System.ComponentModel.DescriptionAttribute(Docs.A + Docs.B)] string both) => "";
            }

            public sealed class GetSomeCommand : PSCmdlet
            {
                [Parameter(Mandatory = true, HelpMessage = "The thing's name.")] public string Name { get; set; } = "";
            }
            """;

        var violations = ServiceDocsSync.FindInlineText("x.cs", source);

        Assert.Equal([10, 11, 16], violations.Select(v => v.Line));
        Assert.Contains("local constant ConfirmTokenHelp", violations[0].Message);
        Assert.Contains("concatenation", violations[1].Message);
        Assert.StartsWith("HelpMessage", violations[2].Message);
    }

    [Fact]
    public void Docs_members_pass_directly_qualified_or_through_an_alias()
    {
        const string source = """
            using System.ComponentModel;
            using System.Management.Automation;
            using Docs = Multiplex.Sites.Some.SomeDocs;

            [Description(Docs.Find)]
            public sealed class FindSomeCommand : PSCmdlet
            {
                [Parameter(HelpMessage = SomeDocs.Query)] public string Query { get; set; } = "";
                [Parameter(Mandatory = true, Position = 0)] public string Plain { get; set; } = "";
            }

            public static class SomeTools
            {
                [Description(Multiplex.Sites.Some.SomeDocs.Find)]
                public static string Find([Description(global::Multiplex.Sites.Some.SomeDocs.Query)] string query) => "";
            }
            """;

        Assert.Empty(ServiceDocsSync.FindInlineText("x.cs", source));
    }

    [Fact]
    public void An_alias_to_a_class_not_named_Docs_is_caught()
    {
        const string source = """
            using System.ComponentModel;
            using Docs = Some.Strings;

            public static class SomeTools
            {
                [Description(Docs.Find)]
                public static string Find() => "";
            }
            """;

        Assert.Single(ServiceDocsSync.FindInlineText("x.cs", source));
    }

    [Fact]
    public void A_Docs_constant_used_only_in_its_own_file_is_reported_unused()
    {
        var sources = new Dictionary<string, string>
        {
            ["services/Some/src/Some/SomeDocs.cs"] = """
                public static class SomeDocs
                {
                    public const string Find = "Finds a thing.";
                    public const string Query = "What to look for.";
                    public const string Both = Find + " " + Query;
                }
                """,
            ["src/Multiplex.Web/Services/Some/SomeTools.cs"] = """
                using System.ComponentModel;
                using Docs = Multiplex.Sites.Some.SomeDocs;

                public static class SomeTools
                {
                    [Description(Docs.Find)]
                    public static string Find() => "";
                }
                """,
        };

        var unused = ServiceDocsSync.FindUnusedDocs(sources);

        Assert.Equal(["SomeDocs.Query", "SomeDocs.Both"], unused.Select(v => v.Message.Split(' ')[0]));
        Assert.All(unused, v => Assert.Equal("services/Some/src/Some/SomeDocs.cs", v.File));
        Assert.Equal([4, 5], unused.Select(v => v.Line));
    }

    [Fact]
    public void A_named_argument_and_an_aliased_attribute_are_caught()
    {
        const string source = """
            using System.ComponentModel;
            using D = System.ComponentModel.DescriptionAttribute;

            public static class SomeTools
            {
                [Description(description: "Finds a thing.")]
                public static string Find() => "";

                [D("Lists things.")]
                public static string List() => "";
            }
            """;

        Assert.Equal([6, 9], ServiceDocsSync.FindInlineText("x.cs", source).Select(v => v.Line));
    }

    [Fact]
    public void A_Docs_class_a_host_keeps_for_itself_is_caught()
    {
        var sources = new Dictionary<string, string>
        {
            ["services/Some/src/Some/SomeDocs.cs"] = "public static class SomeDocs { public const string Find = \"Finds a thing.\"; }",
            ["services/Some/src/Some.Multiplex/SomeTools.cs"] = """
                using System.ComponentModel;

                public static class SomeTools
                {
                    internal static class HostDocs { internal const string List = "Lists things."; }

                    [Description(SomeDocs.Find)] public static string Find() => "";
                    [Description(HostDocs.List)] public static string List() => "";
                }
                """,
            ["src/Multiplex.Web/Services/Some/SomeHostDocs.cs"] = "public static class SomeHostDocs { public const string Count = \"Counts things.\"; }",
            ["src/Multiplex.Web/Services/Some/MoreTools.cs"] = """
                using System.ComponentModel;
                using Docs = Some.SomeHostDocs;

                public static class MoreTools
                {
                    [Description(Docs.Count)] public static string Count() => "";
                }
                """,
        };

        var misplaced = ServiceDocsSync.FindMisplacedDocs(sources);

        Assert.Equal(
            [
                ("services/Some/src/Some.Multiplex/SomeTools.cs", 5),
                ("services/Some/src/Some.Multiplex/SomeTools.cs", 8),
                ("src/Multiplex.Web/Services/Some/SomeHostDocs.cs", 1),
                ("src/Multiplex.Web/Services/Some/MoreTools.cs", 6),
            ],
            misplaced.Select(v => (v.File, v.Line)).OrderBy(v => v.File.StartsWith("src/", StringComparison.Ordinal)).ThenBy(v => v.File.EndsWith("MoreTools.cs", StringComparison.Ordinal)));
        Assert.DoesNotContain(misplaced, v => v.Message.StartsWith("SomeDocs", StringComparison.Ordinal));
    }

    [Fact]
    public void A_service_with_no_client_library_keeps_its_Docs_class_in_its_Multiplex_project()
    {
        var sources = new Dictionary<string, string>
        {
            ["services/Solo/src/Solo.Multiplex/SoloDocs.cs"] = "public static class SoloDocs { public const string Find = \"Finds a thing.\"; }",
            ["services/Solo/src/Solo.Multiplex/SoloTools.cs"] = """
                using System.ComponentModel;

                public static class SoloTools { [Description(SoloDocs.Find)] public static string Find() => ""; }
                """,
            ["services/Pair/src/Pair/PairClient.cs"] = "public sealed class PairClient { }",
            ["services/Pair/src/Pair.Multiplex/PairDocs.cs"] = "public static class PairDocs { public const string Find = \"Finds a thing.\"; }",
        };

        var misplaced = ServiceDocsSync.FindMisplacedDocs(sources);

        var only = Assert.Single(misplaced);
        Assert.Equal("services/Pair/src/Pair.Multiplex/PairDocs.cs", only.File);
        Assert.StartsWith("PairDocs is not", only.Message);
    }

    [Fact]
    public void A_Docs_constant_named_only_outside_an_attribute_counts_as_unused()
    {
        var sources = new Dictionary<string, string>
        {
            ["services/Some/src/Some/SomeDocs.cs"] = "public static class SomeDocs { public const string Find = \"Finds a thing.\"; }",
            ["services/Some/src/Some/SomeClient.cs"] = "public sealed class SomeClient { public string Name => nameof(SomeDocs.Find); }",
        };

        Assert.Single(ServiceDocsSync.FindUnusedDocs(sources));
    }

    private static string Read(string relative) => File.ReadAllText(Path.Combine(RepoRoot, relative));

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Multiplex.slnx")))
                return dir.FullName;
        }
        throw new InvalidOperationException("Could not find the repository root (Multiplex.slnx) above " + AppContext.BaseDirectory);
    }
}
