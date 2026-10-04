using System.Security.Cryptography;
using System.Text;

namespace Mail.Mcp;

/// <summary>
/// Decrypts PlayerAuctions field ciphertext (AES-256-GCM, base64 nonce(12)|tag(16)|cipher) so the
/// mailbox credentials stored in the app's AppSettings table can be read with the shared field key.
/// </summary>
internal static class FieldCipher
{
    public static string Decrypt(byte[] key, string? encoded)
    {
        if (string.IsNullOrEmpty(encoded)) return encoded ?? "";
        byte[] buf = Convert.FromBase64String(encoded);
        if (buf.Length < 28) return "";
        byte[] nonce = buf[..12];
        byte[] tag = buf[12..28];
        byte[] cipher = buf[28..];
        byte[] plain = new byte[cipher.Length];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(nonce, cipher, tag, plain);
        return Encoding.UTF8.GetString(plain);
    }
}
