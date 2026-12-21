namespace Multiplex.Sites.Delta;

/// <summary>Base of every error the Delta client raises.</summary>
public class DeltaException : Exception
{
    public DeltaException(string message) : base(message) { }

    public DeltaException(string message, Exception? inner) : base(message, inner) { }
}

/// <summary>
/// The request breaks one of the form's own rules (docs/protocol.md). Nothing was sent to Delta.
/// </summary>
public sealed class DeltaValidationException(IReadOnlyList<string> problems, string subject = "reimbursement request")
    : DeltaException($"The {subject} is not valid: " + string.Join(" ", problems))
{
    /// <summary>Every problem found, one sentence each.</summary>
    public IReadOnlyList<string> Problems { get; } = problems;
}

/// <summary>
/// Delta (or the storage it uploads receipts to) refused or failed a call. <see cref="Step"/> says how far a
/// reimbursement request got, so a caller can tell "nothing was filed" from "the claim may have been filed".
/// </summary>
public sealed class DeltaServiceException(
    string message, DeltaStep step, int? statusCode = null, Exception? inner = null, bool mayHaveBeenFiled = false)
    : DeltaException(message, inner)
{
    /// <summary>The call that failed.</summary>
    public DeltaStep Step { get; } = step;

    /// <summary>The HTTP status Delta answered with, when it answered at all.</summary>
    public int? StatusCode { get; } = statusCode;

    /// <summary>
    /// True when the final submit reached Delta and its outcome is unknown or was a success the client could not read:
    /// a timeout, a cancellation or a dropped connection after sending, a server error (5xx), or an answer that was not
    /// the expected success. Sending it again could file the claim twice. False for every earlier step, and for a
    /// submit Delta clearly refused (4xx, or an answer whose status is not SUCCESS) or that never left this machine.
    /// </summary>
    public bool MayHaveBeenFiled { get; } = mayHaveBeenFiled && step == DeltaStep.Submit;
}

/// <summary>The calls a reimbursement request makes, in order.</summary>
public enum DeltaStep
{
    Lookup,
    PrepareUpload,
    Upload,
    Submit,
}

/// <summary>Delta's answer was not in the shape docs/protocol.md describes: delta.com has most likely changed.</summary>
public sealed class DeltaFormatException(string message, Exception? inner = null) : DeltaException(message, inner);
