using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace SpireAutopilot;

// A single resident CPU policy per game. Only immutable observation bytes cross
// the pipe. The model never receives a game object, account token or API key.
internal sealed class CoSpiralWorker : IDisposable
{
    internal sealed record Result(int id, int row, float[]? scores, double ms, string? error);
    private Process? child;
    private readonly object gate = new();
    private bool disposed, firstFrame;
    internal static readonly string Root = Path.GetDirectoryName(typeof(CoSpiralWorker).Assembly.Location)!;
    internal static readonly string Folder = Path.Combine(Root, "coop");
    private static readonly string Python = Path.Combine(Root, "advisor", "runtime", "python.exe");
    private static readonly string Script = Path.Combine(Folder, "worker.py");
    internal static bool Installed { get; } = File.Exists(Python) && File.Exists(Script) &&
        File.Exists(Path.Combine(Folder, "CoSpiralEncoder.dll")) &&
        File.Exists(Path.Combine(Folder, "weights", "cospiral-2-4p.safetensors"));

    private Process Start()
    {
        var start = new ProcessStartInfo(Python)
        {
            WorkingDirectory = Folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var arg in new[] { "-B", "-u", "-X", "utf8", Script }) start.ArgumentList.Add(arg);
        foreach (string k in start.Environment.Keys.ToArray())
            if (k.Contains("API_KEY", StringComparison.OrdinalIgnoreCase) || k.StartsWith("PYTHON", StringComparison.OrdinalIgnoreCase))
                start.Environment.Remove(k);
        start.Environment["OMP_NUM_THREADS"] = start.Environment["MKL_NUM_THREADS"] = "2";
        var process = Process.Start(start) ?? throw new IOException("本地联机模型启动失败");
        process.BeginErrorReadLine();
        return process;
    }

    private Process EnsureStarted()
    {
        if (child is { HasExited: false }) return child;
        child?.Dispose();
        child = null;
        firstFrame = true;
        return child = Start();
    }

    internal void Preload()
    {
        if (!Installed) return;
        _ = Task.Run(() =>
        {
            try { lock (gate) if (!disposed) EnsureStarted(); }
            // Score reports any persistent startup failure through the usual fallback.
            catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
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
        Process p;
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
            await p.StandardInput.WriteLineAsync(request.AsMemory(),timeout.Token).ConfigureAwait(false);
            var line = await p.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false);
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
        if (child == null) return;
        try { if (!child.HasExited) child.Kill(); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        finally { child.Dispose(); child = null; }
    }

    public void Dispose()
    {
        lock (gate) { disposed = true; Stop(); }
    }
}
