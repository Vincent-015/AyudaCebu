using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Ayuda.Infrastructure;

namespace Ayuda.Security;

/// <summary>RFC 7914 scrypt, byte-compatible with Node's crypto.scrypt.</summary>
public static class Scrypt
{
    public static byte[] DeriveKey(byte[] password, byte[] salt, int n, int r, int p, int keyLength)
    {
        if (n < 2 || (n & (n - 1)) != 0) throw new ArgumentException("N must be a power of two greater than 1.", nameof(n));
        var blockBytes = 128 * r;
        var b = Rfc2898DeriveBytes.Pbkdf2(password, salt, 1, HashAlgorithmName.SHA256, p * blockBytes);
        var blockWords = 32 * r;
        var x = new uint[blockWords];
        var v = new uint[n * blockWords];
        var scratch = new uint[blockWords];
        for (var i = 0; i < p; i++)
        {
            var offset = i * blockBytes;
            for (var w = 0; w < blockWords; w++) x[w] = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(offset + w * 4, 4));
            for (var j = 0; j < n; j++)
            {
                Array.Copy(x, 0, v, j * blockWords, blockWords);
                BlockMix(x, scratch, r);
            }
            for (var j = 0; j < n; j++)
            {
                var k = (int)(x[(2 * r - 1) * 16] & (uint)(n - 1));
                var vOffset = k * blockWords;
                for (var w = 0; w < blockWords; w++) x[w] ^= v[vOffset + w];
                BlockMix(x, scratch, r);
            }
            for (var w = 0; w < blockWords; w++) BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(offset + w * 4, 4), x[w]);
        }
        return Rfc2898DeriveBytes.Pbkdf2(password, b, 1, HashAlgorithmName.SHA256, keyLength);
    }

    private static void BlockMix(uint[] b, uint[] y, int r)
    {
        Span<uint> x = stackalloc uint[16];
        b.AsSpan((2 * r - 1) * 16, 16).CopyTo(x);
        for (var i = 0; i < 2 * r; i++)
        {
            for (var w = 0; w < 16; w++) x[w] ^= b[i * 16 + w];
            Salsa208(x);
            // Even blocks go to the first half, odd blocks to the second half.
            var target = (i / 2 + (i % 2) * r) * 16;
            x.CopyTo(y.AsSpan(target, 16));
        }
        Array.Copy(y, b, 32 * r);
    }

    private static void Salsa208(Span<uint> b)
    {
        Span<uint> x = stackalloc uint[16];
        b.CopyTo(x);
        for (var i = 0; i < 8; i += 2)
        {
            x[4] ^= uint.RotateLeft(x[0] + x[12], 7); x[8] ^= uint.RotateLeft(x[4] + x[0], 9);
            x[12] ^= uint.RotateLeft(x[8] + x[4], 13); x[0] ^= uint.RotateLeft(x[12] + x[8], 18);
            x[9] ^= uint.RotateLeft(x[5] + x[1], 7); x[13] ^= uint.RotateLeft(x[9] + x[5], 9);
            x[1] ^= uint.RotateLeft(x[13] + x[9], 13); x[5] ^= uint.RotateLeft(x[1] + x[13], 18);
            x[14] ^= uint.RotateLeft(x[10] + x[6], 7); x[2] ^= uint.RotateLeft(x[14] + x[10], 9);
            x[6] ^= uint.RotateLeft(x[2] + x[14], 13); x[10] ^= uint.RotateLeft(x[6] + x[2], 18);
            x[3] ^= uint.RotateLeft(x[15] + x[11], 7); x[7] ^= uint.RotateLeft(x[3] + x[15], 9);
            x[11] ^= uint.RotateLeft(x[7] + x[3], 13); x[15] ^= uint.RotateLeft(x[11] + x[7], 18);
            x[1] ^= uint.RotateLeft(x[0] + x[3], 7); x[2] ^= uint.RotateLeft(x[1] + x[0], 9);
            x[3] ^= uint.RotateLeft(x[2] + x[1], 13); x[0] ^= uint.RotateLeft(x[3] + x[2], 18);
            x[6] ^= uint.RotateLeft(x[5] + x[4], 7); x[7] ^= uint.RotateLeft(x[6] + x[5], 9);
            x[4] ^= uint.RotateLeft(x[7] + x[6], 13); x[5] ^= uint.RotateLeft(x[4] + x[7], 18);
            x[11] ^= uint.RotateLeft(x[10] + x[9], 7); x[8] ^= uint.RotateLeft(x[11] + x[10], 9);
            x[9] ^= uint.RotateLeft(x[8] + x[11], 13); x[10] ^= uint.RotateLeft(x[9] + x[8], 18);
            x[12] ^= uint.RotateLeft(x[15] + x[14], 7); x[13] ^= uint.RotateLeft(x[12] + x[15], 9);
            x[14] ^= uint.RotateLeft(x[13] + x[12], 13); x[15] ^= uint.RotateLeft(x[14] + x[13], 18);
        }
        for (var i = 0; i < 16; i++) b[i] += x[i];
    }
}

/// <summary>Port of server/security.cjs.</summary>
public static partial class SecurityUtil
{
    private const int N = 32768, R = 8, P = 1, KeyLength = 32;

    /// <summary>scrypt$&lt;saltHex&gt;$&lt;hashHex&gt;. Like Node, the salt passed to scrypt is the hex <em>string</em>.</summary>
    public static async Task<string> HashPassword(string password)
    {
        var salt = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var hash = await Task.Run(() => Scrypt.DeriveKey(Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes(salt), N, R, P, KeyLength)).ConfigureAwait(false);
        return $"scrypt${salt}${Convert.ToHexStringLower(hash)}";
    }

    public static async Task<bool> VerifyPassword(string password, string? stored)
    {
        var parts = (stored ?? "null").Split('$');
        var algorithm = parts[0];
        var salt = parts.Length > 1 ? parts[1] : null;
        var hash = parts.Length > 2 ? parts[2] : null;
        if (algorithm != "scrypt" || salt is null || hash is null || !SaltPattern().IsMatch(salt) || !HashPattern().IsMatch(hash)) return false;
        var actual = await Task.Run(() => Scrypt.DeriveKey(Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes(salt), N, R, P, KeyLength)).ConfigureAwait(false);
        return CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(hash));
    }

    public static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static string CodeDigest(string secret, string email, string challengeId, string code) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes(Js.StringifyStrings(new[] { email, challengeId, code }))));

    public static bool EqualDigest(string? a, string? b) =>
        a is not null && b is not null && a.Length == b.Length &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    public static bool ValidEmail(string? email)
    {
        if (email is null || email.Length > 254 || !EmailPattern().IsMatch(email)) return false;
        var parts = email.Split('@');
        var localPart = parts[0];
        var domain = parts.Length > 1 ? parts[1] : "";
        return !(GmailPattern().IsMatch(domain) && localPart.Contains('-'));
    }

    public static bool ValidPhilippineMobile(string? phone) => phone is not null && MobilePattern().IsMatch(phone);

    public static bool ValidPassword(string? password) => password is not null && Js.Trim(password).Length >= 8 && password.Length <= 128;

    // JavaScript regex semantics: \s is the ECMAScript whitespace set, \d is ASCII only, $ is end of input.
    private const string JsSpace = @"\t\n\v\f\r \u00A0\u1680\u2000-\u200A\u2028\u2029\u202F\u205F\u3000\uFEFF";

    [GeneratedRegex(@"^[^" + JsSpace + @"@]+@[^" + JsSpace + @"@]+\.[cC][oO][mM]\z")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"^[gG][mM][aA][iI][lL]\.[cC][oO][mM]\z")]
    private static partial Regex GmailPattern();

    [GeneratedRegex(@"^(?:09[0-9]{9}|\+639[0-9]{9})\z")]
    private static partial Regex MobilePattern();

    [GeneratedRegex(@"^[a-f0-9]{32}\z")]
    private static partial Regex SaltPattern();

    [GeneratedRegex(@"^[a-f0-9]{64}\z")]
    private static partial Regex HashPattern();
}
