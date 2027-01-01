#if SPIRE_AUTOPILOT_ANDROID
using System.Security.Cryptography;
using System.Text;

namespace SpireAutopilot;

internal static class AndroidCredential
{
    private const string Prefix = "android1.";
    internal static string PrivateRoot(string path)
    {
        var parts = path.Split('/');
        if (parts.Length < 5 || parts[0] != "" || parts[1] != "data") return "";
        int index = parts[2] == "data" ? 3 : parts[2] is "user" or "user_de" && parts[3].All(char.IsAsciiDigit) && parts[3].Length > 0 ? 4 : -1;
        if (index < 0 || parts.Length <= index + 1 || parts[index+1] != "files") return "";
        var package = parts[index];
        if (package.Length == 0 || !char.IsAsciiLetter(package[0]) || !package.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_')) return "";
        return string.Join('/', parts.Take(index+1)) + "/no_backup/SpireAutopilot";
    }

    internal static string Storage(string configPath)
    {
#if ANDROID_STORAGE_TEST
        return Path.Combine(Path.GetDirectoryName(configPath)!, "test-private");
#else
        foreach (var path in new[] {configPath, AppContext.BaseDirectory, typeof(Godot.Node).Assembly.Location,
            Environment.GetFolderPath(Environment.SpecialFolder.Personal) + "/"})
        {
            var root = PrivateRoot(path);
            if (root.Length > 0) return root;
        }
        var package = File.ReadAllText("/proc/self/cmdline").Split('\0', ':')[0];
        if (!package.Contains('/') && PrivateRoot("/data/data/" + package + "/files").Length > 0)
        {
            var uid = File.ReadLines("/proc/self/status").First(x => x.StartsWith("Uid:")).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[1];
            if (int.TryParse(uid, out int id))
            {
                var path = $"/data/user/{id / 100000}/{package}";
                if (Directory.Exists(path)) return PrivateRoot(path + "/files");
            }
        }
        throw new IOException("请检查启动器的应用私有存储权限。");
#endif
    }

    private static byte[] Key(string path, bool create)
    {
        var dir = Storage(path);
        var file = Path.Combine(dir,"model.v1");
        if (create && !File.Exists(file))
        {
            Directory.CreateDirectory(dir);
            var temp = file + Guid.NewGuid().ToString("N");
            byte[] seed = RandomNumberGenerator.GetBytes(64);
            try
            {
                File.WriteAllBytes(temp, seed);
                try { File.Move(temp, file); } catch (IOException) when (File.Exists(file)) { }
            }
            finally { CryptographicOperations.ZeroMemory(seed); File.Delete(temp); }
        }
        var key = File.ReadAllBytes(file);
        if (key.Length != 64) throw new CryptographicException();
        return key;
    }

    // Encrypt-then-MAC for Mono builds where AES-GCM support varies. Bind credentials to their endpoint.
    private static byte[] Tag(byte[] key, string endpoint, ReadOnlySpan<byte> data)
    {
        using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key.AsSpan(32));
        hash.AppendData(Encoding.UTF8.GetBytes(Prefix + endpoint + "\0"));
        hash.AppendData(data);
        return hash.GetHashAndReset();
    }
    public static string Protect(string value, string path, string endpoint)
    {
        var key = Key(path,true);
        var plain = Encoding.UTF8.GetBytes(value);
        try
        {
            using var aes = Aes.Create();
            aes.Key = key[..32];
            byte[] iv = aes.IV;
            byte[] body = [..iv, ..aes.EncryptCbc(plain,iv)];
            return Prefix + Convert.ToBase64String([..body, ..Tag(key,endpoint,body)]);
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(plain); }
    }
    public static string Unprotect(string value, string path, string endpoint)
    {
        if (!value.StartsWith(Prefix,StringComparison.Ordinal)) throw new FormatException();
        var data = Convert.FromBase64String(value[Prefix.Length..]);
        if (data.Length < 64 || data.Length % 16 != 0) throw new FormatException();
        var key = Key(path,false);
        try
        {
            var body = data.AsSpan(0,data.Length-32);
            if (!CryptographicOperations.FixedTimeEquals(Tag(key,endpoint,body), data.AsSpan(body.Length))) throw new CryptographicException();
            using var aes = Aes.Create();
            aes.Key = key[..32];
            var plain = aes.DecryptCbc(body[16..],body[..16]);
            try { return Encoding.UTF8.GetString(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
#endif

