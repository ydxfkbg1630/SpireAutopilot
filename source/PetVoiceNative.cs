using System.Runtime.InteropServices;

namespace SpireAutopilot;

// Only the bundled 64-bit sherpa-onnx v2.0.4 ABI. The layouts below use the
// offsets in sherpa-onnx/c-api/c-api.h. Unused submodels must stay zeroed.
internal sealed class PetVoiceNative : IDisposable
{
    [StructLayout(LayoutKind.Explicit, Size = 640)]
    private struct RecognizerConfig
    {
        [FieldOffset(0)] public int SampleRate;
        [FieldOffset(4)] public int Features;
        [FieldOffset(32)] public nint Paraformer;
        [FieldOffset(104)] public nint Tokens;
        [FieldOffset(112)] public int Threads;
        [FieldOffset(120)] public nint Provider;
        [FieldOffset(128)] public nint Type;
        [FieldOffset(544)] public nint Decode;
        [FieldOffset(552)] public int Paths;
    }

    [StructLayout(LayoutKind.Explicit, Size = 456)]
    private struct SynthConfig
    {
        [FieldOffset(0)] public nint VitsModel;
        [FieldOffset(8)] public nint VitsLexicon;
        [FieldOffset(16)] public nint VitsTokens;
        [FieldOffset(32)] public float VitsNoise;
        [FieldOffset(36)] public float VitsDurationNoise;
        [FieldOffset(40)] public float VitsLength;
        [FieldOffset(56)] public int Threads;
        [FieldOffset(64)] public nint Provider;
        [FieldOffset(128)] public nint Model;
        [FieldOffset(136)] public nint Voices;
        [FieldOffset(144)] public nint Tokens;
        [FieldOffset(152)] public nint Data;
        [FieldOffset(160)] public float Length;
        [FieldOffset(176)] public nint Lexicon;
        [FieldOffset(184)] public nint Language;
        [FieldOffset(424)] public nint Rules;
        [FieldOffset(432)] public int Sentences;
        [FieldOffset(448)] public float Silence;
    }

    [StructLayout(LayoutKind.Explicit, Size = 104)]
    private struct Generation
    {
        [FieldOffset(0)] public float Silence;
        [FieldOffset(4)] public float Speed;
        [FieldOffset(8)] public int Speaker;
        [FieldOffset(40)] public int Steps;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint VersionString();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint CreateRecognizer(ref RecognizerConfig c);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint CreateSynth(ref SynthConfig c);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint ReadPtr(nint arg);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SampleRate(nint model);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Release(nint arg);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Accept(nint stream, int rate, [In] float[] data, int count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Decode(nint model, nint stream);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint Generate(nint model,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string text, ref Generation config, nint callback, nint arg);

    private sealed class Strings : IDisposable
    {
        private readonly List<nint> allocated = [];
        public nint Get(string text)
        {
            nint p = Marshal.StringToCoTaskMemUTF8(text);
            allocated.Add(p);
            return p;
        }
        public void Dispose() { foreach (nint p in allocated) Marshal.FreeCoTaskMem(p); }
    }

    private static readonly int Threads = Math.Clamp(Environment.ProcessorCount / 4, 1, 3);
    private readonly nint lib;
    private readonly string root;
    private nint recognizer, tts;
    private readonly bool dafeiyu;
    private bool piper;
    private T Export<T>(string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(lib, "SherpaOnnx" + name));

    public PetVoiceNative(string root, string native, string file)
    {
        this.root = root;
        dafeiyu = PetVoice.HasFish(root);
        if (IntPtr.Size != 8) throw new PlatformNotSupportedException();
        string runtime = Path.Combine(native, PetVoice.RuntimeLibrary);
        // Android Full may already host a newer ORT for SpireAdvisor. Reuse its
        // compatible C API; keep the standalone copy for Light and other hosts.
        nint ort = 0;
        if (PetVoice.Platform == "android-arm64") NativeLibrary.TryLoad(PetVoice.RuntimeLibrary, out ort);
        if (ort == 0) ort = NativeLibrary.Load(runtime);
        var apiBase = Marshal.GetDelegateForFunctionPointer<VersionString>(NativeLibrary.GetExport(ort, "OrtGetApiBase"))();
        if (apiBase == 0) throw new InvalidDataException("请更新语音运行库。");
        var getOrtVersion = Marshal.GetDelegateForFunctionPointer<VersionString>(Marshal.ReadIntPtr(apiBase, IntPtr.Size));
        if (!Version.TryParse(Marshal.PtrToStringUTF8(getOrtVersion())?.Split('-')[0], out var ortVersion) ||
            ortVersion.Major != 1 || ortVersion.Minor < 28)
            throw new InvalidDataException("语音需要 ONNX Runtime 1.28 或更新的 1.x 版本，请更新语音包及 ONNX 前置。");
        lib = NativeLibrary.Load(Path.Combine(native, file));
        var version = Marshal.PtrToStringUTF8(Export<VersionString>("GetVersionStr")());
        if (version?.TrimStart('v') != "2.0.4") throw new InvalidDataException("语音运行库版本不符，请更新离线语音包。");
    }

    private void LoadRecognizer()
    {
        if (recognizer == 0)
        {
            using var str = new Strings();
            var config = new RecognizerConfig
            {
                SampleRate = 16000, Features = 80, Threads = Threads, Provider = str.Get("cpu"),
                Type = str.Get("paraformer"), Decode = str.Get("greedy_search"), Paths = 4,
                Paraformer = str.Get(Path.Combine(root, "models", "asr", "model.int8.onnx")),
                Tokens = str.Get(Path.Combine(root, "models", "asr", "tokens.txt"))
            };
            recognizer = Export<CreateRecognizer>("CreateOfflineRecognizer")(ref config);
            if (recognizer == 0) throw new InvalidDataException("中文识别模型加载失败，请检查离线语音包。");
        }
    }

    public string Listen(float[] samples, int rate, CancellationToken ct)
    {
        LoadRecognizer();
        ct.ThrowIfCancellationRequested();
        var stream = Export<ReadPtr>("CreateOfflineStream")(recognizer);
        if (stream == 0) throw new InvalidDataException("请重新录音。");
        try
        {
            Export<Accept>("AcceptWaveformOffline")(stream, rate, samples, samples.Length);
            Export<Decode>("DecodeOfflineStream")(recognizer, stream);
            ct.ThrowIfCancellationRequested();
            var result = Export<ReadPtr>("GetOfflineStreamResult")(stream);
            if (result == 0) return "";
            try { return Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(result))?.Trim() ?? ""; }
            finally { Export<Release>("DestroyOfflineRecognizerResult")(result); }
        }
        finally { Export<Release>("DestroyOfflineStream")(stream); }
    }

    private void LoadSynth()
    {
        if (tts == 0)
        {
            using var str = new Strings();
            string FileName(string name) => Path.Combine(root, "models", dafeiyu ? "dafeiyu" : "tts", name);
            string List(params string[] names) => string.Join(",", names.Select(FileName).Where(File.Exists));
            string rules = dafeiyu ? List("phone.fst", "date.fst", "number.fst") :
                List("phone-zh.fst", "date-zh.fst", "number-zh.fst");
            var config = new SynthConfig
            {
                Threads = Threads, Provider = str.Get("cpu"),
                Rules = rules.Length == 0 ? 0 : str.Get(rules), Sentences = 1, Silence = .25f
            };
            if (dafeiyu)
            {
                config.VitsModel = str.Get(FileName("model.onnx"));
                config.VitsLexicon = str.Get(FileName("lexicon.txt"));
                config.VitsTokens = str.Get(FileName("tokens.txt"));
                config.VitsNoise = .55f;
                config.VitsDurationNoise = .55f;
                config.VitsLength = 1f;
            }
            else
            {
                config.Model = str.Get(FileName("model.int8.onnx"));
                config.Voices = str.Get(FileName("voices.bin"));
                config.Tokens = str.Get(FileName("tokens.txt"));
                config.Lexicon = str.Get(List("lexicon-zh.txt", "lexicon-us-en.txt"));
                config.Length = 1f;
            }
            tts = Export<CreateSynth>("CreateOfflineTts")(ref config);
            if (tts == 0) throw new InvalidDataException("朗读模型加载失败，请检查离线语音包。");
            piper = dafeiyu && Export<SampleRate>("OfflineTtsSampleRate")(tts) == 22050;
        }
    }

    internal void Prepare()
    {
        LoadRecognizer();
        LoadSynth();
    }

    public byte[] Say(string text, int speaker, CancellationToken ct)
    {
        LoadSynth();
        ct.ThrowIfCancellationRequested();
        // The fish checkpoint exposes exactly one neural speaker. Party members use
        // different cadences and small pitch offsets, never out-of-range speaker IDs.
        float speed = dafeiyu ? speaker switch { 1 => .97f, 2 => 1.10f, _ => 1.04f } : 1f;
        if (piper) speed *= 1.18f;
        var options = new Generation { Speaker = dafeiyu ? 0 : speaker, Speed = speed, Silence = .25f, Steps = 5 };
        nint audio = Export<Generate>("OfflineTtsGenerateWithConfig")(tts, text, ref options, 0, 0);
        if (audio == 0) throw new InvalidDataException("这段话暂时无法朗读。");
        try
        {
            ct.ThrowIfCancellationRequested();
            nint data = Marshal.ReadIntPtr(audio);
            int n = Marshal.ReadInt32(audio, 8);
            int rate = Marshal.ReadInt32(audio, 12);
            if (data == 0 || rate is < 16000 or > 48000 || n <= 0 || n > rate * 90)
                throw new InvalidDataException("语音数据异常，请重新试听。");
            var raw = new float[n];
            Marshal.Copy(data, raw, 0, n);
            double pitch = dafeiyu ? speaker switch { 1 => .952, 2 => 1.045, _ => 1.0 } : 1.0;
            return ToPcm(raw, rate * pitch);
        }
        finally { Export<Release>("DestroyOfflineTtsGeneratedAudio")(audio); }
    }

    // The player and preview cache both use mono PCM at 24 kHz. A polyphase
    // windowed sinc prevents high-frequency hiss when downsampling MeloTTS.
    internal static byte[] ToPcm(float[] raw, double rate)
    {
        const int taps = 32, phases = 160;
        double step = rate / 24000;
        int count = (int)Math.Round(raw.Length / step);
        var pcm = new byte[count * 2];
        var samples = MemoryMarshal.Cast<byte, short>(pcm.AsSpan());
        static short Quantize(float x) => (short)Math.Clamp(x * 32767f, -32767f, 32767f);
        if (rate == 24000)
        {
            for (int i = 0; i < count; i++) samples[i] = Quantize(raw[i]);
            return pcm;
        }
        double cutoff = .92 / Math.Max(1, step);
        var coeffs = new float[taps * phases];
        for (int p = 0; p < phases; p++)
        {
            double total = 0;
            for (int j = 0; j < taps; j++)
            {
                double x = j - (taps/2 - 1) - (double)p / phases;
                double a = Math.PI * x * cutoff;
                double weight = (a == 0 ? 1 : Math.Sin(a)/a) * (.5 + .5 * Math.Cos(2 * Math.PI * x / taps));
                total += weight;
                coeffs[p*taps + j] = (float)weight;
            }
            for (int j = 0; j < taps; j++) coeffs[p*taps + j] /= (float)total;
        }
        for (int i = 0; i < count; i++)
        {
            double pos = i * step;
            int start = (int)pos - (taps/2 - 1);
            int offset = (int)((pos - (int)pos) * phases) * taps;
            int end = Math.Min(taps, raw.Length - start);
            float sum = 0;
            for (int j = Math.Max(0, -start); j < end; j++) sum += raw[start + j] * coeffs[offset + j];
            samples[i] = Quantize(sum);
        }
        return pcm;
    }

    public void Dispose()
    {
        if (recognizer != 0) { Export<Release>("DestroyOfflineRecognizer")(recognizer); recognizer = 0; }
        if (tts != 0) { Export<Release>("DestroyOfflineTts")(tts); tts = 0; }
    }
}
