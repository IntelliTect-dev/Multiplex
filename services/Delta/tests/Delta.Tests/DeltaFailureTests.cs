namespace Multiplex.Sites.Delta.Tests;

/// <summary>How every front end reports a failed Delta call: one kind, one id and one message per failure.</summary>
public sealed class DeltaFailureTests
{
    [Fact]
    public void An_unreadable_argument_is_reported_as_it_is()
    {
        var failure = DeltaFailure.From(new ArgumentException("flight_date \"x\" is not a date in the form yyyy-MM-dd."));

        Assert.Equal(new DeltaFailure(DeltaFailureKind.InvalidArgument, "InvalidArgument", "flight_date \"x\" is not a date in the form yyyy-MM-dd."), failure);
    }

    [Fact]
    public void An_invalid_request_lists_every_problem_and_says_nothing_was_sent()
    {
        var failure = DeltaFailure.From(new DeltaValidationException(["The city is missing.", "The origin must be a three-letter airport code."]));

        Assert.Equal(DeltaFailureKind.InvalidRequest, failure!.Kind);
        Assert.Equal("DeltaInvalidRequest", failure.Id);
        Assert.Equal(
            "The reimbursement request is not valid: The city is missing. The origin must be a three-letter airport code. " +
            "Nothing was sent to Delta; fix these and try again.",
            failure.Message);
    }

    [Fact]
    public void A_submit_that_may_have_been_filed_says_not_to_send_it_again()
    {
        var failure = DeltaFailure.From(new DeltaServiceException("Delta answered HTTP 504.", DeltaStep.Submit, 504, mayHaveBeenFiled: true));

        Assert.Equal(DeltaFailureKind.MayHaveBeenFiled, failure!.Kind);
        Assert.Equal("DeltaSubmitFailed", failure.Id);
        Assert.Equal("Delta answered HTTP 504. Do not send this request again; look for Delta's email with a case number.", failure.Message);
    }

    [Fact]
    public void A_call_Delta_refused_is_named_by_its_step_and_keeps_the_client_s_message()
    {
        var failure = DeltaFailure.From(new DeltaServiceException("Delta did not prepare the receipt uploads.", DeltaStep.PrepareUpload, 200));

        Assert.Equal(new DeltaFailure(DeltaFailureKind.ServiceFailed, "DeltaPrepareUploadFailed", "Delta did not prepare the receipt uploads."), failure);
    }

    [Fact]
    public void An_answer_in_an_unexpected_shape_is_named_by_its_exception()
    {
        var failure = DeltaFailure.From(new DeltaFormatException("Delta's trip lookup did not answer with a list."));

        Assert.Equal(new DeltaFailure(DeltaFailureKind.UnexpectedAnswer, "DeltaFormatException", "Delta's trip lookup did not answer with a list."), failure);
    }

    [Fact]
    public void Any_other_exception_is_not_a_Delta_failure() =>
        Assert.Null(DeltaFailure.From(new InvalidOperationException("a bug")));
}
