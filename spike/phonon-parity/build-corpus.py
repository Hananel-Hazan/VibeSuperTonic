#!/usr/bin/env python3
"""Generate spike/phonon-parity/corpus.json from upstream Python Phonon ONNX.

    /home/hananel/miniconda3/envs/stam-research/bin/python3 \
      spike/phonon-parity/build-corpus.py \
        --model-dir .work/stage3-phonon/hf \
        --tokenizer .work/stage3-phonon/meta/tokenizer.json \
        -o spike/phonon-parity/corpus.json

Generates:
  1. 50 diverse English text normalization + Unigram token-ID reference cases
     verified directly against HuggingFace `tokenizers` (`tokenizer.json`).
  2. Deterministic (`temperature=0`, `eos_threshold=4.0`) upstream Python ONNX
     reference waveforms (zlib-compressed base64 PCM16 at 24 kHz) for BOTH
     `model_int8.onnx` and `model.onnx` (FP32) + `mimi_decoder.onnx`, plus an
     explicit `max_frames=16` cap reference case (`eos_threshold=999.0`).
"""
import argparse
import base64
import json
import math
import os
import sys
import zlib
import numpy as np
import onnxruntime as ort
from tokenizers import Tokenizer


TOKENIZER_CASES = [
    ("basic", "Hello world"),
    ("basic", "hello world."),
    ("basic", "Good morning!"),
    ("basic", "How are you doing today?"),
    ("basic", "The quick brown fox jumps over the lazy dog."),
    ("basic", "Streaming audio synthesis starts in twenty-five milliseconds."),
    ("basic", "One, two, three, four, five."),
    ("basic", "Testing one two three."),
    ("basic", "Please check the settings menu before starting."),
    ("basic", "Offline neural text to speech runs on a laptop."),
    ("quotes", "It\u2019s a \u201ctest\u201d of smart quotes."),
    ("quotes", "\u00abBonjour\u00bb, she said \u2018quietly\u2019."),
    ("quotes", "Hello!\""),
    ("quotes", "Wait, really?'"),
    ("quotes", "Don\u2019t stop; keep going!"),
    ("dashes", "well\u2010known self\u2011contained"),
    ("dashes", "First part \u2014 second part \u2013 third part."),
    ("dashes", "Wait\u2026 are you sure?"),
    ("punct", "Note: check (a); then (b)."),
    ("punct", "Time is 10:30 now."),
    ("punct", "Leading : colon and trailing : colon"),
    ("punct", "Cleanup before period ! . and comma ; , here."),
    ("punct", "Trailing dollar $. and digit dollar 5$."),
    ("whitespace", "   Multiple    spaces\tand\nnewlines   "),
    ("whitespace", "\t  leading and trailing whitespace  \r\n"),
    ("symbols", "Bullets \u2022 item one \u2022 item two \u2192 done"),
    ("symbols", "Hello \U0001f600 world \U0001f680 launch!"),
    ("symbols", "Brackets [one] {two} *star* end"),
    ("accents", "na\u00efve caf\u00e9 r\u00e9sum\u00e9"),
    ("accents", "\u0100\u0101 \u0112\u0113 \u012a\u012b \u014c\u014d \u016a\u016b"),
    ("accents", "Cr\u00e8me br\u00fbl\u00e9e and \u0160koda in \u0141\u00f3d\u017a"),
    ("accents", "\u00e9cole starts early"),
    ("accents", "\u00fcber cool"),
    ("subscripts", "H\u2082O and CO\u2082 with x\u2080 + x\u2081"),
    ("subscripts", "a\u2090 e\u2091 o\u2092 x\u2093 h\u2095 k\u2096 l\u2097 m\u2098 n\u2099 p\u209a s\u209b t\u209c"),
    ("numbers", "Price is 42.50 dollars"),
    ("numbers", "Version 1.22.1 released in 2026"),
    ("numbers", "Score is 99% today"),
    ("numbers", "Call 555-0199 at 3:45 pm"),
    ("numbers", "Zero 0 and 1000000"),
    ("short", "Hi"),
    ("short", "OK"),
    ("short", "A"),
    ("short", "7"),
    ("short", "Yes!"),
    ("byte_fallback", "Japanese \u65e5\u672c\u8a9e and Hebrew \u05e9\u05dc\u05d5\u05dd inside English."),
    ("byte_fallback", "Greek \u03b1\u03b2\u03b3 and Cyrillic \u043f\u0440\u0438\u0432\u0435\u0442."),
    ("long", "In modern accessibility tools, responsive speech synthesis lets readers navigate documents, headings, and lists smoothly without waiting for an entire paragraph to finish rendering."),
    ("long", "When the user presses pause or adjusts the reading speed mid-sentence, the playback session resumes cleanly at the active word with zero audio clicks or glitches."),
    ("case", "already Capitalized sentence?"),
]

WAVEFORM_CASES = [
    ("short_greeting", "Hello world.", 4.0, 200),
    ("pangram", "The quick brown fox jumps over the lazy dog.", 4.0, 200),
    ("streaming_sentence", "Streaming audio synthesis runs smoothly offline.", 4.0, 200),
    ("max_frames_cap", "The quick brown fox jumps over the lazy dog.", 999.0, 16),
]


def float_to_pcm16(audio: np.ndarray) -> np.ndarray:
    a = np.where(np.isfinite(audio), audio, 0.0)
    a = np.clip(a, -1.0, 1.0)
    return (a * 32767.0).astype(np.int16)


def run_reference(lm, mimi, text_ids, voice, eos_threshold: float, max_frames: int, frames_after_eos: int):
    block_size, num_layers, num_heads, head_dim = 8, 6, 8, 64
    past_latents = np.zeros((1, 0, 32), dtype=np.float32)
    kv = {
        f"past_key_values.{l}.{k}": np.zeros((1, num_heads, 0, head_dim), dtype=np.float32)
        for l in range(num_layers)
        for k in ("key", "value")
    }
    past_len = 0
    num_frames = 0
    stop_frame = None
    first_eos = None
    audio_latents = None
    out_names = [o.name for o in lm.get_outputs()]

    budget = min(max_frames, math.ceil((max(1, len(text_ids)) / 3.0 + 2.0) * 12.5))

    while num_frames < min(stop_frame if stop_frame is not None else budget, budget):
        prefill = num_frames == 0
        ids_in = np.array([text_ids], dtype=np.int64) if prefill else np.zeros((1, 0), dtype=np.int64)
        v_in = voice if prefill else np.zeros((1, 0, 512), dtype=np.float32)
        step_len = block_size + v_in.shape[1] + ids_in.shape[1]
        outs = lm.run(None, {
            "input_ids": ids_in,
            "audio_prompt_latents": v_in,
            "attention_mask": np.ones((1, past_len + step_len), dtype=np.int64),
            "position_ids": np.arange(past_len, past_len + step_len, dtype=np.int64)[None, :],
            "past_key_values.audio_latents": past_latents,
            "noise": np.zeros((1, block_size, 32), dtype=np.float32),
            **kv,
        })
        om = dict(zip(out_names, outs))
        audio_latents = om["audio_latents"]
        past_latents = om["present.audio_latents"]
        eos_logits = om["eos_logits"][0]
        for l in range(num_layers):
            kv[f"past_key_values.{l}.key"] = om[f"present.{l}.key"]
            kv[f"past_key_values.{l}.value"] = om[f"present.{l}.value"]
        past_len += step_len
        if stop_frame is None:
            for i, val in enumerate(eos_logits):
                if float(val) > eos_threshold:
                    first_eos = num_frames + i
                    stop_frame = first_eos + frames_after_eos + 1
                    break
        num_frames += block_size

    final_frames = min(num_frames, stop_frame if stop_frame is not None else budget, budget)
    aud_out, aud_len = mimi.run(None, {
        "audio_latents": audio_latents,
        "num_frames": np.array([final_frames], dtype=np.int64),
    })
    audio_f32 = aud_out[0, 0, : int(aud_len[0])]
    pcm = float_to_pcm16(audio_f32)
    rms = float(np.sqrt(np.mean(pcm.astype(np.float64) ** 2))) if len(pcm) > 0 else 0.0
    blob = base64.b64encode(zlib.compress(pcm.tobytes(), level=9)).decode("ascii")
    return {
        "first_eos_frame": first_eos,
        "final_frames": int(final_frames),
        "samples": int(len(pcm)),
        "rms": round(rms, 3),
        "pcm16_zlib_b64": blob,
    }


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--model-dir", required=True, help="Directory with onnx/ and voices/")
    ap.add_argument("--tokenizer", required=True, help="Path to tokenizer.json")
    ap.add_argument("-o", "--output", default="spike/phonon-parity/corpus.json")
    args = ap.parse_args()

    tok = Tokenizer.from_file(args.tokenizer)

    tok_entries = []
    for idx, (cat, text) in enumerate(TOKENIZER_CASES):
        norm = tok.normalizer.normalize_str(text)
        # Strip the trailing Prepend('▁') so it compares directly with PhononTextPreprocessor.ApplyTokenizerNormalizer
        norm_no_ms = norm[1:] if norm.startswith("\u2581") else norm
        ids = tok.encode(text, add_special_tokens=False).ids
        tok_entries.append({
            "index": idx,
            "category": cat,
            "text": text,
            "normalized": norm_no_ms,
            "ids": ids,
        })

    opts = ort.SessionOptions()
    opts.intra_op_num_threads = 4
    opts.inter_op_num_threads = 1

    mimi = ort.InferenceSession(os.path.join(args.model_dir, "onnx", "mimi_decoder.onnx"), opts, providers=["CPUExecutionProvider"])
    lm_int8 = ort.InferenceSession(os.path.join(args.model_dir, "onnx", "model_int8.onnx"), opts, providers=["CPUExecutionProvider"])
    fp32_path = os.path.join(args.model_dir, "onnx", "model.onnx")
    lm_fp32 = ort.InferenceSession(fp32_path, opts, providers=["CPUExecutionProvider"]) if os.path.exists(fp32_path) else None

    vraw = np.fromfile(os.path.join(args.model_dir, "voices", "default.bin"), dtype=np.float32)
    voice = vraw.reshape(512, -1).T[None, :, :].copy()

    wf_entries = []
    for idx, (name, text, eos_thresh, max_frames) in enumerate(WAVEFORM_CASES):
        norm = tok.normalizer.normalize_str(text)
        norm_no_ms = norm[1:] if norm.startswith("\u2581") else norm
        ids = tok.encode(text, add_special_tokens=False).ids
        words = len(norm_no_ms.split())
        tail = 3 if words <= 4 else 1

        entry = {
            "index": idx,
            "name": name,
            "text": text,
            "normalized": norm_no_ms,
            "ids": ids,
            "voice": "default",
            "temperature": 0.0,
            "eos_threshold": eos_thresh,
            "max_frames": max_frames,
            "frames_after_eos": tail,
            "int8": run_reference(lm_int8, mimi, ids, voice, eos_thresh, max_frames, tail),
        }
        if lm_fp32 is not None:
            entry["fp32"] = run_reference(lm_fp32, mimi, ids, voice, eos_thresh, max_frames, tail)
        wf_entries.append(entry)
        print(
            f"  [{name:18s}] ids={len(ids):2d} int8={entry['int8']['final_frames']}f (rms={entry['int8']['rms']:.0f})"
            + (f" fp32={entry['fp32']['final_frames']}f (rms={entry['fp32']['rms']:.0f})" if "fp32" in entry else "")
        )

    corpus = {
        "version": "1",
        "source": {
            "repo": "onnx-community/phonon-31m-en-ONNX",
            "revision": "56191e76bdb2564dc2e3eef862504172abf748a4",
            "onnxruntime": ort.__version__,
        },
        "tokenizer_entries": tok_entries,
        "waveform_entries": wf_entries,
    }

    os.makedirs(os.path.dirname(os.path.abspath(args.output)), exist_ok=True)
    with open(args.output, "w", encoding="utf-8") as f:
        json.dump(corpus, f, indent=2, ensure_ascii=False)
        f.write("\n")

    size_kb = os.path.getsize(args.output) / 1024.0
    print(f"Wrote {args.output} ({size_kb:.1f} KB): {len(tok_entries)} tokenizer + {len(wf_entries)} waveform cases")
    return 0


if __name__ == "__main__":
    sys.exit(main())
