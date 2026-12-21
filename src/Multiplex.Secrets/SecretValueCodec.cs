using System.IO.Compression;
using System.Text;

namespace Multiplex.Secrets;

/// <summary>
/// Keeps a value inside Bitwarden Secrets Manager's limit of 25,000 characters. A value that fits is stored as it is,
/// so a person reading it in the Bitwarden web vault sees plain JSON. A longer value (a site with many cookies) is
/// stored gzip-compressed and Base64-encoded behind <see cref="CompressedPrefix"/>.
/// </summary>
public static class SecretValueCodec
{
    /// <summary>The most characters Secrets Manager accepts in one value.</summary>
    public const int MaxLength = 25_000;

    /// <summary>Marks a compressed value. A plain value that starts with it is compressed too, so it reads back unchanged.</summary>
    public const string CompressedPrefix = "multiplex-gzip:";

    /// <summary>The value to store for <paramref name="value"/>.</summary>
    /// <exception cref="SecretVaultException">Even compressed, the value is longer than <see cref="MaxLength"/>.</exception>
    public static string Encode(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length <= MaxLength && !value.StartsWith(CompressedPrefix, StringComparison.Ordinal)) return value;

        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gzip.Write(Encoding.UTF8.GetBytes(value));
        }
        var encoded = CompressedPrefix + Convert.ToBase64String(buffer.ToArray());
        return encoded.Length <= MaxLength
            ? encoded
            : throw new SecretVaultException(
                $"The value is too large for Bitwarden Secrets Manager: {encoded.Length:N0} characters compressed, the limit is {MaxLength:N0}.");
    }

    /// <summary>The value <paramref name="stored"/> holds.</summary>
    /// <exception cref="SecretVaultException">The value carries the compressed marker but cannot be read.</exception>
    public static string Decode(string stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        if (!stored.StartsWith(CompressedPrefix, StringComparison.Ordinal)) return stored;
        try
        {
            var bytes = Convert.FromBase64String(stored[CompressedPrefix.Length..]);
            using var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
            using var reader = new StreamReader(gzip, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException)
        {
            throw new SecretVaultException("A stored value is marked as compressed but cannot be read.", ex);
        }
    }
}
