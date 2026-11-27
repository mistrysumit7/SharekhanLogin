using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;

namespace SharekhanLogin;

/// <summary>
/// AES-GCM helper that matches Sharekhan's SDKs: key = UTF-8 bytes of the Secure Key,
/// nonce = 16 zero bytes (the samples write it as Base64 "AAAAAAAAAAAAAAAAAAAAAA=="), 128-bit tag.
/// System.Security.Cryptography.AesGcm only accepts 12-byte nonces, so BouncyCastle is used instead.
/// Output layout is ciphertext followed by the 16-byte tag, then Base64.
/// </summary>
internal static class SharekhanCrypto
{
    private static readonly byte[] Nonce = new byte[16];
    private const int TagSizeBits = 128;

    /// <summary>
    /// Decrypts a Base64 / URL-safe Base64 token. Accepts URL-encoded input (%3D etc.) and missing '=' padding,
    /// which covers both the "with versionId" and "without versionId" variants of the sample.
    /// </summary>
    public static string Decrypt(string cipherText, string secretKey)
    {
        byte[] data;
        try
        {
            data = Convert.FromBase64String(NormalizeBase64(cipherText));
        }
        catch (FormatException ex)
        {
            throw new FormatException("The request token is not valid Base64. Paste the complete token.", ex);
        }

        try
        {
            byte[] plain = Run(forEncryption: false, data, secretKey);
            return Encoding.UTF8.GetString(plain);
        }
        catch (InvalidCipherTextException ex)
        {
            throw new CryptographicException(
                "Could not decrypt the request token. Check that SecretKey (your Secure Key) is correct " +
                "and that the token is complete.", ex);
        }
    }

    /// <summary>
    /// Encrypts and returns Base64. With urlSafe = true ('+' -> '-', '/' -> '_', '=' padding kept) this is the
    /// "with versionId" variant; with false it is plain Base64, as in the "without versionId" variant.
    /// </summary>
    public static string Encrypt(string plainText, string secretKey, bool urlSafe)
    {
        byte[] encrypted = Run(forEncryption: true, Encoding.UTF8.GetBytes(plainText), secretKey);
        string base64 = Convert.ToBase64String(encrypted);
        return urlSafe ? base64.Replace('+', '-').Replace('/', '_') : base64;
    }

    private static byte[] Run(bool forEncryption, byte[] input, string secretKey)
    {
        var cipher = new GcmBlockCipher(new AesEngine());
        var parameters = new AeadParameters(
            new KeyParameter(Encoding.UTF8.GetBytes(secretKey)), TagSizeBits, Nonce, null);
        cipher.Init(forEncryption, parameters);

        byte[] output = new byte[cipher.GetOutputSize(input.Length)];
        int written = cipher.ProcessBytes(input, 0, input.Length, output, 0);
        written += cipher.DoFinal(output, written);

        byte[] result = new byte[written];
        Array.Copy(output, result, written);
        return result;
    }

    private static string NormalizeBase64(string text)
    {
        string value = Uri.UnescapeDataString(text.Trim()).Replace('-', '+').Replace('_', '/');
        return value.PadRight(value.Length + (4 - value.Length % 4) % 4, '=');
    }
}
