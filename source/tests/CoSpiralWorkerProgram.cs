#!/usr/bin/env dotnet
#:property PublishAot=false
#:property NuGetAudit=false
#:include ../CoSpiralWorker.cs
using System.Text.Json;
using SpireAutopilot;

// dotnet run --file source/tests/CoSpiralWorkerProgram.cs -- <Windows-Full/SpireAutopilot>
if (!OperatingSystem.IsWindows()) return;
string root = Path.GetFullPath(args.Single());
string python = Path.Combine(root, "advisor", "runtime", "python.exe");
string worker = Path.Combine(root, "coop", "worker.py");
var temp = Directory.CreateTempSubdirectory("CoSpiral 联机 ");
string pending = Path.Combine(temp.FullName, "dummy.tmp");
string final = Path.Combine(temp.FullName, "dummy.save");
string script = Path.Combine(temp.FullName, "管道 test.py");

CoSpiralProcess Start(string path)
{
    using var save = new FileStream(pending, FileMode.CreateNew, FileAccess.Write,
        FileShare.Read | FileShare.Inheritable);
    save.WriteByte(42);
    var child = CoSpiralProcess.Start(python, path);
    try
    {
        save.Close();
        File.Move(pending, final, true);
        if (child.HasExited || File.ReadAllBytes(final).Single() != 42)
            throw new Exception("Expected an intact save while worker is alive");
        return child;
    }
    catch { child.Dispose(); throw; }
}

try
{
    File.WriteAllText(script, """
        import os,sys,time
        from pathlib import Path
        assert Path.cwd() == Path(__file__).parent
        assert os.environ['WORKER_TEST_中文'] == '中文'
        assert os.environ['OMP_NUM_THREADS'] == os.environ['MKL_NUM_THREADS'] == '2'
        assert 'TEST_API_KEY' not in os.environ and 'PYTHONTEST' not in os.environ
        sys.stderr.write('e'*100000)
        for s in sys.stdin:
            if s.strip() == 'wait': time.sleep(20)
            print(s.strip(), flush=True)
        """);
    Environment.SetEnvironmentVariable("WORKER_TEST_中文", "中文");
    Environment.SetEnvironmentVariable("TEST_API_KEY", "dummy");
    Environment.SetEnvironmentVariable("PYTHONTEST", "dummy");
    using (var child = Start(script))
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string request = new string('牌', 50000);
        if (await child.Exchange(request, timeout.Token) != request)
            throw new Exception("Pipe round-trip mismatch");
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        try { await child.Exchange("wait", cancel.Token).WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (Exception e) when (e is OperationCanceledException or IOException) { }
        if (!SpinWait.SpinUntil(() => child.HasExited, 2000))
            throw new Exception("Timed-out child is still running");
        Console.WriteLine("PASS cwd, Unicode, environment, stderr drain, large stdin/stdout, timeout");
    }

    string generator = """
        import sys
        from pathlib import Path
        coop = Path(sys.executable).parents[2] / "coop"
        sys.path.insert(0,str(coop / "src"))
        from spire.vocab import Vocab
        from spire.synth import FrameGen
        from spire.schema import Kind, ViewMode, ResetFlag
        import numpy as np
        import base64
        gen = FrameGen(Vocab.load(coop / "configs/vocab.cfg"))
        rng = np.random.default_rng(5960)
        for kind in (Kind.MAP,Kind.COMBAT):
            input()
            ctx = gen.random_ctx(rng, n_seats=2, view=ViewMode.TEAM)
            ctx.reset_flags |= int(ResetFlag.MAP_IN_COMBAT | ResetFlag.DECK_IN_COMBAT | ResetFlag.FORECAST |
                                   ResetFlag.CALC | ResetFlag.STRUCTURED_REFS | ResetFlag.PUBLIC_INPUTS_V2)
            data = gen.frame(rng, kind, ctx)
            print(base64.b64encode(data).decode(), flush=True)
        """;
    File.WriteAllText(script, generator);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    using var frames = Start(script);
    using var actual = Start(worker);
    for (int id = 1; id <= 2; id++)
    {
        string? team = await frames.Exchange("next", deadline.Token);
        var json = JsonSerializer.Serialize(new { id, team, seat = 0, reset = true, room = id == 1 });
        string? data = await actual.Exchange(json, deadline.Token);
        var reply = JsonSerializer.Deserialize<CoSpiralWorker.Result>(data ?? throw new IOException("EOF"))!;
        if (reply.id != id || reply.scores == null || (uint)reply.row >= reply.scores.Length)
            throw new Exception(data);
        Console.WriteLine($"PASS worker room={id==1}, row={reply.row}, scores={reply.scores.Length}, ms={reply.ms}");
    }
    Console.WriteLine($"PASS .NET {Environment.Version}, save renamed with running worker");
}
finally
{
    File.Delete(pending);
    File.Delete(final);
    File.Delete(script);
    if (!SpinWait.SpinUntil(() =>
    {
        try { temp.Delete(); return true; }
        catch (IOException) { return false; }
    }, 3000)) throw new Exception("Worker did not release the test directory");
}
