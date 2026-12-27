#if SPIRE_AUTOPILOT_WORKSHOP && !SPIRE_AUTOPILOT_ANDROID
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace SpireAutopilot;

// The Windows key store owns the private key. The game configuration contains only ciphertext.
[SupportedOSPlatform("windows")]
internal static class WorkshopCredential
{
    private const string KeyName = "SpireAutopilot.Workshop.ModelCredential.v1";

    public static string Protect(string value)
    {
        using var accountKey = OpenKey(create: true);
        using var rsa = new RSACng(accountKey);
        byte[] secret = Encoding.UTF8.GetBytes(value);
        byte[] dataKey = RandomNumberGenerator.GetBytes(32);
        try
        {
            byte[] nonce = RandomNumberGenerator.GetBytes(12), tag = new byte[16], cipher = new byte[secret.Length];
            using var aes = new AesGcm(dataKey, tag.Length);
            aes.Encrypt(nonce, secret, cipher, tag);
            return string.Join('.', "v1", Convert.ToBase64String(rsa.Encrypt(dataKey, RSAEncryptionPadding.OaepSHA256)),
                Convert.ToBase64String(nonce), Convert.ToBase64String(tag), Convert.ToBase64String(cipher));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    public static string Unprotect(string value)
    {
        string[] parts = value.Split('.');
        if (parts.Length != 5 || parts[0] != "v1") throw new FormatException("凭据格式需要更新。");
        byte[] wrapped = Convert.FromBase64String(parts[1]), nonce = Convert.FromBase64String(parts[2]);
        byte[] tag = Convert.FromBase64String(parts[3]), cipher = Convert.FromBase64String(parts[4]);
        if (nonce.Length != 12 || tag.Length != 16) throw new FormatException("凭据长度需要更新。");
        using var accountKey = OpenKey(create: false);
        using var rsa = new RSACng(accountKey);
        byte[] dataKey = rsa.Decrypt(wrapped, RSAEncryptionPadding.OaepSHA256);
        byte[] secret = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(dataKey, tag.Length);
            aes.Decrypt(nonce, cipher, tag, secret);
            return Encoding.UTF8.GetString(secret);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    private static CngKey OpenKey(bool create)
    {
        // Creation never overwrites another process's key.
        if (create && !CngKey.Exists(KeyName))
        {
            var options = new CngKeyCreationParameters { KeyUsage = CngKeyUsages.Decryption };
            options.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.None));
            try { return CngKey.Create(CngAlgorithm.Rsa, KeyName, options); }
            catch (CryptographicException) when (CngKey.Exists(KeyName)) { }
        }
        return CngKey.Open(KeyName);
    }
}
#endif
