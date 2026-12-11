# ORCH: lane
"""Frame rate of the next PIE in this editor, written to ARGS['out'] when that PIE ends, with frames per wall-clock second so a run inside a longer PIE
can be cut out of it. Removes itself. Started by hl.py just before a harness."""
import builtins
import json
import time

import unreal as u

ARGS = globals().get('ARGS', {})
OUT = ARGS.get('out')
GIVE_UP_SECONDS = 900.0
AFTER_PIE_SECONDS = 0.5
SKIP_START_SECONDS = 3.0

previous = getattr(builtins, 'hl_fps_tick', None)
if previous is not None:
    u.unregister_slate_post_tick_callback(previous)
    builtins.hl_fps_tick = None

S = {'dts': [], 'seen': False, 'gone': 0.0, 'wall': 0.0, 'pie_wall': 0.0, 'buckets': {}}


def dump():
    u.unregister_slate_post_tick_callback(builtins.hl_fps_tick)
    builtins.hl_fps_tick = None
    dts = sorted(S['dts'])
    total = sum(dts)
    frames = len(dts)
    result = {'frames': frames, 'seconds': round(total, 2), 'fps': round(frames / total, 1) if total else None,
              'p50_fps': round(1.0 / dts[frames // 2], 1) if frames else None, 'p99_ms': round(dts[int(frames * 0.99)] * 1000.0, 1) if frames else None,
              'max_ms': round(dts[-1] * 1000.0, 1) if frames else None, 'buckets': S['buckets']}
    with open(OUT, 'w') as handle:
        json.dump(result, handle)


def tick(delta):
    S['wall'] += delta
    if u.EditorLevelLibrary.get_pie_worlds(True):
        S['seen'] = True
        S['gone'] = 0.0
        S['pie_wall'] += delta
        second = str(int(time.time()))
        S['buckets'][second] = S['buckets'].get(second, 0) + 1
        if S['pie_wall'] > SKIP_START_SECONDS:
            S['dts'].append(delta)
        return
    if S['seen']:
        S['gone'] += delta
    if (S['seen'] and S['gone'] > AFTER_PIE_SECONDS) or S['wall'] > GIVE_UP_SECONDS:
        dump()


builtins.hl_fps_tick = u.register_slate_post_tick_callback(tick)
