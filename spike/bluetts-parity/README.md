# BlueTTS V3 Parity Spike (`spike/bluetts-parity`)

Verifies our Stage 4 BlueTTS V3 stack against unmodified upstream `polyg2p`
(`cbb613499a`), `notmax123/RenikudPlus` (`679c56ca44`), and `notmax123/BlueV3-onnx`
(`e9fbcd90b0`) across **100 EN + 100 HE + 30 mixed HE/EN + 12 extra-language**
sentences, plus **5 deliberate sabotages** (`--negative-control`).

## Offline CI mode (zero ONNX weights required)

Verifies all 100 EN + 12 extra-language sentences through compiled `libpolyg2p.so`
(`Polyg2pLibrary`), all 100 HE + 30 mixed HE/EN sentences through `BlueTtsIpaText`
(`TagLatinRuns`, `NormalizeIpa`, `EncodeTagged`), and all 5 negative-control sabotages:

```bash
VST_POLYG2P_LIB=build/polyg2p-out/polyg2p/libpolyg2p.so \
  dotnet run --project spike/bluetts-parity -c Release -- --negative-control
```

## Full live ONNX mode

Also verifies:
- All 100 EN + 12 extra-language sentences with `polyg2p_data/` (`en.lex`, `en-large.g2p`, Russian lexicons)
- All 100 HE + 30 mixed HE/EN sentences through live `RenikudPlusPhonemizer` (`model_int8.onnx`)
- Live end-to-end 44.1 kHz synthesis on EN, HE, and inline HE+EN code-switching
- Live Stage 4B offline voice cloning (`BlueTtsVoiceCloner.CloneFromWav`) round-trip
- `RenikudPlus` idle unload & lazy reload

```bash
VST_POLYG2P_LIB=build/polyg2p-out/polyg2p/libpolyg2p.so \
  dotnet run --project spike/bluetts-parity -c Release -- \
    --models .work/stage4/models --negative-control
```

## What This Spike Caught: RenikudPlus INT8 Graph Fusion & ORT Version Drift

- Under `GraphOptimizationLevel.ORT_ENABLE_ALL`, ONNX Runtime's dynamic-INT8 fusion shifts `RenikudPlus` (`model_int8.onnx`) logits by up to ~2.35 even within a single ORT version (`ALL` vs `DISABLE`), causing Hebrew pronunciation flips (`ומבורך`, `הגייה`, `בבדיקת`).
- Switching `RenikudPlusPhonemizer` to default `GraphOptimizationLevel.ORT_ENABLE_BASIC` (matching `PhonikudPhonemizer` in Stage 1) cuts cold load+1st latency by ~210 ms (`369 ms` vs `582 ms`), restores normative Hebrew pronunciations, and reaches **99.95% character agreement** (3/5,989 edits, 97/100 exact sentences, 0 raw Hebrew leaks) between C# `Microsoft.ML.OnnxRuntime 1.22.1` and Python `onnxruntime 1.29.0`, with **100/100 bit-exact parity** on `ExactMap` + `ParseNiqqud` + IPA rendering given identical logits.
- Stage 4B `BlueTtsVoiceCloner` matches Python `blue_onnx.style._release_style_from_wav` with cosine similarity `1.0000000` (44.1 kHz) and `0.99976` (24 kHz Kaiser sinc resampled).

## Exit codes

- `0`: Parity pass (and all 5 sabotages caught when `--negative-control` is passed)
- `1`: One or more parity or live synthesis/cloning checks failed
- `2`: Required `corpus.json`, `libpolyg2p.so`, or `--models` directory missing
- `3`: A deliberate negative-control sabotage escaped detection
