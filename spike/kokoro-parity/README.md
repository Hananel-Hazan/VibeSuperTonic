# Stage 2 — Kokoro 82M Timestamped Parity Spike

Verifies our C# Kokoro frontend (`KokoroVocab`, `KokoroTextNormalizer`, `KokoroEspeakPhonemizer`, `KokoroCjkDictPhonemizer`, `KokoroDictPhonemizer`, `KokoroChunker`, `KokoroTimingMapper`) and ONNX backend (`KokoroSynthesizer`) against upstream Python `misaki` + `onnx-community/Kokoro-82M-v1.0-ONNX-timestamped` across **150 sentences** covering all 9 Kokoro language variants (`en-us`, `en-gb`, `es`, `fr-fr`, `hi`, `it`, `pt-br`, `zh`, `ja`).

## Running

Espeak parity + 5 deliberate sabotages (no ONNX weights required; uses shipped `build/espeak-out/espeak/`):

```bash
VST_ESPEAK_LIB=build/espeak-out/espeak/libespeak-ng.so.1 \
VST_ESPEAK_DATA=build/espeak-out/espeak/espeak-ng-data \
  dotnet run --project spike/kokoro-parity -- --negative-control
```

Full 150/150 parity including downloaded ZH/JA/EN lexicons + live ONNX synthesis + dynamic `durations` & post-DSP `WordTiming` drift verification:

```bash
VST_ESPEAK_LIB=build/espeak-out/espeak/libespeak-ng.so.1 \
VST_ESPEAK_DATA=build/espeak-out/espeak/espeak-ng-data \
  dotnet run --project spike/kokoro-parity -- \
    --negative-control \
    --lexicons <path/to/kokoro/lexicons> \
    --verify-synth <path/to/model.onnx> \
    --voices <path/to/kokoro/voices>
```

## Exit codes

- `0` — 100% phoneme-ID parity (and all 5 sabotages caught under `--negative-control`, plus live ONNX checks if requested)
- `1` — one or more sentences diverged or live synthesis/timing verification failed
- `2` — required corpus or espeak payload missing
- `3` — a deliberate sabotage escaped detection
