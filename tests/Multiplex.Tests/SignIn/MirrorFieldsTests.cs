using Multiplex.Server.SignIn;

namespace Multiplex.Tests.SignIn;

/// <summary>
/// What the phone is told about the page's text boxes (#224): where each is, as fractions of the
/// picture, what it is for, and what it shows -- never a password's value, whatever the page
/// script offered.
/// </summary>
public sealed class MirrorFieldsTests
{
    private static int s_ids;

    private static PageBox Box(string kind, string type = "text", string? value = null, double x = 20, double y = 100,
        double w = 350, double h = 50, int length = 0, int maxLength = 512, string label = "", string? inputmode = null, bool newPassword = false,
        string? id = null) =>
        new()
        {
            Id = id ?? $"t0k3n-{Interlocked.Increment(ref s_ids)}",
            X = x,
            Y = y,
            W = w,
            H = h,
            Kind = kind,
            Type = type,
            Value = value,
            Length = length,
            MaxLength = maxLength,
            Label = label,
            Inputmode = inputmode,
            NewPassword = newPassword,
        };

    private static IReadOnlyList<PhoneField> ForPhone(params PageBox[] boxes) =>
        MirrorFields.ForPhone(new FieldRead(400, 800, boxes, null));

    [Fact]
    public void A_password_value_is_never_passed_on_only_how_long_it_is()
    {
        var phone = ForPhone(
            Box("username", "email", value: "me@example.test", length: 15),
            // A page script that read a password's value anyway: it still goes no further.
            Box("password", "password", value: "hunter22", length: 8));

        Assert.Equal("me@example.test", phone[0].V);
        Assert.Null(phone[1].V);
        Assert.Equal(8, phone[1].N);
        Assert.DoesNotContain("hunter22", MirrorProtocol.Fields(phone, null));
    }

    [Fact]
    public void Each_box_is_named_by_its_element_id_and_one_without_an_id_is_not_shown()
    {
        var phone = ForPhone(
            Box("username", id: "k3x9-1"),
            Box("text", id: ""),
            Box("text", id: new string('k', MirrorFields.MaxBoxId + 1)),
            Box("password", "password", id: "k3x9-2"));

        Assert.Equal(["k3x9-1", "k3x9-2"], phone.Select(b => b.Id));
    }

    [Fact]
    public void A_box_whose_id_another_box_has_already_is_not_shown()
    {
        // A page that tampered with the ids it was given: a tap could not say which of the two it meant.
        var phone = ForPhone(
            Box("username", id: "k3x9-1", label: "Email"),
            Box("password", "password", id: "k3x9-1", label: "Password"),
            Box("text", id: "k3x9-2"));

        Assert.Equal([("k3x9-1", "Email"), ("k3x9-2", "")], phone.Select(b => (b.Id, b.L)));
    }

    [Fact]
    public void A_box_holding_what_the_page_cannot_read_out_is_not_said_to_be_empty()
    {
        // A number box holding "-": the page reports no value, and a length it cannot give.
        var box = Assert.Single(ForPhone(Box("number", "number", value: null, length: -1)));

        Assert.Equal(-1, box.N);
        Assert.Null(box.V);
    }

    [Fact]
    public void Each_box_is_placed_as_fractions_of_the_picture()
    {
        var box = Assert.Single(ForPhone(Box("text", x: 40, y: 200, w: 320, h: 48)));

        Assert.Equal((0.1, 0.25, 0.8, 0.06), (box.X, box.Y, box.W, box.H));
    }

    [Fact]
    public void A_box_partly_off_the_picture_is_clamped_to_it_and_one_with_no_size_is_dropped()
    {
        var phone = ForPhone(
            Box("text", x: -40, y: 790, w: 500, h: 60),
            Box("text", w: 0),
            Box("text", h: double.NaN),
            Box("text", x: double.PositiveInfinity));

        var box = Assert.Single(phone);
        Assert.Equal((0, 0.9875, 1, 0.075), (box.X, box.Y, box.W, box.H));
    }

    [Theory]
    [InlineData("password", "password", false, "password", "current-password", null)]
    [InlineData("password", "text", true, "password", "new-password", null)]
    [InlineData("otp", "text", false, "text", "one-time-code", "numeric")]
    [InlineData("username", "email", false, "email", "username", null)]
    [InlineData("email", "email", false, "email", "email", null)]
    [InlineData("tel", "tel", false, "tel", "tel", "tel")]
    [InlineData("number", "number", false, "text", "off", "numeric")]
    [InlineData("text", "search", false, "search", "off", null)]
    [InlineData("text", "url", false, "url", "off", null)]
    [InlineData("something-else", "color", false, "text", "off", null)]
    public void Each_box_gets_the_type_and_autocomplete_a_password_manager_looks_for(
        string kind, string type, bool newPassword, string phoneType, string autocomplete, string? inputmode)
    {
        var box = Assert.Single(ForPhone(Box(kind, type, newPassword: newPassword)));

        Assert.Equal((phoneType, autocomplete, inputmode), (box.T, box.Ac, box.Im));
        Assert.Equal(kind == "something-else" ? "text" : kind, box.K);
    }

    [Fact]
    public void The_page_input_mode_is_kept_when_it_is_a_known_one()
    {
        Assert.Equal("decimal", Assert.Single(ForPhone(Box("text", inputmode: "decimal"))).Im);
        Assert.Null(Assert.Single(ForPhone(Box("text", inputmode: "<script>"))).Im);
    }

    [Fact]
    public void Lengths_labels_and_the_number_of_boxes_are_bounded()
    {
        var many = Enumerable.Range(0, MirrorFields.MaxFields + 5)
            .Select(_ => Box("text", value: new string('v', 600), length: 600, maxLength: 9000, label: new string('l', 100)))
            .ToArray();

        var phone = ForPhone(many);

        Assert.Equal(MirrorFields.MaxFields, phone.Count);
        Assert.All(phone, b =>
        {
            Assert.Equal(MirrorProtocol.MaxTextLength, b.V!.Length);
            Assert.Equal(MirrorProtocol.MaxTextLength, b.Ml);
            Assert.Equal(MirrorFields.MaxLabel, b.L.Length);
        });
        Assert.Equal(10, Assert.Single(ForPhone(Box("text", maxLength: 10))).Ml);
    }

    [Fact]
    public void The_kind_of_box_with_focus_is_passed_on_only_when_it_is_a_known_kind()
    {
        Assert.Equal("password", MirrorFields.FocusedKind(new FieldRead(400, 800, [], "password")));
        Assert.Null(MirrorFields.FocusedKind(new FieldRead(400, 800, [], "javascript:")));
        Assert.Null(MirrorFields.FocusedKind(new FieldRead(400, 800, [], null)));
    }

    [Fact]
    public void A_read_with_no_viewport_lists_nothing()
    {
        Assert.Empty(MirrorFields.ForPhone(new FieldRead(0, 800, [Box("text")], null)));
    }
}
