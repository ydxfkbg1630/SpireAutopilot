using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Text;
using System.Text.Json;

namespace SpireAutopilot;

// A single resident CPU policy per game. Only immutable observation bytes cross
// the pipe. The model never receives a game object, account token or API key.
internal sealed class CoSpiralWorker : IDisposable
{
    internal sealed record Result(int id, int row, float[]? scores, double ms, string? error);
    private CoSpiralProcess? child;
    private readonly object gate = new();
    private bool disposed, firstFrame;
    internal static readonly string Root = Path.GetDirectoryName(typeof(CoSpiralWorker).Assembly.Location)!;
    internal static readonly string Folder = Path.Combine(Root, "coop");
    private static readonly string Python = Path.Combine(Root, "advisor", "runtime", "python.exe");
    private static readonly string Script = Path.Combine(Folder, "worker.py");
    internal static bool Installed { get; } = OperatingSystem.IsWindows() && File.Exists(Python) && File.Exists(Script) &&
        File.Exists(Path.Combine(Folder, "CoSpiralEncoder.dll")) &&
        File.Exists(Path.Combine(Folder, "weights", "cospiral-2-4p.safetensors"));

    private CoSpiralProcess EnsureStarted()
    {
        if (child is { HasExited: false }) return child;
        child?.Dispose();
        child = null;
        firstFrame = true;
        return child = CoSpiralProcess.Start(Python, Script);
    }

    internal void Preload()
    {
        if (!Installed) return;
        _ = Task.Run(() =>
        {
            try { lock (gate) if (!disposed) EnsureStarted(); }
            // Score reports any persistent startup failure through the usual fallback.
            catch (Exception e) when (e is IOException or InvalidOperationException or Win32Exception) { }
        });
    }

    // A cancelled screen may still have an in-flight reply. Drain it before allowing
    // the next screen (or combat) to write to this process.
    private readonly SemaphoreSlim pipe = new(1, 1);

    internal async Task<Result> Score(int id, byte[] team, byte[][] seats, int seat, bool reset,
        bool room = false, int commitId = -1, int commitRow = -1)
    {
        await pipe.WaitAsync().ConfigureAwait(false);
        try { return await Exchange(id, team, seats, seat, reset, room, commitId, commitRow).ConfigureAwait(false); }
        finally { pipe.Release(); }
    }

    private async Task<Result> Exchange(int id, byte[] team, byte[][] seats, int seat, bool reset,
        bool room, int commitId, int commitRow)
    {
        CoSpiralProcess p;
        bool cold;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            p = EnsureStarted();
            cold = firstFrame;
            firstFrame = false;
        }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(cold ? 35 : 3));
            var request = JsonSerializer.Serialize(new { id, team, seats = seats.Select((b, i) => (i,b))
                .ToDictionary(x => x.i, x => x.b), seat, reset = cold || reset, room, commitId, commitRow });
            var line = await p.Exchange(request, timeout.Token).ConfigureAwait(false);
            var r = JsonSerializer.Deserialize<Result>(line ?? throw new IOException("模型进程已退出"));
            if (r == null || r.id != id || r.error != null || r.scores == null)
                throw new InvalidDataException(r?.error ?? "联机模型回复序号错误");
            return r;
        }
        catch
        {
            lock (gate) if (ReferenceEquals(child, p)) Stop();
            throw;
        }
    }

    private void Stop()
    {
        child?.Dispose();
        child = null;
    }

    public void Dispose()
    {
        lock (gate) { disposed = true; Stop(); }
    }
}

// The Windows package ships python.exe. Process.Start with stdio redirection on
// the game's .NET 9 can inherit a concurrently open current_run_mp.save.tmp.
// Use the same restricted startup for preload, first use and worker restarts.
internal sealed class CoSpiralProcess : IDisposable
{
    private readonly SafeProcessHandle process;
    private readonly StreamWriter input;
    private readonly StreamReader output;
    private readonly Stream errors;

    private CoSpiralProcess(SafeProcessHandle process, Stream stdin, Stream stdout, Stream stderr)
    {
        this.process = process;
        input = new StreamWriter(stdin, new UTF8Encoding(false)) { AutoFlush = true };
        output = new StreamReader(stdout, Encoding.UTF8);
        errors = stderr;
        _ = DrainErrors();
    }

    private async Task DrainErrors()
    {
        try { await errors.CopyToAsync(Stream.Null).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    internal bool HasExited => WaitForSingleObject(process, 0) == 0;

    internal async Task<string?> Exchange(string request, CancellationToken token)
    {
        // A synchronous anonymous pipe may have a blocking read or write already
        // in progress when the deadline expires. Closing the peer unblocks both.
        using var registration = token.Register(Abort);
        await input.WriteLineAsync(request.AsMemory(), token).ConfigureAwait(false);
        return await output.ReadLineAsync(token).ConfigureAwait(false);
    }

    private void Abort()
    {
        try { if (!HasExited) TerminateProcess(process, 1); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        Abort();
        process.Dispose();
        // Discard buffered data instead of flushing a dead or mid-write pipe.
        input.BaseStream.Dispose();
        output.BaseStream.Dispose();
        errors.Dispose();
    }

    internal static CoSpiralProcess Start(string python, string script)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var env = new ProcessStartInfo(python).Environment;
        foreach (string k in env.Keys.ToArray())
            if (k.Contains("API_KEY", StringComparison.OrdinalIgnoreCase) || k.StartsWith("PYTHON", StringComparison.OrdinalIgnoreCase))
                env.Remove(k);
        env["OMP_NUM_THREADS"] = env["MKL_NUM_THREADS"] = "2";
        string block = string.Concat(env.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase)
            .Select(k => $"{k.Key}={k.Value}\0")) + "\0";
        var command = new StringBuilder($"\"{python}\" -B -u -X utf8 \"{script}\"");

        AnonymousPipeServerStream? stdin = null, stdout = null, stderr = null;
        SafeProcessHandle? process = null;
        try
        {
            stdin = new(PipeDirection.Out, HandleInheritability.Inheritable);
            stdout = new(PipeDirection.In, HandleInheritability.Inheritable);
            stderr = new(PipeDirection.In, HandleInheritability.Inheritable);
            try
            {
                process = Launch(python, command, block, Path.GetDirectoryName(script)!,
                    stdin.ClientSafePipeHandle.DangerousGetHandle(), stdout.ClientSafePipeHandle.DangerousGetHandle(),
                    stderr.ClientSafePipeHandle.DangerousGetHandle());
            }
            finally
            {
                stdin.DisposeLocalCopyOfClientHandle();
                stdout.DisposeLocalCopyOfClientHandle();
                stderr.DisposeLocalCopyOfClientHandle();
            }
            return new CoSpiralProcess(process, stdin, stdout, stderr);
        }
        catch
        {
            if (process != null) { TerminateProcess(process, 1); process.Dispose(); }
            stdin?.Dispose();
            stdout?.Dispose();
            stderr?.Dispose();
            throw;
        }
    }

    private static SafeProcessHandle Launch(string exe, StringBuilder command, string environment, string cwd,
        nint stdin, nint stdout, nint stderr)
    {
        const int UseStdHandles = 0x100, NoWindow = 0x08000000, ExtendedStartupInfo = 0x00080000, UnicodeEnvironment = 0x400;
        const int HandleList = 0x20002; // PROC_THREAD_ATTRIBUTE_HANDLE_LIST
        nuint bytes = 0;
        InitializeProcThreadAttributeList(0, 1, 0, ref bytes);
        if (bytes == 0) throw new Win32Exception();
        nint list = Marshal.AllocHGlobal(checked((int)bytes));
        try
        {
            if (!InitializeProcThreadAttributeList(list, 1, 0, ref bytes)) throw new Win32Exception();
            nint handles = 0;
            try
            {
                int length = 3 * IntPtr.Size;
                handles = Marshal.AllocHGlobal(length);
                Marshal.Copy(new[] { stdin, stdout, stderr }, 0, handles, 3);
                if (!UpdateProcThreadAttribute(list, 0, HandleList, handles, (nuint)length, 0, 0))
                    throw new Win32Exception();
                var start = new StartupInfoEx
                {
                    cb = Marshal.SizeOf<StartupInfoEx>(), flags = UseStdHandles, stdin = stdin, stdout = stdout,
                    stderr = stderr, attributes = list
                };
                if (!CreateProcessW(exe, command, 0, 0, true, NoWindow | ExtendedStartupInfo | UnicodeEnvironment,
                    environment, cwd, ref start, out var child))
                    throw new Win32Exception();
                CloseHandle(child.thread);
                return new SafeProcessHandle(child.process, ownsHandle: true);
            }
            finally
            {
                DeleteProcThreadAttributeList(list);
                Marshal.FreeHGlobal(handles);
            }
        }
        finally { Marshal.FreeHGlobal(list); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public int cb;
        public nint reserved, desktop, title;
        public int x, y, width, height, charsX, charsY, fill, flags;
        public short show, reservedSize;
        public nint reservedData, stdin, stdout, stderr, attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo { public nint process, thread; public int pid, tid; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint bytes);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, int flags, nuint attribute, nint value, nuint size, nint old, nint returned);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateProcessW(string exe, StringBuilder command, nint processAttributes, nint threadAttributes,
        bool inherit, int flags, string environment, string cwd, ref StartupInfoEx startup, out ProcessInfo child);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint code);
}
