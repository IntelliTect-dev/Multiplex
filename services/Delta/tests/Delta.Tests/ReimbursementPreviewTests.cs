namespace Multiplex.Sites.Delta.Tests;

/// <summary>The preview every front end shows before a request is filed: the MCP tool's confirm step and -WhatIf.</summary>
public sealed class ReimbursementPreviewTests
{
    [Fact]
    public void The_preview_lists_every_value_that_goes_to_Delta_and_each_receipt_by_name_and_size()
    {
        var preview = ReimbursementPreview.For(Requests.Valid());

        Assert.Equal(
            """
            Will file this reimbursement request with Delta (a real claim; Delta opens a case and writes to the email address):
            - From: Pat Doe, pat@example.com, phone (206) 555-0100
            - Address: 1 Main St, Seattle, WA 98101, US
            - Frequent flyer: DL 1234567890
            - Flight: DL 123 LAX to SEA on 2026-05-01, confirmation ABC123, ticket 006 1234567890
            - Passengers affected: 1
            - Expenses (2):
              1. Hotel 189 USD, receipt "receipt 0.pdf" (1 KB)
              2. Meal 23.5 USD, receipt "receipt 1.pdf" (1 KB)
            - Total USD: 212.5
            """.ReplaceLineEndings(),
            preview);
    }

    [Fact]
    public void The_preview_totals_each_currency_on_its_own_and_gives_large_receipts_in_megabytes()
    {
        var r = Requests.Valid(2);
        r = r with
        {
            Claimant = r.Claimant with { MiddleName = "Q", SkyMilesNumber = null, Address = r.Claimant.Address with { Line2 = "Apt 4" } },
            Flight = r.Flight with { TicketNumber = null },
            Expenses = [r.Expenses[0] with { Receipt = new Receipt("hotel.pdf", new byte[1_572_864]) }, r.Expenses[1] with { Currency = "cad" }],
        };

        var preview = ReimbursementPreview.For(r);

        Assert.Contains("- From: Pat Q Doe, pat@example.com", preview);
        Assert.Contains("- Address: 1 Main St, Apt 4, Seattle", preview);
        Assert.DoesNotContain("Frequent flyer", preview);
        Assert.Contains("confirmation ABC123" + Environment.NewLine, preview);
        Assert.Contains("receipt \"hotel.pdf\" (1.5 MB)", preview);
        Assert.Contains("- Total USD: 189", preview);
        Assert.Contains("- Total CAD: 23.5", preview);
    }

    [Fact]
    public void An_invalid_request_has_no_preview_only_every_problem()
    {
        var r = Requests.Valid();
        r = r with { Claimant = r.Claimant with { Address = r.Claimant.Address with { CountryCode = "GB", StateCode = "Washington" } } };

        var e = Assert.Throws<DeltaValidationException>(() => ReimbursementPreview.For(r));

        Assert.Contains(e.Problems, p => p.Contains("US and Canadian"));
        Assert.Contains(e.Problems, p => p.Contains("two-letter code"));
    }
}
