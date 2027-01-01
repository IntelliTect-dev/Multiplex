using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using Multiplex.Hosting;
using Multiplex.Sites.Delta;
using Multiplex.Sites.Delta.Cancel;
using Multiplex.Sites.Delta.Trips;

namespace Multiplex.Web.Services.Delta;

/// <summary>
/// The cancel tools' answers (#518). The preview cancels nothing and gives one confirm token per refund option. The
/// cancel redeems that token only against Delta's fresh preview: the same booking, option and amounts, or nothing is sent.
/// </summary>
public static class DeltaCancelAnswers
{
    public const string CancelTool = "delta_skymiles_cancel_trip";

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static async Task<string> PreviewAsync(IDeltaCancelPage page, ConfirmTokens tokens, string caller, string confirmation, string firstName,
        string lastName, DeltaPageProfile profile, CancellationToken ct)
    {
        var (code, first, last) = Checked(confirmation, firstName, lastName);
        return await RunAsync(async () =>
        {
            var answer = await page.PreviewAsync(code, first, last, profile, ct).ConfigureAwait(false);
            // A clone, because the answer below is enumerated while it is written out.
            var root = ParseClone(answer.Json);
            var preview = PreviewOf(root, code);
            return new
            {
                cancelled = false,
                confirmation = preview.Confirmation,
                refundable = preview.Refundable,
                risk_free_cancellation = preview.RiskFree,
                passengers = preview.Passengers,
                trips = preview.Trips.Select(t => new
                {
                    origin = t.Origin,
                    destination = t.Destination,
                    departs = t.Departs,
                    departed = t.Departed ? true : (bool?)null,
                    flights = t.Flights.Select(f => new { flight = f.Flight, origin = f.Origin, destination = f.Destination, departs = f.Departs, flown = f.Flown ? true : (bool?)null }),
                }),
                total_refund = preview.TotalRefund is { } total ? new { amount = total.Amount, currency = total.Currency } : null,
                refund_options = preview.Options.Select(o => new
                {
                    refund_option = o.Type,
                    delta_default = o.Selected,
                    refunds = o.Refunds.Select(r => new
                    {
                        passenger = r.Passenger,
                        refund_type = r.RefundType,
                        amount = r.Amount?.Amount,
                        currency = r.Amount?.Currency,
                        fee = r.Fee?.Amount,
                        ecredit_expires = r.ECreditExpires,
                        to = r.PaidWith,
                    }).ToList(),
                    confirm_token = tokens.Issue(caller, CancelTool, Arguments(code, first, last, o.Type, DeltaCancel.Fingerprint(root, o.Type))),
                }),
                expires_in_seconds = (int)ConfirmTokens.Lifetime.TotalSeconds,
                next_step = $"Nothing was cancelled. Show this preview to the person: the flights, the refund options and amounts. Only if they say " +
                            $"yes in the chat to one option, call {CancelTool} with the same confirmation number and names, that refund_option and its confirm_token.",
            };
        }).ConfigureAwait(false);
    }

    public static async Task<string> CancelAsync(IDeltaCancelPage page, ConfirmTokens tokens, string caller, string confirmation, string firstName,
        string lastName, string refundOption, string confirmToken, DeltaPageProfile profile, CancellationToken ct)
    {
        var (code, first, last) = Checked(confirmation, firstName, lastName);
        if (string.IsNullOrWhiteSpace(confirmToken) || string.IsNullOrWhiteSpace(refundOption))
            throw new McpException($"Nothing was cancelled. Call delta_skymiles_preview_cancel first, show the person the preview, and only after their yes " +
                                   $"call {CancelTool} with the refund_option they chose and its confirm_token.");
        return await RunAsync(async () =>
        {
            var answer = await page.CancelAsync(code, first, last, fresh =>
            {
                // Redeemed only against Delta's fresh preview: a changed order, option or amount refuses the token, and nothing is sent.
                var preview = PreviewOf(fresh, code);
                var option = DeltaCancel.Option(preview, refundOption).Type;
                Redeem(tokens, confirmToken, caller, Arguments(code, first, last, option, DeltaCancel.Fingerprint(fresh, option)));
                return option;
            }, profile, ct).ConfigureAwait(false);
            var result = Interpret(answer);
            return new
            {
                cancelled = true,
                confirmation = result.Confirmation ?? code,
                refund_option = result.RefundOption,
                card_refunds = result.CardRefunds.Select(r => new { amount = r.Amount?.Amount, currency = r.Amount?.Currency, to = r.PaidWith }),
                receipts = result.Receipts,
                email = result.Email,
                note = "Delta cancelled the booking. Delta emails the receipt; an eCredit appears in the SkyMiles wallet.",
            };
        }).ConfigureAwait(false);
    }

    /// <summary>Delta's preview, only when it is of the booking asked for.</summary>
    private static CancelPreview PreviewOf(JsonElement orders, string code)
    {
        var preview = DeltaCancel.Preview(orders);
        return preview.Confirmation.Equals(code, StringComparison.OrdinalIgnoreCase)
            ? preview
            : throw new DeltaCancelException("Delta's cancel page showed another booking than the one asked for.");
    }

    /// <summary>
    /// Reads Delta's answer to a cancel call that was sent. Only Delta's own error list says it did not cancel; any other
    /// failure says it may or may not have.
    /// </summary>
    internal static CancelResult Interpret(DeltaPageAnswer answer)
    {
        JsonElement root;
        try
        {
            root = ParseClone(answer.Json);
        }
        catch (JsonException)
        {
            throw new McpException(DeltaCancelPage.Uncertain($"Delta's answer to the cancel call (HTTP {(int)answer.Status}) was not readable."));
        }
        if (DeltaCancel.Errors(root) is { } error)
            throw new McpException($"Delta did not cancel the booking: {error} Nothing was cancelled.");
        if ((int)answer.Status >= 400)
            throw new McpException(DeltaCancelPage.Uncertain($"Delta answered the cancel call with HTTP {(int)answer.Status}."));
        try
        {
            return DeltaCancel.Result(root);
        }
        catch (DeltaCancelException e)
        {
            throw new McpException(DeltaCancelPage.Uncertain(e.Message));
        }
    }

    /// <summary>Redeems the token, with wording that points to the preview tool and names a changed refund.</summary>
    private static void Redeem(ConfirmTokens tokens, string token, string caller, IReadOnlyDictionary<string, string?> arguments)
    {
        try
        {
            tokens.Redeem(token, caller, CancelTool, arguments);
        }
        catch (McpException e)
        {
            var why = e.Message.Contains("already been used", StringComparison.Ordinal) ? "This confirm_token has already been used."
                : e.Message.Contains("expired", StringComparison.Ordinal) ? "The confirm_token is invalid or has expired (tokens last 5 minutes)."
                : "This confirm_token does not match: the booking, the refund option, or Delta's refund amounts changed since the preview.";
            throw new McpException($"{why} Nothing was cancelled. Call delta_skymiles_preview_cancel again, show the person the new preview " +
                                   "and ask them again.");
        }
    }

    private static Dictionary<string, string?> Arguments(string confirmation, string first, string last, string option, string fingerprint) => new()
    {
        ["confirmation_number"] = confirmation,
        ["first_name"] = first.ToUpperInvariant(),
        ["last_name"] = last.ToUpperInvariant(),
        ["refund_option"] = option.ToUpperInvariant(),
        ["preview"] = fingerprint,
    };

    private static JsonElement ParseClone(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static (string Code, string First, string Last) Checked(string confirmation, string firstName, string lastName)
    {
        string code;
        try
        {
            code = DeltaTrips.Confirmation(confirmation);
        }
        catch (ArgumentException e)
        {
            throw new McpException(e.Message.Split(" (Parameter")[0]);
        }
        if (string.IsNullOrWhiteSpace(firstName) || string.IsNullOrWhiteSpace(lastName))
            throw new McpException("Give a passenger's first and last name as on the booking: Delta finds a trip by its number and a name.");
        return (code, firstName.Trim(), lastName.Trim());
    }

    private static async Task<string> RunAsync(Func<Task<object>> run)
    {
        try
        {
            return JsonSerializer.Serialize(await run().ConfigureAwait(false), Json);
        }
        catch (DeltaPageException e)
        {
            throw new McpException(e.Message);
        }
        catch (DeltaCancelException e)
        {
            throw new McpException(e.Message + " Nothing was cancelled.");
        }
        catch (JsonException)
        {
            // Only before the cancel call is sent: a sent call's answer is read by Interpret.
            throw new McpException("Delta's cancel page answered in a shape this server does not know. Nothing was cancelled.");
        }
    }
}
