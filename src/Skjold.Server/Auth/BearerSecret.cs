using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Skjold.Server.Auth;

/// <summary>
/// Secrets handed out as "prefix" + id + "." + secret (API keys, member credentials).
/// Only a SHA-256 hash of the secret part is stored; it is long and random, so a slow hash adds nothing.
/// </summary>
public static class BearerSecret
{
    /// <summary>A new random secret part (256 bits, base64url).</summary>
    public static string New() => Random(32);

    /// <summary>Random bytes as base64url without padding.</summary>
    public static string Random(int bytes) => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(bytes));

    public static byte[] Hash(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));

    /// <summary>Splits a presented "prefix" + id + "." + secret. False when the prefix or the dot is missing.</summary>
    public static bool TrySplit(string presented, string prefix, out string id, out string secret)
    {
        id = secret = "";
        if (!presented.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        var dot = presented.IndexOf('.');
        if (dot < 0)
            return false;
        id = presented[prefix.Length..dot];
        secret = presented[(dot + 1)..];
        return true;
    }

    /// <summary>Compares in constant time.</summary>
    public static bool Matches(string secret, byte[] hash) => CryptographicOperations.FixedTimeEquals(Hash(secret), hash);
}
