# SPDX-License-Identifier: GPL-3.0-or-later
"""Adapter for a user's local vsvfx plugin. No NVIDIA binary is distributed."""
import os
import sys
import vapoursynth as vs

root = os.environ["AURORA_VFG"]
stat = os.environ["AURORA_STATS"]
rate = int(user_data)
if rate not in (2, 4):
    raise ValueError("Unsupported frame multiplier")
core = vs.core
core.max_cache_size = 256
core.std.LoadPlugin(os.path.join(root, "vsvfx.dll"))
video = core.vsvfx.Interpolate(video_in, multi=rate, fps=container_fps,
    worker=os.path.join(root, "vfg-worker.exe"), vfx_dir=os.path.join(root, "libs"))
# Upstream 1.0 copies the previous frame on worker fallback. It exposes no
# generation flag. Count changed intermediate frames separately from SDK flags.
compare = os.environ.get("AURORA_VFG_COUNTER") == "luma"
if compare:
    reference = core.std.Interleave([video_in] * rate, modify_duration=False)
    video = core.std.PlaneStats(video, reference, plane=0)
generated = observed = 0
reported_error = False

def observe(n, f):
    global generated, observed, reported_error
    if n % rate:
        observed += 1
        generated += int(f.props["PlaneStatsDiff"] > 0 if compare else f.props["VFGGenerated"] != 0)
        if observed % 8 == 1:
            # Telemetry failure must not abort the VapourSynth frame callback.
            try:
                temp = stat + ".next"
                with open(temp, "w", encoding="ascii") as stream:
                    stream.write("%d %d" % (generated, observed))
                os.replace(temp, stat)
                reported_error = False
            except OSError as exc:
                if not reported_error:
                    print("VFG counters unavailable:", exc, file=sys.stderr)
                    reported_error = True
    return f

core.std.ModifyFrame(video, clips=video, selector=observe).set_output()
