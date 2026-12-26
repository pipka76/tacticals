#!/usr/bin/env python3
"""Generates Assets/Sounds/notification.wav: the two short rising tones of the battle HUD's
notification feed. Edit the notes here and rerun."""
import math
import struct
import wave
from pathlib import Path

RATE = 44100
LENGTH = 0.42
# start (s), frequency (Hz), loudness
NOTES = [(0.0, 740.0, 0.42), (0.09, 1108.7, 0.5)]


def sample(t):
    value = 0.0
    for start, freq, loudness in NOTES:
        u = t - start
        if u < 0:
            continue
        envelope = min(u / 0.004, 1.0) * math.exp(-u * 13)
        tone = math.sin(math.tau * freq * u) + 0.25 * math.sin(math.tau * freq * 2 * u)
        value += loudness * envelope * tone
    return value * min((LENGTH - t) / 0.03, 1.0)


out = Path(__file__).resolve().parent.parent / "Assets/Sounds/notification.wav"
samples = [max(-1.0, min(1.0, sample(i / RATE))) for i in range(int(RATE * LENGTH))]
with wave.open(str(out), "wb") as f:
    f.setnchannels(1)
    f.setsampwidth(2)
    f.setframerate(RATE)
    f.writeframes(b"".join(struct.pack("<h", int(s * 32000)) for s in samples))
print(out, "peak", round(max(map(abs, samples)), 2))
