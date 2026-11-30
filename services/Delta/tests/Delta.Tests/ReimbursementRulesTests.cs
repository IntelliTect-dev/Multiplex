namespace Multiplex.Sites.Delta.Tests;

public sealed class ReimbursementRulesTests
{
    private static IReadOnlyList<string> Problems(ReimbursementRequest r) => ReimbursementRules.Check(r);

    [Fact]
    public void A_complete_request_is_valid() => Assert.Empty(Problems(Requests.Valid()));

    [Fact]
    public void Ten_expenses_are_allowed_and_eleven_are_not()
    {
        Assert.Empty(Problems(Requests.Valid(expenses: 10)));
        Assert.Contains(Problems(Requests.Valid(expenses: 11)), p => p.Contains("at most 10"));
    }

    [Fact]
    public void At_least_one_expense_is_needed() =>
        Assert.Contains(Problems(Requests.Valid() with { Expenses = [] }), p => p.Contains("At least one expense"));

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(10.555)]
    public void An_amount_must_be_positive_with_at_most_two_decimals(double amount)
    {
        var r = Requests.Valid(1);
        r = r with { Expenses = [r.Expenses[0] with { Amount = (decimal)amount }] };
        Assert.Contains(Problems(r), p => p.Contains("amount"));
    }

    [Fact]
    public void A_file_type_Delta_refuses_is_named()
    {
        var r = Requests.Valid(1);
        r = r with { Expenses = [r.Expenses[0] with { Receipt = new Receipt("receipt.heic", new byte[] { 1 }) }] };
        Assert.Contains(Problems(r), p => p.Contains("receipt.heic") && p.Contains("not a file type"));
    }

    [Fact]
    public void Receipts_over_20_MB_alone_or_together_are_refused()
    {
        var big = new byte[ReimbursementRules.MaxFileBytes + 1];
        var r = Requests.Valid(1);
        Assert.Contains(Problems(r with { Expenses = [r.Expenses[0] with { Receipt = new Receipt("a.pdf", big) }] }), p => p.Contains("larger than"));

        var half = new byte[ReimbursementRules.MaxTotalBytes / 2 + 1];
        var two = Requests.Valid(2);
        two = two with { Expenses = two.Expenses.Select(e => e with { Receipt = new Receipt("a.pdf", half) }).ToArray() };
        Assert.Contains(Problems(two), p => p.Contains("add up to more"));
    }

    [Fact]
    public void Only_US_and_Canadian_addresses_are_accepted()
    {
        var r = Requests.Valid();
        Assert.Contains(Problems(r with { Claimant = r.Claimant with { Address = r.Claimant.Address with { CountryCode = "GB" } } }),
            p => p.Contains("US and Canadian"));
        Assert.Empty(Problems(r with { Claimant = r.Claimant with { Address = r.Claimant.Address with { CountryCode = "ca", StateCode = "BC" } } }));
    }

    [Theory]
    [InlineData("ABC12")]
    [InlineData("ABC1234")]
    [InlineData("ABC 12")]
    public void A_confirmation_number_is_six_letters_and_digits(string confirmation)
    {
        var r = Requests.Valid();
        Assert.Contains(Problems(r with { Flight = r.Flight with { ConfirmationNumber = confirmation } }), p => p.Contains("confirmation number"));
    }

    [Fact]
    public void A_ticket_number_is_optional_but_must_be_13_digits_when_given()
    {
        var r = Requests.Valid();
        Assert.Empty(Problems(r with { Flight = r.Flight with { TicketNumber = null } }));
        Assert.Contains(Problems(r with { Flight = r.Flight with { TicketNumber = "12345" } }), p => p.Contains("13 digits"));
    }

    [Fact]
    public void Every_problem_is_reported_at_once()
    {
        var r = Requests.Valid();
        r = r with
        {
            Claimant = r.Claimant with { Email = "nope", PhoneNumber = "12" },
            Flight = r.Flight with { OriginAirportCode = "LA", FlightNumber = "DL123" },
            PassengersImpacted = 10,
        };
        var problems = Problems(r);
        Assert.Contains(problems, p => p.Contains("email"));
        Assert.Contains(problems, p => p.Contains("phone"));
        Assert.Contains(problems, p => p.Contains("origin"));
        Assert.Contains(problems, p => p.Contains("flight number"));
        Assert.Contains(problems, p => p.Contains("passengers"));
    }

    [Fact]
    public void The_phone_country_and_loyalty_program_are_short_codes()
    {
        var r = Requests.Valid();
        r = r with { Claimant = r.Claimant with { PhoneCountryCode = "+1 (US)", LoyaltyProgramCode = "SkyMiles" } };

        var problems = Problems(r);

        Assert.Contains(problems, p => p.Contains("phone's country"));
        Assert.Contains(problems, p => p.Contains("frequent flyer program"));
    }

    [Theory]
    [InlineData("scan.PDF", "application/pdf")]
    [InlineData("photo.jpg", "image/jpeg")]
    [InlineData("sheet.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    [InlineData("note.txt", null)]
    public void Content_types_follow_the_extension(string name, string? type) =>
        Assert.Equal(type, ReimbursementRules.ContentTypeOf(name));
}
