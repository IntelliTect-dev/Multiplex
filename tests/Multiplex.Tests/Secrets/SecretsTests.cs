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
    public void A_value_that_could_not_be_read_back_is_refused_when_written()
    {
        // It compresses well under the stored limit, but Decode would not expand it.
        var value = new string('a', SecretValueCodec.MaxDecodedLength + 1);

        Assert.Throws<SecretValueTooLargeException>(() => SecretValueCodec.Encode(value));
        Assert.Equal(SecretValueCodec.MaxDecodedLength, SecretValueCodec.Decode(SecretValueCodec.Encode(value[1..])).Length);
    }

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

        var error = Assert.Throws<SecretValueTooLargeException>(() => SecretValueCodec.Encode(random));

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

    [Fact]
    public void A_compressed_value_that_expands_without_bound_is_not_read()
    {
        using var buffer = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(buffer, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true))
            gzip.Write(new byte[SecretValueCodec.MaxDecodedLength + 1].AsSpan());
        var bomb = SecretValueCodec.CompressedPrefix + Convert.ToBase64String(buffer.ToArray());

        Assert.True(bomb.Length <= SecretValueCodec.MaxLength);
        Assert.Throws<SecretVaultException>(() => SecretValueCodec.Decode(bomb));
    }

    [Theory]
    [InlineData("[401 Unauthorized] {}", 401, true)]
    [InlineData("[404 Not Found]", 404, true)]
    [InlineData("status 403 Forbidden", 403, true)]
    [InlineData("secret 1a401b2c-0000-4040-8403-000000000404 missing", 404, false)]
    [InlineData("secret 1a401b2c-0000-4040-8403-000000000404 missing", 401, false)]
    public void Only_an_http_status_counts_not_digits_inside_an_id(string message, int status, bool expected) =>
        Assert.Equal(expected, BitwardenSecretVault.HasStatus(message, status));

    [Fact]
    public async Task A_disposed_vault_fails_its_next_call_as_disposed_not_on_a_released_gate()
    {
        var vault = new BitwardenSecretVault(new BitwardenAccess("0.token.secret:key", Guid.NewGuid()));
        vault.Dispose();
        vault.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => vault.GetAsync("any", CancellationToken.None));
    }
}