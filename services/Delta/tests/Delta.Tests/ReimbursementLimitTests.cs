using System.Net;
using Multiplex.Sites.Delta.Shop;

namespace Multiplex.Sites.Delta.Tests;

/// <summary>
/// Each rule of the reimbursement form on its own, at its limit, and what a person is told after a failed request (#540):
/// Stryker removed these rules and swapped these messages without a test failing.
/// </summary>
public sealed class ReimbursementLimitTests
{
    private static readonly ReimbursementRequest s_valid = Requests.Valid(1);

    private static ReimbursementRequest With(Func<Claimant, Claimant> change) => s_valid with { Claimant = change(s_valid.Claimant) };

    private static ReimbursementRequest WithAddress(Func<MailingAddress, MailingAddress> change) =>
        With(c => c with { Address = change(c.Address) });

    private static ReimbursementRequest WithFlight(Func<DisruptedFlight, DisruptedFlight> change) =>
        s_valid with { Flight = change(s_valid.Flight) };

    private static ReimbursementRequest WithExpense(Func<Expense, Expense> change) =>
        s_valid with { Expenses = [change(s_valid.Expenses[0])] };

    public static TheoryData<string, ReimbursementRequest> OneProblem => new()
    {
        { "The person asking to be reimbursed is missing.", s_valid with { Claimant = null! } },
        { "The first name is missing.", With(c => c with { FirstName = " " }) },
        { "The last name is missing.", With(c => c with { LastName = "" }) },
        { "The SkyMiles number must be digits only.", With(c => c with { SkyMilesNumber = "12AB5678" }) },
        { "The mailing address is missing.", With(c => c with { Address = null! }) },
        { "The address line 1 is missing.", WithAddress(a => a with { Line1 = "" }) },
        { "The city is missing.", WithAddress(a => a with { City = " " }) },
        { "The postal code is missing.", WithAddress(a => a with { PostalCode = "" }) },
        { "The state or province must be its two-letter code", WithAddress(a => a with { StateCode = "Washington" }) },
        { "Address line 1 is longer than Delta's 40 characters.", WithAddress(a => a with { Line1 = new string('a', 41) }) },
        { "Address line 2 is longer than Delta's 40 characters.", WithAddress(a => a with { Line2 = new string('a', 41) }) },
        { "The city is longer than Delta's 40 characters.", WithAddress(a => a with { City = new string('a', 41) }) },
        { "The flight is missing.", s_valid with { Flight = null! } },
        { "The destination must be a three-letter airport code.", WithFlight(f => f with { DestinationAirportCode = "SEAT" }) },
        { "The airline must be its two-character code, such as DL.", WithFlight(f => f with { CarrierCode = "Delta" }) },
        { "Expense 1 is missing.", s_valid with { Expenses = [null!] } },
        { "Expense 1: the currency must be a three-letter code", WithExpense(e => e with { Currency = "$" }) },
        { "Expense 1: the receipt is missing", WithExpense(e => e with { Receipt = null! }) },
        { "Expense 1: the receipt file is empty.", WithExpense(e => e with { Receipt = new Receipt("a.pdf", Array.Empty<byte>()) }) },
        { "The number of passengers affected must be 1 to 9.", s_valid with { PassengersImpacted = 0 } },
        { "The number of passengers affected must be 1 to 9.", s_valid with { PassengersImpacted = 10 } },
    };

    [Theory]
    [MemberData(nameof(OneProblem), DisableDiscoveryEnumeration = true)]
    public void One_wrong_value_is_the_one_problem_named(string problem, ReimbursementRequest request) =>
        Assert.StartsWith(problem, Assert.Single(ReimbursementRules.Check(request)), StringComparison.Ordinal);

    public static TheoryData<string, ReimbursementRequest> AtTheLimit => new()
    {
        { "9 passengers", s_valid with { PassengersImpacted = 9 } },
        { "40 characters", WithAddress(a => new(new string('a', 40), new string('b', 40), new string('c', 40), a.StateCode, a.PostalCode)) },
        { "blank optional values", With(c => c with { SkyMilesNumber = " ", PhoneCountryCode = " " }) with
            { Flight = s_valid.Flight with { TicketNumber = " " } } },
        { "a receipt of exactly 20 MB", WithExpense(e => e with { Receipt = new Receipt("a.pdf", new byte[ReimbursementRules.MaxFileBytes]) }) },
    };

    [Theory]
    [MemberData(nameof(AtTheLimit), DisableDiscoveryEnumeration = true)]
    public void A_value_at_its_limit_is_accepted(string what, ReimbursementRequest request)
    {
        Assert.NotEmpty(what);
        Assert.Empty(ReimbursementRules.Check(request));
    }

    [Fact]
    public void A_problem_names_the_expense_it_is_in()
    {
        var two = Requests.Valid(2);
        var problems = ReimbursementRules.Check(two with { Expenses = [null!, two.Expenses[1] with { Currency = "" }] });

        Assert.Equal(2, problems.Count);
        Assert.StartsWith("Expense 1 is missing.", problems[0], StringComparison.Ordinal);
        Assert.StartsWith("Expense 2: the currency", problems[1], StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- was it filed?

    [Theory]
    [InlineData(500, "Delta may have filed it anyway: check for its email")]
    [InlineData(300, "Delta may have filed it anyway: check for its email")]
    [InlineData(408, "Delta may have filed it anyway: check for its email")]
    [InlineData(400, "Delta refused it, so nothing was filed.")]
    [InlineData(499, "Delta refused it, so nothing was filed.")]
    public async Task A_refused_submit_says_whether_it_may_have_been_filed(int status, string advice)
    {
        var e = await FailAsync(new FakeDelta { SubmitStatus = (HttpStatusCode)status });

        Assert.Equal(advice.StartsWith("Delta may", StringComparison.Ordinal), e.MayHaveBeenFiled);
        Assert.Contains(advice, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failure_before_the_submit_says_nothing_was_filed()
    {
        var e = await FailAsync(new FakeDelta { SubmitConnectFails = true });

        Assert.Contains(" failed. Nothing was filed with Delta.", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_submit_that_takes_too_long_and_one_the_caller_stops_are_told_apart()
    {
        var late = await FailAsync(new FakeDelta { SubmitHangs = true }, TimeSpan.FromMilliseconds(200));
        Assert.Contains(" timed out. The request was sent, so Delta may have filed it", late.Message, StringComparison.Ordinal);

        using var stop = new CancellationTokenSource();
        var stopped = await FailAsync(new FakeDelta { SubmitHangs = true, OnSubmitStarted = stop.Cancel }, ct: stop.Token);
        Assert.Contains(" was cancelled. The request was sent, so Delta may have filed it", stopped.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stopping_before_the_submit_is_a_plain_cancellation_and_files_nothing()
    {
        var delta = new FakeDelta();
        using var stop = new CancellationTokenSource();
        var progress = new Steps(step => { if (step == DeltaStep.Upload) stop.Cancel(); });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(delta).SubmitReimbursementAsync(s_valid, progress, stop.Token));

        Assert.Empty(delta.To("/reimbursementform"));
    }

    [Fact]
    public async Task Each_step_is_reported_once_in_order()
    {
        var steps = new List<DeltaStep>();

        await Client(new FakeDelta()).SubmitReimbursementAsync(Requests.Valid(2), new Steps(steps.Add));

        Assert.Equal([DeltaStep.PrepareUpload, DeltaStep.Upload, DeltaStep.Submit], steps);
    }

    private static DeltaClient Client(FakeDelta delta, TimeSpan? timeout = null) =>
        new(new HttpClient(delta), new DeltaClientOptions { RequestTimeout = timeout ?? TimeSpan.FromSeconds(30) });

    private static Task<DeltaServiceException> FailAsync(FakeDelta delta, TimeSpan? timeout = null, CancellationToken ct = default) =>
        Assert.ThrowsAsync<DeltaServiceException>(() => Client(delta, timeout).SubmitReimbursementAsync(s_valid, ct: ct));

    /// <summary>Reports at once, on the caller's thread; <see cref="Progress{T}"/> posts to another one.</summary>
    private sealed class Steps(Action<DeltaStep> report) : IProgress<DeltaStep>
    {
        public void Report(DeltaStep value) => report(value);
    }
}

/// <summary>The limits of a flight search, checked before anything is sent (#540).</summary>
public sealed class FlightSearchLimitTests
{
    private static readonly DateOnly s_day = new(2027, 1, 10);

    private static IReadOnlyList<string> Problems(FlightSearch search)
    {
        try
        {
            DeltaShop.Validate(search);
            return [];
        }
        catch (DeltaValidationException e)
        {
            return e.Problems;
        }
    }

    private static FlightSearch OneWay(string from = "SEA", string to = "LAX") => new([new(from, to, s_day)]);

    private static FlightSearch Legs(int count) =>
        new([.. Enumerable.Range(0, count).Select(i => i % 2 == 0 ? new SearchLeg("SEA", "LAX", s_day) : new SearchLeg("LAX", "SEA", s_day))]);

    [Fact]
    public void Six_flights_on_one_day_nine_adults_and_page_one_are_accepted() =>
        Assert.Empty(Problems(Legs(6) with { Adults = 9, Page = 1 }));

    [Fact]
    public void One_wrong_value_is_the_one_problem_named()
    {
        Assert.Equal("Give at least one flight (from, to and date).", Assert.Single(Problems(new([]))));
        Assert.Equal("Delta searches at most 6 flights at once.", Assert.Single(Problems(Legs(7))));
        Assert.Equal("Flight 1: the destination must be a three-letter airport code.", Assert.Single(Problems(OneWay(to: "L4X"))));
        Assert.Equal("Flight 1: the origin and destination are the same.", Assert.Single(Problems(OneWay(to: " sea "))));
        Assert.Equal("The page starts at 1.", Assert.Single(Problems(OneWay() with { Page = 0 })));
        Assert.Equal("Adults must be 1 to 9.", Assert.Single(Problems(OneWay() with { Adults = 10 })));
        Assert.Equal("Flight 2 leaves before flight 1.",
            Assert.Single(Problems(new([new("SEA", "LAX", s_day), new("LAX", "SEA", s_day.AddDays(-1))]))));
    }
}
