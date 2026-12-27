"""Exercise a packaged SpireAdvisor worker over its real loopback protocol.

The synthetic frames in frames.json use the v1.9.0 upstream OBS test builder.
Every character gets a combat choice and a card reward in both game modes.
"""
import base64
import json
import math
import os
from pathlib import Path
import platform
import socket
import subprocess
import sys
import tempfile
import time
import zlib

HERE = Path(__file__).resolve().parent
ADVISOR = Path(sys.argv[1]).resolve()
sys.path.insert(0, str(ADVISOR / "server"))
from protocol import AdvisorClient


def probe(client):
    hello = client.hello()
    assert hello["ok"], hello
    models = json.loads((HERE.parent / "AdvisorWeights.json").read_bytes())["models"]
    expected = {m["file"].split("-")[0]: m["file"] for m in models}
    frames = json.loads((HERE / "frames.json").read_bytes())
    seen = set()
    for index, (role, mode, scene, encoded) in enumerate(frames, 1):
        data = zlib.decompress(base64.b64decode(encoded))
        answer = client.infer(index, f"mac-{index}", data)
        assert answer["ok"] and not answer["auto_switch_error"], answer
        assert answer["model_file"] == expected[role] and answer["model_character"] == role, answer
        assert not answer["character_mismatch"] and answer["frame_is_dread"] == (mode == "Dread"), answer
        assert 0 <= answer["pwin"] <= 1 and answer["n_actions"] == 2, answer
        choices = answer["actions"]
        assert math.isclose(sum(row["prob"] for row in choices), 1, abs_tol=1e-4), answer
        assert choices[0]["row"] in (0, 1) and not choices[0]["banned"], answer
        seen.add((role, mode, scene))
        print(role, mode, scene, "choice", choices[0]["row"], flush=True)
    assert len(seen) == 24 and len(expected) == 6


def test(logdir):
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    runtime = ADVISOR / ("runtime-" + platform.machine()) / "bin/python3.11"
    server = ADVISOR / "server"
    if sys.platform == "darwin":
        assert os.access(runtime, os.X_OK), runtime
        subprocess.run([runtime, "-E", "-s", "-B", "-c",
                        "import platform,torch,numpy; print(platform.machine(),torch.__version__,numpy.__version__); "
                        "assert platform.machine() == " + repr(platform.machine())], check=True)
        command = ["/bin/sh", server / "start_server.sh", "--bind", "127.0.0.1"]
    else:
        command = [sys.executable, "-B", "-u", server / "advisor_server.py", "--host", "127.0.0.1"]
    command.extend(["--port", str(port), "--models-dir", ADVISOR / "models",
                    "--vocab-dir", ADVISOR / "vocab", "--device", "cpu",
                    "--parent-pid", str(os.getpid()), "--log", logdir / "worker.log"])
    with subprocess.Popen(command, cwd=server) as worker:
        try:
            deadline = time.monotonic() + 180
            while worker.poll() is None and time.monotonic() < deadline:
                try:
                    client = AdvisorClient(port=port, timeout=60).connect()
                except ConnectionRefusedError:
                    time.sleep(0.2)
                    continue
                try:
                    probe(client)
                    return
                finally:
                    client.close()
            raise RuntimeError(f"Worker startup failed, return code {worker.poll()}")
        finally:
            if worker.poll() is None:
                worker.terminate()
                try:
                    worker.wait(10)
                except subprocess.TimeoutExpired:
                    worker.kill()


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="advisor test ") as tmp:
        test(Path(tmp))
