"""Persistent local CPU policy. One JSON request and response per line."""
import base64
import json
import os
from pathlib import Path
import sys
import time

ROOT = Path(__file__).resolve().parent
sys.dont_write_bytecode = True
sys.path[:0] = [str(ROOT / 'src'), str(ROOT)]
THREADS = 2 if (os.cpu_count() or 1) >= 4 else 1
for key in ('OMP_NUM_THREADS', 'MKL_NUM_THREADS', 'OPENBLAS_NUM_THREADS'):
    os.environ[key] = str(THREADS)
os.environ['RL_V2_ROLE'] = 'plain'
os.environ['KMP_BLOCKTIME'] = '0'


def load_policy():
    import torch
    from spiral_policy import Policy
    torch.set_num_threads(THREADS)
    torch.set_num_interop_threads(1)
    return Policy(ROOT / 'weights/cospiral-2-4p.safetensors', ROOT / 'configs/catalog.cfg',
                  Path(sys.executable).parent.parent / 'vocab/fair-localization-eng.json',
                  config=ROOT / 'weights/cospiral-2-4p.cfg', vocab=ROOT / 'configs/vocab.cfg')


class Session:
    def __init__(self, policy):
        self.policy = policy
        self.clear()

    def clear(self):
        self.game = None
        self.identity = None
        self.pending = None
        self.last = None
        self.result = None

    def commit_room(self, req, seat):
        """A recommendation is speculative until the host confirms its actual row."""
        from spire.schema import ActionCol
        pending, self.pending = self.pending, None
        if pending is None:
            return
        req_id, frame, guard = pending
        row = req.get('commitRow')
        if (type(req.get('commitId')) is int and req_id == req['commitId'] and req_id >= 0
                and type(row) is int and 0 <= row < frame.n_actions
                and frame.actions[row, ActionCol.SEAT] == seat
                and row not in guard.active_bans and self.result['scores'][row] > -1e9):
            guard.record(frame, row)
            self.game.guard = guard
            self.last = None

    def room_decision(self, req, frame, seat):
        from spire.cycle import state_key
        from spire.schema import G
        if type(req['id']) is not int or not 0 <= seat < frame.gvals[G.N_SEATS]:
            raise ValueError('invalid room request id or seat')
        self.commit_room(req, seat)
        sample = self.policy.tok.encode_batch([frame]).samples()[0]
        guard = self.game.guard.fork()
        guard.observe(frame, sample)
        # Host step numbers change even on repeated polls of an untouched screen.
        # Reuse the scores only, keeping the newest snapshot for the next receipt.
        key = ('room', guard.room, state_key(sample), sample.history.tobytes(), guard.active_bans)
        if key != self.last:
            scores, _ = self.policy.scores(sample, {})
            self.result = self.checked_result(frame, scores, guard)
            self.last = key
        self.pending = (req['id'], frame, guard)
        return self.result

    @staticmethod
    def checked_result(frame, raw, guard):
        import numpy as np
        if raw.shape != (frame.n_actions,):
            raise ValueError('invalid policy score count')
        scores = raw.copy()
        scores[list(guard.active_bans)] = -1e9
        scores[~np.isfinite(scores)] = -1e9
        row = int(scores.argmax())
        if scores[row] <= -1e9:
            raise ValueError('no valid policy score')
        return dict(row=row, scores=scores.tolist())

    def decide(self, req):
        import torch
        from spire.proto import parse_frame
        team = base64.b64decode(req['team'], validate=True)
        seats = {int(k): base64.b64decode(v, validate=True) for k, v in req.get('seats', {}).items()}
        frame = parse_frame(team)
        if not frame.n_actions or frame.is_terminal or frame.is_error:
            raise ValueError('expected a decision frame with actions')
        seat = int(req['seat'])
        identity = (frame.episode_id, seat)
        if req.get('reset') or self.game is None or identity != self.identity:
            self.clear()
            self.game = self.policy.new_game()
            self.identity = identity
        with torch.inference_mode():
            if req.get('room') is True:
                return self.room_decision(req, frame, seat)
            self.pending = None
            key = ('combat', team, seats, seat)
            if key == self.last:
                return self.result
            self.game.act(team, seats)
        self.result = self.checked_result(frame, self.game.scores, self.game.guard)
        self.last = key
        return self.result


def serve(session, output):
    for line in sys.stdin.buffer:
        req_id = None
        started = time.perf_counter()
        try:
            req = json.loads(line)
            req_id = req['id']
            data = session.decide(req)
            reply = dict(id=req_id, **data, ms=round((time.perf_counter() - started) * 1000, 2))
        except Exception as exc:
            session.clear()
            reply = dict(id=req_id, error=f'{type(exc).__name__}: {str(exc)[:240]}')
        print(json.dumps(reply, separators=(',', ':'), allow_nan=False), file=output, flush=True)


if __name__ == '__main__':
    output, sys.stdout = sys.stdout, sys.stderr
    session = Session(load_policy())
    print('CoSpiral CPU policy ready', session.policy.tables, file=sys.stderr, flush=True)
    serve(session, output)
