using System.Management.Automation;
using Multiplex.PowerShell;
using Multiplex.Sites.WhatsApp.PowerShell;
using PS = System.Management.Automation.PowerShell;

namespace Multiplex.Sites.WhatsApp.Tests;

/// <summary>The commands, run in-process against the stand-in account. They share one process-wide browser, so one test class holds them all.</summary>
public sealed class WhatsAppCmdletTests : IDisposable
{
    private sealed class FakeLocal(FakeWhatsApp page) : ILocalWhatsApp
    {
        public bool SignedIn { get; set; } = true;
        public int Closed { get; private set; }

        public Task<WhatsAppState> ConnectAsync(CancellationToken ct)
        {
            SignedIn = true;
            return new WhatsAppClient(page).GetStateAsync(ct);
        }

        public Task DisconnectAsync(CancellationToken ct)
        {
            SignedIn = false;
            return Task.CompletedTask;
        }

        public Task<T> UseAsync<T>(Func<WhatsAppClient, Task<T>> call, CancellationToken ct) =>
            SignedIn ? call(new WhatsAppClient(page)) : throw new WhatsAppSignedOutException();

        public Task CloseAsync()
        {
            Closed++;
            return Task.CompletedTask;
        }
    }

    private readonly FakeWhatsApp _page = new();
    private readonly FakeLocal _local;
    private readonly string _folder = Directory.CreateTempSubdirectory("whatsapp-").FullName;

    public WhatsAppCmdletTests() => WhatsAppCmdlet.Local = _local = new FakeLocal(_page);

    public void Dispose() => Directory.Delete(_folder, true);

    private string[] Files => [.. Directory.GetFiles(_folder).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];

    private (List<PSObject> Output, List<ErrorRecord> Errors) Run(string script)
    {
        using var ps = PS.Create();
        ps.AddScript($"Import-Module '{typeof(WhatsAppCmdlet).Assembly.Location}'; $folder = '{_folder}'\n{script}");
        var output = new List<PSObject>();
        var errors = new List<ErrorRecord>();
        try
        {
            output.AddRange(ps.Invoke());
        }
        catch (RuntimeException e)
        {
            errors.Add(e.ErrorRecord);
        }
        return (output, [.. ps.Streams.Error, .. errors]);
    }

    private List<T> Good<T>(string script)
    {
        var (output, errors) = Run(script);
        Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => $"{e.FullyQualifiedErrorId}: {e}")));
        return [.. output.Select(o => (T)o.BaseObject)];
    }

    private ErrorRecord Bad(string script) => Assert.Single(Run(script).Errors);

    private static string Id(ErrorRecord e) => e.FullyQualifiedErrorId.Split(',')[0];

    private List<string?> ChatNames(string script) => [.. Good<WhatsAppChat>(script).Select(c => c.Name)];

    [Fact]
    public void Chats_are_listed_and_found()
    {
        Assert.Equal(["Sam Example", "Hiking club", "Hiking club admins"], ChatNames("Get-WhatsAppChat"));
        Assert.Equal(["Sam Example"], ChatNames("Get-WhatsAppChat -Unread"));
        Assert.Equal(["Old friend"], ChatNames("Get-WhatsAppChat -Archived"));
        Assert.Equal(["Hiking club"], ChatNames("Get-WhatsAppChat hiking -First 1"));
        Assert.Equal(["Hiking club"], ChatNames($"Get-WhatsAppChat -ChatId {FakeWhatsApp.Club}"));
    }

    [Fact]
    public void Every_chat_is_listed_over_all_pages()
    {
        for (var i = 0; i < 250; i++) _page.Chats.Add(FakeWhatsApp.Chat($"{i}@c.us", $"Person {i}", 1));

        Assert.Equal(250, ChatNames("Get-WhatsAppChat person").Distinct().Count());
    }

    [Fact]
    public void Messages_come_oldest_first_over_all_pages()
    {
        for (var i = 0; i < 450; i++) _page.Messages.Add(FakeWhatsApp.Message($"m{i}", FakeWhatsApp.Old, i, $"{i}"));

        Assert.Equal(Enumerable.Range(20, 430).Select(i => $"{i}"), Good<WhatsAppMessage>("Get-WhatsAppMessage 'Old friend' -First 430").Select(m => m.Text));
        Assert.Equal(450, Good<WhatsAppMessage>("Get-WhatsAppMessage 'Old friend' -First 1000").Count);
    }

    [Fact]
    public void A_name_means_the_chat_with_exactly_that_name_or_the_only_one_like_it()
    {
        Assert.All(Good<WhatsAppMessage>("Get-WhatsAppMessage 'hiking club'"), m => Assert.Equal(FakeWhatsApp.Club, m.ChatId));
        Assert.NotEmpty(Good<WhatsAppMessage>("Get-WhatsAppMessage sam"));

        var error = Bad("Get-WhatsAppMessage hiking");
        Assert.Equal("WhatsApp.AmbiguousChat", Id(error));
        Assert.Contains("'Hiking club admins'", error.ToString());
        Assert.Equal("WhatsApp.NotFound", Id(Bad("Get-WhatsAppMessage nobody")));
    }

    [Fact]
    public void Messages_are_found_in_all_chats_or_in_the_ones_given()
    {
        Assert.Equal(3, Good<WhatsAppMessage>("Find-WhatsAppMessage dinner").Count);
        Assert.Equal(2, Good<WhatsAppMessage>("Find-WhatsAppMessage dinner -ChatName 'Sam Example'").Count);
        Assert.Single(Good<WhatsAppMessage>("Get-WhatsAppChat hiking | Find-WhatsAppMessage dinner"));
        Assert.Single(Good<WhatsAppMessage>("Find-WhatsAppMessage dinner -First 1"));
        // A name that finds no chat must not become a search of every chat.
        Assert.Equal("WhatsApp.NotFound", Id(Bad("Find-WhatsAppMessage dinner -ChatName nobody")));
    }

    [Fact]
    public void Results_are_read_over_all_pages()
    {
        for (var i = 0; i < 120; i++) _page.Messages.Add(FakeWhatsApp.Message($"m{i}", FakeWhatsApp.Old, i, $"ticket {i}"));

        Assert.Equal(120, Good<WhatsAppMessage>("Find-WhatsAppMessage ticket -First 500").Select(m => m.MessageId).Distinct().Count());
    }

    [Fact]
    public void Media_is_saved_under_a_name_that_says_what_it_is_and_no_file_is_replaced()
    {
        var saved = Good<FileInfo>("Get-WhatsAppMessage 'Sam Example' | Where-Object MimeType | Save-WhatsAppMedia -OutputPath $folder");

        Assert.Equal(2, saved.Count);
        Assert.Matches(@"^20\d\d-\d\d-\d\d \d{6} voice \([0-9a-f]{8}\)\.ogg$", saved[0].Name);
        Assert.Matches(@"^20\d\d-\d\d-\d\d \d{6} menu- dinner \([0-9a-f]{8}\)\.pdf$", saved[1].Name);
        Assert.Equal(FakeWhatsApp.MediaBytes, File.ReadAllBytes(saved[0].FullName));

        Assert.Equal("WhatsApp.WriteFailed", Id(Bad($"Save-WhatsAppMedia '{FakeWhatsApp.Voice}' -OutputPath $folder")));
        Assert.Equal(2, Files.Length);
    }

    [Fact]
    public void A_file_with_the_longest_name_and_extension_is_saved()
    {
        _page.Messages.Add(FakeWhatsApp.Message("long", FakeWhatsApp.Old, 1_700_000_000, null, "file", "application/x", new string('n', 240) + ".extension"));

        Assert.EndsWith(".extension", Assert.Single(Good<FileInfo>("Save-WhatsAppMedia long -OutputPath $folder")).Name);
    }

    [Fact]
    public void A_message_without_media_or_a_folder_that_is_not_there_is_an_error()
    {
        Assert.Equal("WhatsApp.InvalidArgument", Id(Bad("Save-WhatsAppMedia 'false_15555550111@c.us_1' -OutputPath $folder")));
        Assert.Equal("WhatsApp.FolderNotFound", Id(Bad($"Save-WhatsAppMedia '{FakeWhatsApp.Voice}' -OutputPath $folder/none")));
        Good<object>($"Save-WhatsAppMedia '{FakeWhatsApp.Voice}' -OutputPath $folder -WhatIf");
        Assert.Empty(Files);
    }

    [Theory]
    [InlineData("../../evil.exe", "evil")]
    [InlineData("C:\\Windows\\x.dll", "x")]
    [InlineData("a.b?c", "a")]
    [InlineData("invoice\u202Efdp.exe", "invoicefdp")]
    public void A_file_name_from_someone_else_stays_a_plain_name_in_the_folder(string given, string part)
    {
        var message = new WhatsAppMessage("m", "c", null, null, false, null, null, "file", null, given, "application/x", 1, null, false, null, null);

        var name = SaveWhatsAppMediaCommand.FileNameOf(new WhatsAppMedia(message, []));

        Assert.Contains(part, name);
        Assert.Equal(name, FileNames.Safe(name));
    }

    [Fact]
    public void A_message_is_sent_only_to_the_chat_named_in_full()
    {
        var sent = Assert.Single(Good<WhatsAppMessage>("Send-WhatsAppMessage 'hiking club' 'On my way' -Confirm:$false"));

        Assert.Equal("On my way", sent.Text);
        Assert.Equal([(FakeWhatsApp.Club, "On my way")], _page.Sent);
        Assert.Equal("WhatsApp.AmbiguousChat", Id(Bad("Send-WhatsAppMessage sam Hello -Confirm:$false")));
        Assert.Single(_page.Sent);
    }

    [Fact]
    public void Nothing_is_sent_without_a_yes()
    {
        Good<object>("Send-WhatsAppMessage 'Hiking club' Hello -WhatIf");
        // This host cannot ask, so the command fails rather than send.
        Assert.NotEmpty(Run("Send-WhatsAppMessage 'Hiking club' Hello").Errors);

        Assert.Empty(_page.Sent);
    }

    [Fact]
    public void A_send_that_was_not_confirmed_is_an_error_that_says_so()
    {
        _page.Instead = (o, _) => o == "send" ? FakeWhatsApp.Refusal("unchecked") : null;

        Assert.Equal("WhatsApp.SendUnchecked", Id(Bad("Send-WhatsAppMessage 'Hiking club' Hello -Confirm:$false")));
    }

    [Fact]
    public void Signing_in_shows_the_account_and_signing_out_ends_it()
    {
        Good<object>("Disconnect-WhatsApp");
        var error = Bad("Get-WhatsAppChat | Get-WhatsAppMessage");
        Assert.Equal("WhatsApp.NotSignedIn", Id(error));
        Assert.Contains("Connect-WhatsApp", error.ErrorDetails.Message);

        Assert.Equal(new WhatsAppSignedIn(FakeWhatsApp.Phone), Assert.Single(Good<WhatsAppSignedIn>("Connect-WhatsApp")));
        Assert.NotEmpty(ChatNames("Get-WhatsAppChat"));
    }

    [Fact]
    public async Task A_computer_that_never_signed_in_starts_no_browser()
    {
        var local = new LocalWhatsApp(Path.Combine(_folder, "profile"));

        await Assert.ThrowsAsync<WhatsAppSignedOutException>(() => local.UseAsync(w => w.GetStateAsync(CancellationToken.None), CancellationToken.None));
        await local.DisconnectAsync(CancellationToken.None);
        Assert.Empty(Directory.GetFileSystemEntries(_folder));
    }

    private static string Source(params string[] path) =>
        Path.Combine([AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "WhatsApp.PowerShell", .. path]);

    [Fact]
    public void Committed_help_is_what_the_module_generates()
    {
        var path = Source("en-US", WhatsAppHelp.FileName);
        Assert.True(File.Exists(path), $"Generate the help first: {path}");
        Assert.Equal(WhatsAppHelp.Generate(), File.ReadAllText(path));
    }

    [Fact]
    public void The_module_loads_from_its_manifest_exports_every_command_shows_tables_and_closes_its_browser()
    {
        var state = System.Management.Automation.Runspaces.InitialSessionState.CreateDefault2();
        // Windows runs the format file only under a policy that allows it; elsewhere there is no policy to set.
        if (OperatingSystem.IsWindows()) state.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;
        using var ps = PS.Create(state);
        var manifest = Path.Combine(Path.GetDirectoryName(typeof(WhatsAppCmdlet).Assembly.Location)!, "WhatsApp.psd1");
        ps.AddScript($"Import-Module '{manifest}'; (Get-Command -Module WhatsApp).Name -join ','; Get-WhatsAppChat | Out-String -Width 200; "
                     + "Get-WhatsAppMessage 'Sam Example' | Out-String -Width 200; Remove-Module WhatsApp");

        var output = ps.Invoke().Select(o => o.ToString()).ToList();

        Assert.Empty(ps.Streams.Error);
        Assert.Equal(MamlHelp.Commands(typeof(WhatsAppCmdlet).Assembly).Count(), output[0].Split(',').Length);
        Assert.Matches($@"Hiking club\s.*\syes\s+{FakeWhatsApp.Club}", output[1]);
        Assert.Matches(@"me\s+text\s+Yes, dinner at 7\.", output[2]);
        Assert.Equal(1, _local.Closed);
    }
}
