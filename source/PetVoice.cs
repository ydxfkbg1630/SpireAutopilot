using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace SpireAutopilot;

internal sealed class PetVoice
{
    private static readonly string[] KokoroVoices = ["小鱼 · 清亮", "小鱼 · 温柔", "小鱼 · 活泼"];
    private static readonly string[] FishVoices = ["大肥鱼 · 自然", "大肥鱼 · 轻柔", "大肥鱼 · 元气"];
    public static string[] Voices = KokoroVoices;
    internal static int VoiceIndex(string? name) =>
        Math.Max(0, Math.Max(Array.IndexOf(FishVoices, name), Array.IndexOf(KokoroVoices, name)));
    public static readonly PetVoice Shared = new();
    private static string root = Path.Combine(Path.GetDirectoryName(typeof(PetVoice).Assembly.Location) ?? AppContext.BaseDirectory, "voice");
    internal static string? AndroidPrivateDir { get; set; }
    internal static bool AndroidHost { get; set; }
    internal static string Platform => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 when OperatingSystem.IsWindows() => "win-x64",
        Architecture.Arm64 when OperatingSystem.IsMacOS() => "osx-arm64",
        Architecture.X64 when OperatingSystem.IsMacOS() => "osx-x64",
        Architecture.Arm64 when AndroidHost || OperatingSystem.IsAndroid() => "android-arm64",
        _ => "unsupported"
    };
    internal static string RuntimeLibrary => OperatingSystem.IsWindows() ? "onnxruntime.dll" :
        OperatingSystem.IsMacOS() ? "libonnxruntime.dylib" : "libonnxruntime.so";
    internal static string Library => OperatingSystem.IsWindows() ? "sherpa-onnx-c-api.dll" :
        OperatingSystem.IsMacOS() ? "libsherpa-onnx-c-api.dylib" : "libsherpa-onnx-c-api.so";
    internal static string SetupHint => "请安装适合本机的免费离线语音包，放在领航目录的 voice 文件夹里。";
    internal static void Locate(string candidate)
    {
        if (File.Exists(Path.Combine(candidate, "native", Platform, Library))) root = Path.GetFullPath(candidate);
        Voices = HasFish(root) ? FishVoices : KokoroVoices;
    }
    private static readonly string[] FishFiles = ["model.onnx", "tokens.txt", "lexicon.txt", "phone.fst", "date.fst", "number.fst"];
    internal static bool HasFish(string location) =>
        FishFiles.All(name => File.Exists(Path.Combine(location, "models", "dafeiyu", name)));
    internal static bool Ready => File.Exists(Path.Combine(root, "native", Platform, Library)) &&
        File.Exists(Path.Combine(root, "models", "asr", "model.int8.onnx")) &&
        File.Exists(Path.Combine(root, "native", Platform, RuntimeLibrary)) &&
        (HasFish(root) || File.Exists(Path.Combine(root, "models", "tts", "model.int8.onnx")) &&
        File.Exists(Path.Combine(root, "models", "tts", "voices.bin")) &&
        File.Exists(Path.Combine(root, "models", "tts", "lexicon-zh.txt")) &&
        File.Exists(Path.Combine(root, "models", "tts", "tokens.txt"))) &&
        File.Exists(Path.Combine(root, "models", "asr", "tokens.txt"));
    private readonly SemaphoreSlim access = new(1, 1);
    private PetVoiceNative? engine;
    private readonly Timer release;
    private long used;
    private PetVoice()
    {
        release = new Timer(_ =>
        {
            if (!access.Wait(0)) return;
            try
            {
                if (Environment.TickCount64 - used >= 119000) engine?.Dispose();
            }
            finally { access.Release(); }
        });
    }

    private static PetVoiceNative Load()
    {
        if (!Ready) throw new InvalidDataException(SetupHint);
        string native = Path.Combine(root, "native", Platform);
        if (Platform == "android-arm64" && AndroidPrivateDir is { } cache)
        {
            Directory.CreateDirectory(cache);
            foreach (string name in new[] { Library, RuntimeLibrary })
            {
                string file = Path.Combine(native, name);
                string dest = Path.Combine(cache, Path.GetFileName(file));
                if (File.Exists(dest) && new FileInfo(dest).Length == new FileInfo(file).Length)
                {
                    using var installed = File.OpenRead(dest);
                    using var bundled = File.OpenRead(file);
                    if (System.Security.Cryptography.SHA256.HashData(installed).AsSpan()
                        .SequenceEqual(System.Security.Cryptography.SHA256.HashData(bundled))) continue;
                }
                string temp = dest + "." + Guid.NewGuid().ToString("N");
                try
                {
                    File.Copy(file, temp);
                    if (!OperatingSystem.IsWindows())
                        File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                    File.Move(temp, dest, true);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
            native = cache;
        }
        return new PetVoiceNative(root, native, Library);
    }

    private async Task<T> Run<T>(Func<PetVoiceNative,T> body, CancellationToken ct)
    {
        await access.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                engine ??= Load();
                return body(engine);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            used = Environment.TickCount64;
            release.Change(120000, Timeout.Infinite);
            access.Release();
        }
    }

    internal async Task PrepareChat()
    {
        // Run only when the player opens voice chat. Actual requests surface
        // any load error with the corresponding setup hint.
        if (!Ready || !HasFish(root)) return;
        try { await Run(x => { x.Prepare(); return true; }, default).ConfigureAwait(false); }
        catch (Exception) { }
    }

    internal async Task<string> Recognize(byte[] wav, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (wav.Length < 46 || !wav.AsSpan(0,4).SequenceEqual("RIFF"u8) ||
            !wav.AsSpan(8,8).SequenceEqual("WAVEfmt "u8) || BitConverter.ToInt16(wav,20) != 1 ||
            BitConverter.ToInt16(wav,22) != 1 || BitConverter.ToInt16(wav,34) != 16 ||
            !wav.AsSpan(36,4).SequenceEqual("data"u8) || BitConverter.ToInt32(wav,40) != wav.Length-44)
            throw new InvalidDataException("请使用单声道 16 位录音。");
        int rate = BitConverter.ToInt32(wav,24);
        if (rate is < 8000 or > 192000 || wav.Length > 44 + rate * 42) throw new InvalidDataException("录音长度或采样率超出范围。");
        var samples = new float[(wav.Length-44)/2];
        for (int i=0; i < samples.Length; i++) samples[i] = BitConverter.ToInt16(wav,44+2*i)/32768f;
        string text = await Run(x => x.Listen(samples, rate, token), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("没听清，再说一遍吧。");
        return text;
    }

    internal static IEnumerable<string> Sentences(string text)
    {
        text = Regex.Replace(text, @"https?://\S+|[*#_~<>]|[\uD800-\uDFFF]", " ").Replace((char)96,' ');
        text = Regex.Replace(text, @"(\d+)\s*/\s*(\d+)", "$1，上限$2");
        text = Regex.Replace(text, @"(\d+(?:\.\d+)?)%", "百分之$1").ReplaceLineEndings("。");
        var block = new StringBuilder();
        foreach (char c in text.Take(500))
        {
            block.Append(c);
            if ("。！？!?；".Contains(c) || block.Length >= 24 && "，、, ".Contains(c) || block.Length >= 72)
            {
                if (block.ToString().Any(char.IsLetterOrDigit)) yield return block.ToString().Trim();
                block.Clear();
            }
        }
        if (block.ToString().Any(char.IsLetterOrDigit)) yield return block.ToString().Trim();
    }

    // Pre-rendered with the same speakers so a preview never has to load the synthesis model.
    private static async Task<byte[]?> TryPhrase(string text, int speaker, CancellationToken token)
    {
        var phrase = text switch
        {
            "我来啦！一起看看，下一站往哪儿走？" => "preview",
            "我在！我是大肥鱼，陪你一起爬塔。" => "greeting",
            "我可以帮你看战况。试试问我还剩多少血，或者刚才建议做什么。" => "help",
            "随时叫我呀！" => "thanks",
            _ => null
        };
        if (phrase == null) return null;
        var path = Path.Combine(root, "models", HasFish(root) ? "dafeiyu" : "tts", "phrases", $"{phrase}-{speaker}.wav");
        try
        {
            var f = new FileInfo(path);
            if (!f.Exists || f.Length is < 46 or > 960044) return null;
            var wav = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
            if (wav.Length < 46 || (wav.Length & 1) != 0 || !wav.AsSpan(0, 4).SequenceEqual("RIFF"u8) ||
                !wav.AsSpan(8, 8).SequenceEqual("WAVEfmt "u8) || BitConverter.ToUInt16(wav, 20) != 1 ||
                BitConverter.ToUInt16(wav, 22) != 1 || BitConverter.ToInt32(wav, 24) != 24000 ||
                BitConverter.ToInt16(wav, 34) != 16 || !wav.AsSpan(36, 4).SequenceEqual("data"u8) ||
                BitConverter.ToInt32(wav, 40) != wav.Length - 44) return null;
            return wav[44..];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal async IAsyncEnumerable<byte[]> Speak(string text, string voice,
        [EnumeratorCancellation] CancellationToken token)
    {
        int speaker = VoiceIndex(voice);
        token.ThrowIfCancellationRequested();
        if (await TryPhrase(text, speaker, token).ConfigureAwait(false) is { } cached)
        {
            token.ThrowIfCancellationRequested();
            yield return cached;
            yield break;
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<byte[]>? next = null;
        try
        {
            foreach (var line in Sentences(text))
            {
                token.ThrowIfCancellationRequested();
                var previous = next;
                next = Run(x => x.Say(line, speaker, stop.Token), stop.Token);
                if (previous != null) yield return await previous.ConfigureAwait(false);
            }
            if (next != null) yield return await next.ConfigureAwait(false);
        }
        finally
        {
            stop.Cancel();
            if (next != null && !next.IsCompletedSuccessfully)
                try { await next.ConfigureAwait(false); } catch (Exception) { /* already reported or superseded */ }
        }
    }

    internal static byte[] Wav(byte[] pcm, int rate)
    {
        if (pcm.Length < rate / 2 || pcm.Length % 2 != 0) throw new InvalidDataException("录音太短，请再说一遍。");
        bool audible = false;
        for (int i = 0; i < pcm.Length; i += 2)
            if (Math.Abs((int)BitConverter.ToInt16(pcm, i)) > 96) { audible = true; break; }
        if (!audible) throw new InvalidDataException("没收到声音，请检查麦克风权限和输入设备。");
        using var data = new MemoryStream(44 + pcm.Length);
        using var file = new BinaryWriter(data);
        file.Write("RIFF"u8); file.Write(36 + pcm.Length); file.Write("WAVEfmt "u8);
        file.Write(16); file.Write((short)1); file.Write((short)1); file.Write(rate); file.Write(rate * 2);
        file.Write((short)2); file.Write((short)16); file.Write("data"u8); file.Write(pcm.Length); file.Write(pcm);
        return data.ToArray();
    }
}
