"""Optional offline PCM recognizer. No downloads, network, terminal UI or recordings."""
import base64
import json
import os
import sys

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["HF_HUB_DISABLE_TELEMETRY"] = "1"


def send(**data):
    print(json.dumps(data, ensure_ascii=True), flush=True)


def main():
    import numpy as np
    from faster_whisper import WhisperModel

    model = WhisperModel("small", device="cpu", compute_type="int8", cpu_threads=4,
                         local_files_only=True)
    send(ready=True)
    for line in sys.stdin.buffer:
        raw = base64.b64decode(line.strip(), validate=True)
        if not 0 < len(raw) <= 16000 * 2 * 30:
            send(text="")
            continue
        audio = np.frombuffer(raw, dtype="<i2").astype(np.float32) / 32768.0
        if np.max(np.abs(audio)) < 0.009:
            send(text="")
            continue
        segments, info = model.transcribe(audio, beam_size=1, temperature=0, vad_filter=True,
                                          condition_on_previous_text=False, word_timestamps=True,
                                          vad_parameters={"min_silence_duration_ms": 400})
        segments = [s for s in segments if s.no_speech_prob < 0.65 and s.avg_logprob > -1.0]
        text = "".join(s.text for s in segments).strip() if info.language in ("en", "es") else ""
        words = [w for s in segments for w in (s.words or [])]
        send(text=text, end_ms=round(words[-1].end * 1000) if words else None)


if __name__ == "__main__":
    try:
        main()
    except Exception:
        send(error="Local speech is unavailable.")
        sys.exit(1)
