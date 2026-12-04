namespace Multiplex.Sites.Delta;

/// <summary>What kind of failure a Delta call met. A front end picks how to show it (a tool error, an error record's category) from this.</summary>
public enum DeltaFailureKind
{
    /// <summary>
    /// An argument was refused (<see cref="ArgumentException"/>): most often a value <see cref="ReimbursementInput"/>
    /// could not read (a date, an expense type, a receipt's base64), which is refused before anything is sent.
    /// </summary>
    InvalidArgument,

    /// <summary>The request breaks Delta's form rules. Nothing was sent to Delta.</summary>
    InvalidRequest,

    /// <summary>Delta refused or failed a call, and nothing was filed.</summary>
    ServiceFailed,

    /// <summary>The submit reached Delta but its outcome is unknown: the claim may have been filed.</summary>
    MayHaveBeenFiled,

    /// <summary>Delta answered in a shape the client does not know: delta.com has most likely changed.</summary>
    UnexpectedAnswer,
}

/// <summary>
/// A failed Delta call as every front end reports it: its kind, a stable id (PowerShell's error id), and the message
/// the person or the AI reads, with what to do next. The MCP tool and the PowerShell commands both report this, so
/// the same failure reads the same way in either.
/// </summary>
public sealed record DeltaFailure(DeltaFailureKind Kind, string Id, string Message)
{
    /// <summary>
    /// The failure an exception from <see cref="DeltaClient"/>, <see cref="ReimbursementRules"/>,
    /// <see cref="ReimbursementPreview"/> or <see cref="ReimbursementInput"/> stands for: any
    /// <see cref="ArgumentException"/> or <see cref="DeltaException"/>. <c>null</c> for any other exception, which a
    /// front end lets through.
    /// </summary>
    public static DeltaFailure? From(Exception exception) => exception switch
    {
        ArgumentException e => new(DeltaFailureKind.InvalidArgument, "InvalidArgument", e.Message),
        DeltaValidationException e => new(DeltaFailureKind.InvalidRequest, "DeltaInvalidRequest",
            e.Message + " Nothing was sent to Delta; fix these and try again."),
        DeltaServiceException { MayHaveBeenFiled: true } e => new(DeltaFailureKind.MayHaveBeenFiled, $"Delta{e.Step}Failed",
            e.Message + " Do not send this request again; look for Delta's email with a case number."),
        DeltaServiceException e => new(DeltaFailureKind.ServiceFailed, $"Delta{e.Step}Failed", e.Message),
        DeltaException e => new(DeltaFailureKind.UnexpectedAnswer, e.GetType().Name, e.Message),
        _ => null,
    };
}
