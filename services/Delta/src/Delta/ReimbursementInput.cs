using System.Globalization;

namespace Multiplex.Sites.Delta;

/// <summary>
/// Reads a reimbursement request's values from text, for a front end that receives text rather than the client's
/// types (the MCP tool's JSON arguments). A value that cannot be read throws <see cref="ArgumentException"/> naming
/// it; nothing is sent to Delta. The names in the messages are the ones <see cref="DeltaDocs"/> documents.
/// </summary>
public static class ReimbursementInput
{
    /// <summary>The longest base64 a receipt Delta could accept can be (its 20 MB per file); longer is refused before decoding.</summary>
    public const int MaxBase64Length = (int)((ReimbursementRules.MaxFileBytes + 2) / 3 * 4);

    /// <summary>Room for the whitespace a caller may wrap base64 in; it is trimmed before decoding.</summary>
    private const int Base64Slack = 8;

    /// <summary>One expense, with its receipt's bytes from base64. <paramref name="number"/> counts from 1 and names the expense in a problem.</summary>
    /// <param name="type">Hotel, Transportation or Meal, in any case.</param>
    public static Expense ParseExpense(int number, string? type, decimal amount, string? currency, string? fileName, string? contentBase64)
    {
        var name = Enum.GetNames<ExpenseType>().FirstOrDefault(n => n.Equals((type ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Expense {number}: type \"{type}\" must be Hotel, Transportation or Meal.");
        if ((contentBase64 ?? "").Length > MaxBase64Length + Base64Slack)
            throw new ArgumentException($"Expense {number}: the receipt is larger than Delta's 20 MB. Nothing was sent to Delta.");
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String((contentBase64 ?? "").Trim());
        }
        catch (FormatException)
        {
            throw new ArgumentException($"Expense {number}: content_base64 is not valid base64.");
        }
        return new Expense(Enum.Parse<ExpenseType>(name), amount, currency ?? "", new Receipt(fileName ?? "", bytes));
    }

    /// <summary>The disrupted flight's date, in the form yyyy-MM-dd.</summary>
    public static DateOnly ParseFlightDate(string? value) =>
        DateOnly.TryParseExact((value ?? "").Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : throw new ArgumentException($"flight_date \"{value}\" is not a date in the form yyyy-MM-dd.");
}
