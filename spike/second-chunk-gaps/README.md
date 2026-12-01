# Second-chunk gaps (item 84), 2026-11-30

Item 84 of [CODE-REVIEW-2026-11-09](../../docs/CODE-REVIEW-2026-11-09.md): the
reading session renders one chunk while the previous one plays (queue of one,
`SpeechSession.cs`). Where a chunk takes longer to render than its predecessor
takes to play, the listener hears a silence. Batch 4D measured 3 such gaps in
95 transitions and suspected the second chunk. This spike measured it and chose
the fix that shipped in 0.3.0.

## Method

- `corpus.txt`: 40 prose paragraphs (350 to 1,400 characters) taken from the
  repository's own Markdown, code and tables removed, shuffled with seed 84.
- `Program.cs` chunks each paragraph as the session does (200/100, lead 64),
  renders the chunks in order with Supertonic on the CPU (`OrtSynthesizer`,
  4 intra-op threads, voice F2, 8 steps, model speed 1.05, no stretch) and writes
  each chunk's render time, audio length and edge silences to a CSV.
- `gaps.py` and `gaps2.py` replay those timings through the session's queue of
  one. A gap is audio arriving after the previous chunk finished playing.
  `gaps2.py` also models what each silence policy plays: today's (200 ms added
  after each chunk) and the trimmed one (edges cut to 250 ms a side at a
  sentence end, 150 ms at a cut, nothing added).

The harness was edited between runs as variants were dropped; the code here
produces `today` and `punct3`. Its `punct3` re-chunks everything after the cut,
where the product merges the remainder into the next chunk; the cut itself is
the same rule.

## Variants

| Name | Second chunk |
| --- | --- |
| today | as chunked |
| sent2 | capped at 2x the lead, cut at a sentence boundary (the fix the plan proposed) |
| clause2, clause3 | capped at 2x or 3x the lead, cut at punctuation or else at a space |
| punct3 | capped at 3x the lead, cut only after `, ; : —`; left whole if there is none |

## Results

Gaps per run (transitions in brackets). Load is the 1-minute average at the
start and end of each run; the harness itself uses about 4.4 cores.

| Run (file) | Load | today | sent2 | clause2 | clause3 | punct3 |
| --- | --- | --- | --- | --- | --- | --- |
| Zoom active (`loaded`) | 2.1 to 5.2 | 5 (79), max 2.9 s | 4 (83) | 0 (87) | 0 (85) | |
| other apps (`quiet`) | 3.9 to 5.0 | 5 (79), max 2.1 s | 5 (83) | 1 (87) | 0 (85) | |
| idle apart from the harness (`punct`) | 4.6 to 5.0 | 2 (79), max 0.8 s | | | 0 (85) | 1 (85), 0.3 s |
| Rust build (`tight`), today's silences | 7.7 to 4.7 | 2 (79), max 0.6 s | | | | 1 (85), 0.1 s |
| same run, trimmed silences | | **6 (79), max 1.0 s** | | | | **1 (85), 0.7 s** |

Every gap was between the lead and the second chunk: a short opening sentence
(22 to 35 characters, about 2 s of audio) followed by a single sentence of about
180 characters. Median real-time factor 0.18 in every run; the gaps move
between paragraphs from run to run, so single counts are noisy.

- **A sentence-boundary cap does not help**: those second chunks are one
  sentence.
- **A clause cut removes the gaps**, but cut at a bare space ("even on a ‖
  perfectly quiet machine") it sounded wrong to the user.
- **Supertonic pads every chunk**: median 500 ms of silence before the speech and
  712 ms after (`tight` run). A boundary between chunks was 1.0 to 1.5 s, against
  0.3 to 0.5 s for a comma or full stop inside a chunk, so even a comma cut
  sounded like a long wait.
- **Trimming alone makes gaps worse** (6 against 2): the lead plays shorter, so
  the second chunk has less time to render. With the punct3 cut, one gap is left,
  the paragraph whose long sentence has no comma in reach.

## Decision

The user listened to three versions of the ten paragraphs punct3 changes:
today, punct3 with only the cut trimmed, and punct3 with every boundary trimmed.
They chose the last. 0.3.0 ships it on the Linux hotkey path:
`SentenceChunker.Chunk(..., cutSecondAtClause: true)`, `EdgeSilence` (250 ms a
side at a sentence end, 150 ms at a cut, the first chunk's start and the last
chunk's end kept), no added silence at a cut, and `InterChunkSilenceMs` 0 by
default. The export and Speech Dispatcher path and Windows are unchanged.

Not measured: a GPU, other voices, languages other than English, a machine
slower than this one.

## Reproduce

```bash
cd spike/second-chunk-gaps
dotnet build -c Release -o bin
M=<store>/models     # holds onnx/ and voice_styles/
bin/Gaps $M F2 8 corpus.txt out.csv          # about 10 minutes
python3 gaps2.py out.csv
bin/Gaps $M F2 8 corpus.txt listen <dir>     # listening pairs a/b/c
```
