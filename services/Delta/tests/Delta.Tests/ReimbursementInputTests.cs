using System.Text;

namespace Multiplex.Sites.Delta.Tests;

/// <summary>Reading a request's values from text, as the MCP tool receives them.</summary>
public sealed class ReimbursementInputTests
{
    private static readonly string Pdf = Convert.ToBase64String(Encoding.ASCII.GetBytes("%PDF-1.4 receipt"));

    [Fact]
    public void An_expense_is_read_with_its_type_in_any_case_and_its_receipt_decoded()
    {
        var e = ReimbursementInput.ParseExpense(1, " meal ", 23.5m, "USD", "dinner.pdf", $" {Pdf} ");

        Assert.Equal(ExpenseType.Meal, e.Type);
        Assert.Equal(23.5m, e.Amount);
        Assert.Equal("USD", e.Currency);
        Assert.Equal("dinner.pdf", e.Receipt.FileName);
        Assert.Equal("%PDF-1.4 receipt", Encoding.ASCII.GetString(e.Receipt.Content.Span));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("Lodging")]
    [InlineData("")]
    [InlineData(null)]
    public void An_expense_type_must_be_one_of_the_three_names(string? type)
    {
        var e = Assert.Throws<ArgumentException>(() => ReimbursementInput.ParseExpense(2, type, 10m, "USD", "a.pdf", Pdf));

        Assert.Equal($"Expense 2: type \"{type}\" must be Hotel, Transportation or Meal.", e.Message);
    }

    [Fact]
    public void A_receipt_that_is_not_base64_is_named()
    {
        var e = Assert.Throws<ArgumentException>(() => ReimbursementInput.ParseExpense(3, "Hotel", 10m, "USD", "a.pdf", "not base64!"));

        Assert.Equal("Expense 3: content_base64 is not valid base64.", e.Message);
    }

    [Fact]
    public void A_receipt_too_large_for_Delta_is_refused_before_it_is_decoded()
    {
        // Not base64 at all: only a refusal before decoding says "larger" rather than "not valid base64".
        var tooLong = new string('!', ReimbursementInput.MaxBase64Length + 9);

        var e = Assert.Throws<ArgumentException>(() => ReimbursementInput.ParseExpense(1, "Hotel", 10m, "USD", "a.pdf", tooLong));

        Assert.Equal("Expense 1: the receipt is larger than Delta's 20 MB. Nothing was sent to Delta.", e.Message);
    }

    [Fact]
    public void The_longest_base64_accepted_holds_a_receipt_of_exactly_Delta_s_limit()
    {
        var limit = Convert.ToBase64String(new byte[ReimbursementRules.MaxFileBytes]);

        Assert.Equal(ReimbursementInput.MaxBase64Length, limit.Length);
        Assert.Equal(ReimbursementRules.MaxFileBytes, ReimbursementInput.ParseExpense(1, "Hotel", 10m, "USD", "a.pdf", limit).Receipt.Content.Length);
    }

    [Fact]
    public void A_flight_date_is_read_in_the_form_year_month_day()
    {
        Assert.Equal(new DateOnly(2026, 5, 1), ReimbursementInput.ParseFlightDate(" 2026-05-01 "));
    }

    [Theory]
    [InlineData("05/01/2026")]
    [InlineData("2026-5-1")]
    [InlineData("")]
    public void Any_other_flight_date_is_named(string value)
    {
        var e = Assert.Throws<ArgumentException>(() => ReimbursementInput.ParseFlightDate(value));

        Assert.Equal($"flight_date \"{value}\" is not a date in the form yyyy-MM-dd.", e.Message);
    }
}
