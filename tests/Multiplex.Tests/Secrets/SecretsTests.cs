using Multiplex.Secrets;

namespace Multiplex.Tests.Secrets;

/// <summary>
/// The shared Bitwarden Secrets Manager pieces every holder uses (#472): key names, and the value encoding that fits
/// Secrets Manager's 25,000-character limit.
/// </summary>
public sealed class SecretsTests
{
    private static CancellationToken Ct => CancellationToken.None;

    [Fact]
    public void A_value_that_fits_is_stored_as_it_is()
    {
        const string json = """{"cookie":"a=b"}""";
        Assert.Equal(json, SecretValueCodec.Encode(json));
        Assert.Equal(json, SecretValueCodec.Decode(json));
    }

    [Fact]
    public void A_value_over_the_limit_is_compressed_under_it_and_reads_back_unchanged()
    {
        var large = "{\"cookie\":\"" + string.Concat(Enumerable.Repeat("session_part=abcdef0123456789; ", 2_000)) + "\"}";
        Assert.True(large.Length > SecretValueCodec.MaxLength);

        var stored = SecretValueCodec.Encode(large);

        Assert.True(stored.Length <= SecretValueCodec.MaxLength);
        Assert.StartsWith(SecretValueCodec.CompressedPrefix, stored);
        Assert.Equal(large, SecretValueCodec.Decode(stored));
    }

    [Fact]
    public void A_value_too_large_even_compressed_is_refused_with_its_size_not_its_content()
    {
        var random = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(40_000));

        var error = Assert.Throws<SecretVaultException>(() => SecretValueCodec.Encode(random));

        Assert.Contains("too large", error.Message);
        Assert.DoesNotContain(random[..20], error.Message);
    }

    [Fact]
    public void A_plain_value_that_looks_compressed_still_reads_back_unchanged()
    {
        var tricky = SecretValueCodec.CompressedPrefix + "not really";
        Assert.Equal(tricky, SecretValueCodec.Decode(SecretValueCodec.Encode(tricky)));
    }

    [Fact]
    public void A_session_key_hides_the_account_id_and_matches_the_servers_file_name()
    {
        var key = SecretKeys.Session("tripit", "person@example.test");

        Assert.DoesNotContain("person", key);
        Assert.Equal("multiplex/sessions/tripit/" + Multiplex.Server.SignIn.SignInPaths.HashName("person@example.test"), key);
        Assert.Equal(("tripit", SecretKeys.HashOf("person@example.test")), SecretKeys.ParseServerSession(key));
        Assert.Null(SecretKeys.ParseServerSession(SecretKeys.SessionForHash("tripit", SecretKeys.LocalAccount)));
    }

    [Theory]
    [InlineData("8f2f1b9e-1111-4a5b-9c3d-000000000001", true, false)]
    [InlineData("8f2f1b9e-1111-4a5b-9c3d-000000000001/8f2f1b9e-2222-4a5b-9c3d-000000000002", true, true)]
    [InlineData("not-a-guid", false, false)]
    [InlineData("8f2f1b9e-1111-4a5b-9c3d-000000000001/x", false, false)]
    [InlineData("", false, false)]
    public void The_scope_names_the_organization_and_optionally_the_project(string text, bool valid, bool hasProject)
    {
        Assert.Equal(valid, BitwardenAccess.TryParseScope(text, out _, out var project));
        Assert.Equal(hasProject, project is not null);
    }

    [Fact]
    public void The_access_token_is_never_printed()
    {
        var access = new BitwardenAccess("0.id.SECRET:KEY", Guid.NewGuid());
        Assert.DoesNotContain("SECRET", access.ToString());
    }
}
