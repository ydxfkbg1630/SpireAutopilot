#if SPIRE_AUTOPILOT_MACOS
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SpireAutopilot;

// Both editions share one random wrapping key in the current login keychain.
// Each profile keeps its own authenticated ciphertext, even across overlapping saves.
internal static class MacKeychain
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string Prefix = "mac1.";
    private const int KeySize = 32, NonceSize = 12, TagSize = 16;
    private const int NotFound = -25300, DuplicateItem = -25299;
    private static readonly byte[] Service = "SpireAutopilot"u8.ToArray();
    private static readonly byte[] Account = "ModelCredential.v1"u8.ToArray();

    [DllImport(Security)]
    private static extern int SecKeychainFindGenericPassword(IntPtr keychain, uint serviceLength, byte[] service,
        uint accountLength, byte[] account, out uint length, out IntPtr data, IntPtr item);
    [DllImport(Security)]
    private static extern int SecKeychainAddGenericPassword(IntPtr keychain, uint serviceLength, byte[] service,
        uint accountLength, byte[] account, uint length, byte[] data, IntPtr item);
    [DllImport(Security)]
    private static extern int SecKeychainItemFreeContent(IntPtr attributes, IntPtr data);

    private static byte[] OpenKey(bool create)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("请在 macOS 上使用此安装包。");
        int status = SecKeychainFindGenericPassword(IntPtr.Zero, (uint)Service.Length, Service, (uint)Account.Length, Account,
            out uint length, out IntPtr data, IntPtr.Zero);
        if (status == 0)
        {
            try
            {
                if (length != KeySize || data == IntPtr.Zero)
                    throw new CryptographicException("请在钥匙串访问中检查 SpireAutopilot 凭据。");
                var key = new byte[KeySize];
                Marshal.Copy(data, key, 0, key.Length);
                return key;
            }
            finally { if (data != IntPtr.Zero) SecKeychainItemFreeContent(IntPtr.Zero, data); }
        }
        if (create && status == NotFound)
        {
            byte[] fresh = RandomNumberGenerator.GetBytes(KeySize);
            status = SecKeychainAddGenericPassword(IntPtr.Zero, (uint)Service.Length, Service, (uint)Account.Length, Account,
                KeySize, fresh, IntPtr.Zero);
            if (status == 0) return fresh;
            CryptographicOperations.ZeroMemory(fresh);
            if (status == DuplicateItem) return OpenKey(create: false);
        }
        throw new CryptographicException($"请解锁登录钥匙串并允许游戏访问 SpireAutopilot 凭据（{status}）。");
    }

    public static string Protect(string value)
    {
        byte[] key = OpenKey(create: true);
        byte[] clear = Encoding.UTF8.GetBytes(value);
        try
        {
            byte[] payload = new byte[NonceSize + TagSize + clear.Length];
            Span<byte> nonce = payload.AsSpan(0, NonceSize);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, clear, payload.AsSpan(NonceSize + TagSize), payload.AsSpan(NonceSize, TagSize), Service);
            return Prefix + Convert.ToBase64String(payload);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(clear);
        }
    }

    public static string Unprotect(string value)
    {
        if (!value.StartsWith(Prefix, StringComparison.Ordinal)) throw new FormatException();
        byte[] payload = Convert.FromBase64String(value[Prefix.Length..]);
        if (payload.Length <= NonceSize + TagSize) throw new FormatException();
        byte[] key = OpenKey(create: false);
        byte[] clear = new byte[payload.Length - NonceSize - TagSize];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(payload.AsSpan(0, NonceSize), payload.AsSpan(NonceSize + TagSize),
                payload.AsSpan(NonceSize, TagSize), clear, Service);
            return Encoding.UTF8.GetString(clear);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(clear);
        }
    }
}
#endif
