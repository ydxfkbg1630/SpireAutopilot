using System.Runtime.InteropServices;
using Godot;

namespace SpireAutopilot;

public partial class AutopilotPanel
{
    private PartyChatThread? dictatingTo;
    internal void FocusDictation(bool mobile)
    {
        if (!IsInstanceValid(chatInput) || !chatInput.IsVisibleInTree()) return;
        dictatingTo = chatThread;
        chatInput.GrabFocus();
        if (mobile && DisplayServer.HasFeature(DisplayServer.Feature.VirtualKeyboard))
            DisplayServer.VirtualKeyboardShow(chatInput.Text, chatInput.GetGlobalRect());
    }
}

internal abstract class PetMicrophone : IDisposable
{
    public const int Seconds = 20;
    public abstract byte[] Finish();
    public abstract void Dispose();
    public static PetMicrophone Open(Node owner)
    {
        if (OperatingSystem.IsWindows()) return new WaveInput();
        return OpenPortable(owner);
    }

    private static PetMicrophone OpenPortable(Node owner)
    {
        bool mobile = OperatingSystem.IsAndroid() || OS.GetName() == "Android";
        if (mobile || OperatingSystem.IsMacOS())
        {
            try
            {
                if (!mobile) return new MacInput();
                if (!OS.GetGrantedPermissions().Any(p => p is "RECORD_AUDIO" or "android.permission.RECORD_AUDIO")
                    && !OS.RequestPermission("RECORD_AUDIO"))
                    throw new InvalidDataException("请允许录音后重试。若启动器没有录音权限，点键盘麦克风说话。");
                return new AndroidInput();
            }
            catch (Exception ex) when (ex is InvalidDataException or DllNotFoundException or EntryPointNotFoundException)
            {
                if (owner is AutopilotPanel panel) panel.FocusDictation(mobile);
                if (ex is InvalidDataException) throw;
                throw new InvalidDataException(mobile ? "请点键盘麦克风说话。" : "请用 Mac 听写输入。");
            }
        }
        return new GodotInput(owner);
    }

    // Audio input can be disabled when the game starts. Open a capture stream
    // only while the record button is active, independent of the game mixer.
    private sealed class AndroidInput : PetMicrophone
    {
        private const string Lib = "libaaudio.so";
        [DllImport(Lib)] private static extern int AAudio_createStreamBuilder(out nint builder);
        [DllImport(Lib)] private static extern void AAudioStreamBuilder_setDirection(nint builder, int direction);
        [DllImport(Lib)] private static extern void AAudioStreamBuilder_setFormat(nint builder, int format);
        [DllImport(Lib)] private static extern void AAudioStreamBuilder_setChannelCount(nint builder, int channels);
        [DllImport(Lib)] private static extern int AAudioStreamBuilder_openStream(nint builder, out nint stream);
        [DllImport(Lib)] private static extern int AAudioStreamBuilder_delete(nint builder);
        [DllImport(Lib)] private static extern int AAudioStream_getSampleRate(nint stream);
        [DllImport(Lib)] private static extern int AAudioStream_requestStart(nint stream);
        [DllImport(Lib)] private static extern int AAudioStream_read(nint stream, [Out] short[] data, int frames, long timeoutNanos);
        [DllImport(Lib)] private static extern int AAudioStream_close(nint stream);

        private const string Hint = "请检查启动器的麦克风权限，或点键盘麦克风说话。";
        private readonly int rate;
        private readonly short[] samples;
        private readonly System.Threading.Thread reader;
        private volatile bool stop;
        private int count;
        private bool failed;
        internal AndroidInput()
        {
            if (AAudio_createStreamBuilder(out nint builder) != 0) throw new InvalidDataException(Hint);
            nint stream;
            try
            {
                AAudioStreamBuilder_setDirection(builder, 1); // AAUDIO_DIRECTION_INPUT
                AAudioStreamBuilder_setFormat(builder, 1); // AAUDIO_FORMAT_PCM_I16
                AAudioStreamBuilder_setChannelCount(builder, 1);
                if (AAudioStreamBuilder_openStream(builder, out stream) != 0) throw new InvalidDataException(Hint);
            }
            finally { AAudioStreamBuilder_delete(builder); }
            try
            {
                rate = AAudioStream_getSampleRate(stream);
                if (rate is < 8000 or > 192000 || AAudioStream_requestStart(stream) != 0)
                    throw new InvalidDataException(Hint);
                samples = new short[rate * Seconds];
                reader = new System.Threading.Thread(() => Read(stream)) { IsBackground = true, Name = "SpireVoice" };
                reader.Start();
            }
            catch { AAudioStream_close(stream); throw; }
        }

        private void Read(nint stream)
        {
            try
            {
                var chunk = new short[rate / 50];
                while (!stop && count < samples.Length)
                {
                    int n = AAudioStream_read(stream, chunk, chunk.Length, 25_000_000);
                    if (n < 0 || n > chunk.Length) { failed = true; break; }
                    n = Math.Min(n, samples.Length - count);
                    Array.Copy(chunk, 0, samples, count, n);
                    count += n;
                }
            }
            catch (Exception) { failed = true; }
            finally { AAudioStream_close(stream); } // Only the reader may close its live stream.
        }

        public override byte[] Finish()
        {
            stop = true;
            if (!reader.Join(150) || failed) throw new InvalidDataException(Hint);
            return PetVoice.Wav(MemoryMarshal.AsBytes(samples.AsSpan(0, count)).ToArray(), rate);
        }
        public override void Dispose() => stop = true;
    }

    // Godot initializes its CoreAudio input unit at startup. A late toggle of
    // audio/driver/enable_input cannot create that unit in an exported game.
    private sealed class MacInput : PetMicrophone
    {
        private const string Cf = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        private const string Audio = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";
        private const string Hint = "请在 Mac「隐私与安全性」中允许游戏使用麦克风，或用键盘听写。";
        private const int Rate = 16000, Chunk = 3200;
        [StructLayout(LayoutKind.Sequential)]
        private struct Format
        {
            public double SampleRate;
            public uint Id, Flags, PacketBytes, PacketFrames, FrameBytes, Channels, Bits, Reserved;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct BufferHeader
        {
            public uint Capacity;
            public nint Data;
            public uint Length;
        }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void InputCallback(nint context, nint queue, nint buffer, nint time, uint count, nint packets);
        [DllImport(Cf)] private static extern nint CFBundleGetMainBundle();
        [DllImport(Cf)] private static extern nint CFStringCreateWithCString(nint alloc, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, uint encoding);
        [DllImport(Cf)] private static extern nint CFBundleGetValueForInfoDictionaryKey(nint bundle, nint key);
        [DllImport(Cf)] private static extern nuint CFGetTypeID(nint obj);
        [DllImport(Cf)] private static extern nuint CFStringGetTypeID();
        [DllImport(Cf)] private static extern nint CFStringGetLength(nint str);
        [DllImport(Cf)] private static extern void CFRelease(nint obj);
        [DllImport(Audio)] private static extern int AudioQueueNewInput(ref Format format, InputCallback callback, nint context,
            nint loop, nint mode, uint flags, out nint queue);
        [DllImport(Audio)] private static extern int AudioQueueAllocateBuffer(nint queue, uint capacity, out nint buffer);
        [DllImport(Audio)] private static extern int AudioQueueEnqueueBuffer(nint queue, nint buffer, uint count, nint packets);
        [DllImport(Audio)] private static extern int AudioQueueStart(nint queue, nint time);
        [DllImport(Audio)] private static extern int AudioQueueDispose(nint queue, byte immediate);

        private readonly InputCallback callback;
        private readonly byte[] pcm = new byte[Rate * 2 * Seconds];
        private nint queue;
        private int bytes;
        private volatile bool stop, failed;
        private static bool HasUsageDescription()
        {
            nint bundle = CFBundleGetMainBundle();
            if (bundle == 0) return false;
            nint key = CFStringCreateWithCString(0, "NSMicrophoneUsageDescription", 0x08000100);
            if (key == 0) return false;
            try
            {
                nint value = CFBundleGetValueForInfoDictionaryKey(bundle, key);
                return value != 0 && CFGetTypeID(value) == CFStringGetTypeID() && CFStringGetLength(value) > 0;
            }
            finally { CFRelease(key); }
        }

        internal MacInput()
        {
            // macOS can terminate a process which requests an undeclared privacy resource.
            if (!HasUsageDescription()) throw new InvalidDataException("当前游戏未声明麦克风权限，请用 Mac 听写输入。");
            callback = Receive;
            var format = new Format
            {
                SampleRate = Rate, Id = 0x6c70636d, Flags = 12, // 'lpcm', signed integer, packed
                PacketBytes = 2, PacketFrames = 1, FrameBytes = 2, Channels = 1, Bits = 16
            };
            if (AudioQueueNewInput(ref format, callback, 0, 0, 0, 0, out queue) != 0)
                throw new InvalidDataException(Hint);
            try
            {
                for (int i = 0; i < 3; i++)
                    if (AudioQueueAllocateBuffer(queue, Chunk, out nint buffer) != 0 ||
                        AudioQueueEnqueueBuffer(queue, buffer, 0, 0) != 0) throw new InvalidDataException(Hint);
                if (AudioQueueStart(queue, 0) != 0) throw new InvalidDataException(Hint);
            }
            catch { Dispose(); throw; }
        }

        private void Receive(nint context, nint handle, nint buffer, nint time, uint count, nint packets)
        {
            if (stop) return;
            try
            {
                var h = Marshal.PtrToStructure<BufferHeader>(buffer);
                if (h.Data == 0 || h.Length > h.Capacity || h.Length > Chunk) { failed = true; return; }
                int size = Math.Min((int)h.Length, pcm.Length - bytes);
                Marshal.Copy(h.Data, pcm, bytes, size);
                bytes += size;
                if (!stop && bytes < pcm.Length && AudioQueueEnqueueBuffer(handle, buffer, 0, 0) != 0 && !stop)
                    failed = true;
            }
            catch (Exception) { failed = true; } // Never unwind through CoreAudio.
        }
        public override byte[] Finish()
        {
            Dispose();
            if (failed || bytes == 0) throw new InvalidDataException(Hint);
            return PetVoice.Wav(pcm[..bytes], Rate);
        }
        public override void Dispose()
        {
            stop = true;
            if (queue == 0) return;
            AudioQueueDispose(queue, 1);
            queue = 0;
            GC.KeepAlive(callback);
        }
    }

    // The Windows game ships with input disabled in project settings. Capture
    // from the default microphone directly, without looping game audio back.
    private sealed class WaveInput : PetMicrophone
    {
        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        private struct Format
        {
            public ushort Tag, Channels;
            public uint Rate, BytesPerSec;
            public ushort Align, Bits, Extra;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct Header
        {
            public IntPtr Data;
            public uint Length, Recorded;
            public UIntPtr User;
            public uint Flags, Loops;
            public IntPtr Next, Reserved;
        }
        [DllImport("winmm.dll")] private static extern uint waveInOpen(out IntPtr handle, uint id, ref Format format, IntPtr callback, IntPtr instance, uint flags);
        [DllImport("winmm.dll")] private static extern uint waveInPrepareHeader(IntPtr handle, IntPtr header, int length);
        [DllImport("winmm.dll")] private static extern uint waveInAddBuffer(IntPtr handle, IntPtr header, int length);
        [DllImport("winmm.dll")] private static extern uint waveInStart(IntPtr handle);
        [DllImport("winmm.dll")] private static extern uint waveInReset(IntPtr handle);
        [DllImport("winmm.dll")] private static extern uint waveInUnprepareHeader(IntPtr handle, IntPtr header, int length);
        [DllImport("winmm.dll")] private static extern uint waveInClose(IntPtr handle);

        private const int Rate = 16000, Capacity = Rate * 2 * Seconds;
        private readonly int size = Marshal.SizeOf<Header>();
        private IntPtr device, header, buffer;
        private bool prepared;
        internal WaveInput()
        {
            try
            {
                var format = new Format { Tag = 1, Channels = 1, Rate = Rate, BytesPerSec = Rate * 2, Align = 2, Bits = 16 };
                Check(waveInOpen(out device, uint.MaxValue, ref format, IntPtr.Zero, IntPtr.Zero, 0));
                buffer = Marshal.AllocHGlobal(Capacity);
                header = Marshal.AllocHGlobal(size);
                Marshal.StructureToPtr(new Header { Data = buffer, Length = Capacity }, header, false);
                Check(waveInPrepareHeader(device, header, size));
                prepared = true;
                Check(waveInAddBuffer(device, header, size));
                Check(waveInStart(device));
            }
            catch { Dispose(); throw; }
        }
        private static void Check(uint result)
        {
            if (result != 0) throw new InvalidDataException("请检查 Windows 麦克风权限和默认录音设备。");
        }
        public override byte[] Finish()
        {
            Check(waveInReset(device));
            var h = Marshal.PtrToStructure<Header>(header);
            var pcm = new byte[Math.Min(h.Recorded, Capacity)];
            Marshal.Copy(buffer, pcm, 0, pcm.Length);
            return PetVoice.Wav(pcm, Rate);
        }
        public override void Dispose()
        {
            if (device != IntPtr.Zero)
            {
                waveInReset(device);
                if (prepared && waveInUnprepareHeader(device, header, size) != 0) return;
                waveInClose(device);
                device = IntPtr.Zero;
            }
            if (header != IntPtr.Zero) { Marshal.FreeHGlobal(header); header = IntPtr.Zero; }
            if (buffer != IntPtr.Zero) { Marshal.FreeHGlobal(buffer); buffer = IntPtr.Zero; }
        }
    }

    private sealed class GodotInput : PetMicrophone
    {
        private readonly string bus = "SpireVoice_" + Guid.NewGuid().ToString("N");
        private readonly AudioStreamPlayer mic = new();
        private readonly AudioEffectCapture capture = new() { BufferLength = Seconds + 1 };
        private readonly int rate = (int)AudioServer.GetMixRate();
        private readonly bool enabled = ProjectSettings.GetSetting("audio/driver/enable_input").AsBool();
        public GodotInput(Node owner)
        {
            try
            {
                if (!enabled) ProjectSettings.SetSetting("audio/driver/enable_input", true);
                AudioServer.AddBus();
                int i = AudioServer.BusCount - 1;
                AudioServer.SetBusName(i, bus);
                AudioServer.AddBusEffect(i, capture);
                AudioServer.SetBusMute(i, true);
                mic.Stream = new AudioStreamMicrophone();
                mic.Bus = bus;
                owner.AddChild(mic);
                mic.Play();
            }
            catch { Dispose(); throw; }
        }
        public override byte[] Finish()
        {
            int count = Math.Min(rate * Seconds, capture.GetFramesAvailable());
            if (count == 0) throw new InvalidDataException("请检查游戏录音权限，或用键盘语音输入。");
            var frames = capture.GetBuffer(count);
            var pcm = new short[frames.Length];
            for (int i = 0; i < frames.Length; i++)
                pcm[i] = (short)(32767 * Math.Clamp((frames[i].X + frames[i].Y) * .5f, -1f, 1f));
            return PetVoice.Wav(MemoryMarshal.AsBytes(pcm.AsSpan()).ToArray(), rate);
        }
        public override void Dispose()
        {
            if (GodotObject.IsInstanceValid(mic)) { mic.Stop(); mic.QueueFree(); }
            int i = AudioServer.GetBusIndex(bus);
            if (i > 0) AudioServer.RemoveBus(i);
            if (!enabled) ProjectSettings.SetSetting("audio/driver/enable_input", false);
        }
    }
}
