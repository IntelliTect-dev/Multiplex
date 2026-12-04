using System.Globalization;
using System.Text;

namespace Multiplex.Sites.Delta;

/// <summary>
/// What a person agrees to before a reimbursement request is filed: every value that goes to Delta, and each receipt
/// by name and size. Every front end shows this same text (the MCP tool's confirm step, PowerShell's -WhatIf and
/// confirm prompt), so a person sees the same request whichever one they use.
/// </summary>
public static class ReimbursementPreview
{
    /// <summary>
    /// Checks the request against Delta's form rules, then describes it. An invalid request has nothing to agree to:
    /// it throws <see cref="DeltaValidationException"/> listing every problem, and nothing is sent to Delta.
    /// </summary>
    public static string For(ReimbursementRequest request)
    {
        ReimbursementRules.Validate(request);
        var c = request.Claimant;
        var a = c.Address;
        var f = request.Flight;
        var text = new StringBuilder();
        text.AppendLine("Will file this reimbursement request with Delta (a real claim; Delta opens a case and writes to the email address):");
        text.AppendLine(CultureInfo.InvariantCulture, $"- From: {string.Join(' ', new[] { c.FirstName, c.MiddleName, c.LastName }.Where(n => !string.IsNullOrWhiteSpace(n)))}, {c.Email}, phone {c.PhoneNumber}");
        text.AppendLine(CultureInfo.InvariantCulture, $"- Address: {a.Line1}{(string.IsNullOrWhiteSpace(a.Line2) ? "" : ", " + a.Line2)}, {a.City}, {a.StateCode.ToUpperInvariant()} {a.PostalCode}, {a.CountryCode.ToUpperInvariant()}");
        if (!string.IsNullOrWhiteSpace(c.SkyMilesNumber)) text.AppendLine(CultureInfo.InvariantCulture, $"- Frequent flyer: {c.LoyaltyProgramCode} {c.SkyMilesNumber}");
        text.AppendLine(CultureInfo.InvariantCulture,
            $"- Flight: {f.CarrierCode.ToUpperInvariant()} {DeltaClient.FlightNumberOf(f.FlightNumber)} {f.OriginAirportCode.ToUpperInvariant()} to {f.DestinationAirportCode.ToUpperInvariant()} on {f.DepartureDate:yyyy-MM-dd}, confirmation {f.ConfirmationNumber.ToUpperInvariant()}{(string.IsNullOrWhiteSpace(f.TicketNumber) ? "" : ", ticket " + f.TicketNumber)}");
        text.AppendLine(CultureInfo.InvariantCulture, $"- Passengers affected: {request.PassengersImpacted}");
        text.AppendLine(CultureInfo.InvariantCulture, $"- Expenses ({request.Expenses.Count}):");
        foreach (var (e, i) in request.Expenses.Select((e, i) => (e, i)))
        {
            text.AppendLine(CultureInfo.InvariantCulture,
                $"  {i + 1}. {e.Type} {e.Amount.ToString("0.##", CultureInfo.InvariantCulture)} {e.Currency.ToUpperInvariant()}, receipt \"{e.Receipt.FileName}\" ({Size(e.Receipt.Content.Length)})");
        }
        foreach (var total in request.Expenses.GroupBy(e => e.Currency.ToUpperInvariant()))
            text.AppendLine(CultureInfo.InvariantCulture, $"- Total {total.Key}: {total.Sum(e => e.Amount).ToString("0.##", CultureInfo.InvariantCulture)}");
        return text.ToString().TrimEnd();
    }

    private static string Size(long bytes) =>
        bytes >= 1024 * 1024
            ? (bytes / (1024.0 * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + " MB"
            : $"{Math.Max(1, (bytes + 512) / 1024)} KB";
}
