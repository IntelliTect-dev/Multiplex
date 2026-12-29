using System.Net;

namespace Multiplex.Sites.Delta.Tests;

/// <summary>When Delta refuses a step before the submit, the person is told that nothing was filed, and nothing is (#542).</summary>
public sealed class EarlierStepFailureTests
{
    [Theory]
    [InlineData("/generatepresignedurl/getpresignedURL")]
    [InlineData("/generatepresignedurl/decryption")]
    public async Task An_http_error_before_the_submit_says_nothing_was_filed(string failing)
    {
        var delta = new FakeDelta();
        using var broken = new FailsAt(failing) { InnerHandler = delta };
        var client = new DeltaClient(new HttpClient(broken));

        var e = await Assert.ThrowsAsync<DeltaServiceException>(() => client.SubmitReimbursementAsync(Requests.Valid(expenses: 1)));

        Assert.EndsWith(" Nothing was filed with Delta.", e.Message, StringComparison.Ordinal);
        Assert.False(e.MayHaveBeenFiled);
        Assert.Empty(delta.To("/reimbursementform"));
    }

    private sealed class FailsAt(string path) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.RequestUri!.AbsolutePath == path
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("upstream error") })
                : base.SendAsync(request, cancellationToken);
    }
}
