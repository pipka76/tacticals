#!/usr/bin/env python3
"""Generates Assets/Sounds/rocket_launch.wav: the bang of a rocket leaving, then its motor rushing
away. Edit the numbers here and rerun."""
import math
import random
import struct
import wave
from pathlib import Path

RATE = 44100
LENGTH = 1.9

random.seed(7)
samples = []
bang = rush = deep = 0.0
for i in range(int(RATE * LENGTH)):
    t = i / RATE
    noise = random.uniform(-1, 1)
    # Low-passed noise: the bang dull, the rush getting duller as it flies off.
    bang += (noise - bang) * 0.12
    rush += (noise - rush) * (0.08 + 0.35 * math.exp(-t * 2.2))
    deep += (noise - deep) * 0.02
    value = 2.6 * bang * math.exp(-t * 16)
    value += 0.8 * math.sin(math.tau * 70 * t) * math.exp(-t * 18)
    value += (1.0 * rush + 1.4 * deep) * min(t / 0.05, 1.0) * math.exp(-t * 2.4)
    samples.append(value * min((LENGTH - t) / 0.2, 1.0))

peak = max(map(abs, samples))
out = Path(__file__).resolve().parent.parent / "Assets/Sounds/rocket_launch.wav"
with wave.open(str(out), "wb") as f:
    f.setnchannels(1)
    f.setsampwidth(2)
    f.setframerate(RATE)
    f.writeframes(b"".join(struct.pack("<h", int(s / peak * 29000)) for s in samples))
print(out)
