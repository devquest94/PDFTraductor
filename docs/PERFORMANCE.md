# Performance Decision Log

This document tracks the performance engineering work on PDFTraductor:
hypotheses, experiments, results, and the rationale for the choices that
were adopted or rejected. It is updated as the work progresses.

> **Convention:** numbers in the tables are illustrative placeholders
> until the real benchmark results from the user are pasted in. Do not
> erase "Pending" rows — they are the actual backlog.

---

## 1. Baseline (pre-optimization)

| Item | Value |
|---|---|
| Input PDF | 827 pages |
| Test range | `pages=1-10` |
| Wall-clock elapsed | **~16 min 35 s** |
| Translated pages | 10 |
| Pages / minute | **~0.60** |
| Throughput of pdf2zh process | CPU busy for the whole elapsed time |

### Observed signals (from the real run's logs)

- Several minutes of **preparation** before the first "ready" message.
- pdf2zh displayed an internal `0/10 ... 10/10` progress bar that reached 100 % in roughly half the elapsed time.
- After the progress bar hit 100 %, pdf2zh **continued consuming CPU for many additional minutes** (font subsetting, layout finalisation, output rendering, writeback).
- The final `ExitCode=0` happened at ~16:35, but pdf2zh had been "100 %" for several minutes before that.

**Implication (hypothesis):** the bottleneck is **not** the MiniMax call latency but the local pdf2zh work (parsing, font subsetting, output rendering) being done on a 827-page document for a 10-page request. The `-p 1-10` argument tells pdf2zh WHICH pages to translate, but the surrounding work (e.g. font subsetting) seems to happen on the whole document.

---

## 2. Phase 1: instrumentation and physical page slicing

### 2.1 Implemented

| Component | What it does |
|---|---|
| `TranslationPerformanceRecorder` | Per-phase `Stopwatch` + IDisposable `using` scope. Emits a final `[perf] JobId=...` summary with every phase's elapsed. |
| `IPhysicalPageExtractor` + `PdfSharpPageExtractor` | Uses PDFsharp 6.2.4 (`PdfDocument.AddPage(PdfPage)`) to deep-copy selected pages from the source PDF into a minimal target document. **No rasterization.** No re-rendering. The page dictionary is reused by reference where possible, so fonts, vector graphics, images, links and the text layer are preserved as-is. |
| `PhysicalPageSlicingService` | Decides whether to slice. Fast path: empty `pages` string, full-document range, or `EnablePhysicalPageSlicing=false` → returns the source path unchanged. Otherwise creates `data/jobs/{guid}/work/input-slice.pdf` and clears `fields.Pages` so the engine does NOT also pass `-p`. |
| `PhysicalPageSlicingDecision` | Captures `Sliced` / `ResolvedPages` / `InputPathForPdf2Zh` for the engine. |
| `--skip-subset-fonts` flag | `PdfArgumentBuilder` adds the flag when `PdfTranslation:SkipSubsetFonts=true`. |
| `IPdfChunkStrategy` + `NoChunkingStrategy` + `FixedSizeChunkStrategy` | Architectural placeholder for the next phase. `ChunkSizePages=0` keeps the current single-pdf2zh-per-document behaviour. |
| Bench harness (`tools/PDFTraductor.Benchmarks`) | Standalone dry-run program. No MiniMax, no real subprocess by default. Writes one JSONL line per scenario to `data/performance/translation-benchmarks.jsonl`. Add `--execute` to actually spawn pdf2zh. |
| `docs/PERFORMANCE.md` (this file) | Decision log. |

### 2.2 Bench matrix (TEMPLATE — fill with real results)

| Scenario | PreSlice | SkipSubset | Pages | Threads | Elapsed | CPU | PeakRAM | Pages/min |
|---|---|---|---|---|---|---|---|---|
| **BASELINE** | No | No | 10 | 4 | 16:35 | … | … | 0.60 |
| **B** (pre-slice) | Yes | No | 10 | 4 | … | … | … | … |
| **C** (pre-slice + skip subset) | Yes | Yes | 10 | 4 | … | … | … | … |
| **D** (pre-slice, +threads) | Yes | No | 10 | 8 | … | … | … | … |
| **E** (pre-slice + skip +threads) | Yes | Yes | 10 | 8 | … | … | … | … |

Then extend the table with larger page ranges once Phase 1 is validated:

| Scenario | Pages | Elapsed | Pages/min | Notes |
|---|---|---|---|---|
| 10 pages (B) | 10 | … | … | repeat 3× to measure variance |
| 25 pages | 25 | … | … | |
| 50 pages | 50 | … | … | |
| 100 pages | 100 | … | … | |

### 2.3 Hypothesis to validate (Phase 1)

If B's elapsed is **substantially** less than BASELINE (target: at least 30-50 % reduction), the bottleneck hypothesis (whole-document work) is confirmed and the optimisation is worth shipping. If B is approximately equal to BASELINE, slicing does not help — pdf2zh's "post-translation" phases must dominate — and we need to dig deeper (font handling, layout, output writeback) in Phase 2.

### 2.4 Quality gate (must hold for B and C to ship)

| Property | Method |
|---|---|
| Translated text | inspect translated PDF visually + side-by-side with original |
| Layout | visual |
| Code preservation (Consolas, Mono fonts) | verify `--skip-subset-fonts=false` keeps the existing TCP defaults |
| Math / formulas | same as before (TCP defaults applied regardless of slicing) |
| Output file size | log; the sliced output may be slightly smaller (no need to embed the unused fonts) |
| Errors | engine stderr tail |

A scenario that improves speed but breaks code preservation **does NOT ship.**

---

## 3. Phase 2 (NOT YET DONE — pending Phase 1 results)

If Phase 1 confirms the bottleneck hypothesis, the next steps are:

1. **Chunked translation** via `FixedSizeChunkStrategy` driven by `ChunkSizePages`.
   - 25 / 50 / 100 / 200 pages benchmarks.
   - Adaptive chunk size: deferred (no ML, no historical inference until we have data).
2. **Resume** of completed chunks across runs (CRUD job-store updates with `Completed` chunks that can be reused).
3. **Cache** of translated chunks keyed by SHA-256 of:
   - source chunk bytes
   - source/target languages
   - model name + version
   - prompt hash
   - `TechnicalContentPreservation` configuration

   Deferred — only if A/B benchmarks show we are re-running the same pages.

If Phase 1 **does NOT** confirm the bottleneck, we move to investigating the local pdf2zh phases (font loading, layout parsing, output rendering) — possibly upgrading pdf2zh or skipping font subsetting in a way that doesn't degrade the output.

---

## 4. Optimisations EXPLICITLY REJECTED so far

| Rejected | Reason |
|---|---|
| Lighter PDF library (iText 7, Aspose, Spire) | AGPL or commercial. PDFsharp is MIT and sufficient for the surgical copy we need. |
| OCR | The PDF already has a text layer; OCR would degrade quality. |
| Converting PDF → images → PDF | Strictly forbidden. Rasterisation loses the text layer. |
| GC.Collect() in hot paths | Micro-optimisation; no profiling evidence. |
| `Task.WhenAll(827 pages)` | Would explode MiniMax rate limits and oversubscribe CPU/RAM. |
| Auto-detecting best thread count from `Environment.ProcessorCount` | Risk of oversubscription; needs measurements first. |
| Adaptive chunk sizer | Premature without baseline data. |
| Skipping font subsetting by default | Quality concern: only the test pass for C should enable it. |
| Cache by document hash | The user controls whether the same chunk is translated twice; we don't need to second-guess. |
| Synchronously calling MiniMax outside pdf2zh | pdf2zh handles batching and retries; bypassing it would duplicate logic and risk rate limits. |
| `Task.Run()` to offload CPU work | The subprocess IS the offload — adding more concurrency is counterproductive. |
| String interpolation optimizations (`Path.Combine`, small LINQ) | No profile evidence that they matter. |

---

## 4.1 Page passthrough (Phase 2+)

`PdfTranslation:Chunking:PreserveOriginalPageRanges` permite copiar
byte-a-byte ciertos rangos de páginas del PDF original al output
final, sin pasar por `pdf2zh`. Útil para carátulas, páginas en otro
idioma, o diagramas de gran tamaño donde cualquier cambio de fuente
provoca solapamiento.

Ejemplo: preservar las páginas 1, 2 y 10, traducir el resto.

```json
{
  "PdfTranslation": {
    "Chunking": {
      "PreserveOriginalPageRanges": ["1-2", "10"]
    }
  }
}
```

Las entradas se validan al boot con `PageRangeParser.Parse`. Una
entrada mal formada aborta el arranque antes de aceptar requests.

Performance note: el page passthrough **no** evita la
sobrecarga local de `pdf2zh` para el resto del documento; sólo
elimina el trabajo de traducción LLM para los rangos preservados.
El bottleneck local (parsing + font subsetting) sigue siendo el
mismo para las páginas traducidas. Si el libro tiene >50 % de
páginas passthrough, el ahorro real es principalmente de tokens
de MiniMax, no de wall-clock.

Detalles, formato de entrada y validaciones en
[`docs/QUALITY.md`](QUALITY.md) §4.

---

## 5. Configuration snapshot (Phase 1 defaults)

```json
{
  "PdfTranslation": {
    "EnablePhysicalPageSlicing": true,
    "SkipSubsetFonts": false,
    "ChunkSizePages": 0,
    "MaxConcurrentPdf2ZhProcesses": 1,
    "MaxConcurrentTranslationChunks": 1,
    "Threads": 4
  },
  "Performance": {
    "EnablePerformanceMetrics": true,
    "BenchmarkLogPath": "data/performance/translation-benchmarks.jsonl"
  }
}
```

These are the values the user should be running the A/B/C benchmarks with. Any deviation must be documented in §4.

---

## 6. How to run the benchmarks (for the user)

> The bench loads `MiniMax:ApiKey` from the SAME User Secrets store that
> PDFTraductor.Api uses. The bench resolves
> `cfg.AddUserSecrets(typeof(MiniMaxOptions).Assembly, optional: true,
> reloadOnChange: false)` which reads the `[UserSecretsId]` attribute from
> the API assembly — no hard-coded GUID, no env-var copying, no
> `dotnet user-secrets list`. Run `dotnet user-secrets set MiniMax:ApiKey
> <value>` from the API project directory once and both the API and the
> bench pick it up.
>
> By default the bench is in **dry-run** mode: it loads the input PDF,
> runs physical pre-slicing, builds the EXACT same `ProcessStartInfo` as
> the engine (same `ISubprocessStartInfoFactory`), and emits a
> `TranslationBenchmarkResult` JSONL record. No pdf2zh child process is
> actually spawned. **Dry-run output is NOT a translation throughput
> measurement**:
>
> | Field | Dry-run | --execute (real) |
> |---|---|---|
> | `ExecutionMode` | `"DryRun"` | `"Real"` |
> | `PagesPerMinute` | `null` | computed from elapsed |
> | `CpuTimeMs` | `0` | real subprocess CPU time |
> | `PeakWorkingSetMb` | `0` | real subprocess peak RSS |
> | `OutputSizeBytes` | `0` (no output produced) | size of `*-mono.pdf` |
> | `ExitCode` | `0` | real exit code |
> | `Success` | `true` | `true` only if `*-mono.pdf` was found |
>
> Add `--execute` to also start pdf2zh and measure end-to-end
> `Elapsed / CpuTime / PeakRAM / OutputSize / PagesPerMinute`. With
> `--execute` and `ExitCode=0` but no translated output, the bench records
> `Success=false`, `FailureReason="pdf2zh exited successfully but
> translated output was not found in '...'"`, and `OutputSizeBytes=0`.
> Without `--execute`, the bench is always `Success=true` (it only ran
> the slicing + argument construction, which is a deterministic local
> operation that does not fail).

### Controlled vs realistic (cold vs warm)

The bench exposes `--ignore-cache` (default) and `--keep-cache` on its CLI.
`TranslationRequestFields.IgnoreTranslationCache` defaults to `false` in
production — the engine never bypasses its cache by accident. The bench
**always** sets it to `true` for the A/B/C comparison matrix so cached
translations cannot contaminate the numbers.

The result row carries the cache mode explicitly:

| Field | Meaning |
|---|---|
| `IgnoreTranslationCache` (bool) | `true` for the A/B/C matrix, `false` for warm runs |
| `CacheMode` (string) | `"Ignored"` (= controlled cold) or `"Enabled"` (= realistic warm) |

To run a warm / realistic run, pass `--keep-cache` to the bench instead
of `--ignore-cache`. The default for the bench CLI is `--ignore-cache`
because the A/B/C matrix is the contract this Phase 1 delivers.

#### Dry-run (no ejecuta `pdf2zh` ni consume tokens)

```bash
dotnet run --project tools/PDFTraductor.Benchmarks -- \
  --input "<PDF>" \
  --scenario A \
  --pages 1-10 \
  --pre-slice false \
  --ignore-cache

dotnet run --project tools/PDFTraductor.Benchmarks -- \
  --input "<PDF>" \
  --scenario B \
  --pages 1-10 \
  --pre-slice true \
  --ignore-cache

dotnet run --project tools/PDFTraductor.Benchmarks -- \
  --input "<PDF>" \
  --scenario C \
  --pages 1-10 \
  --pre-slice true \
  --skip-subset-fonts \
  --ignore-cache
```

#### Real (ejecuta `pdf2zh` y consume tokens)

```bash
dotnet run --project tools/PDFTraductor.Benchmarks -- \
  --input "<PDF>" \
  --scenario A \
  --pages 1-10 \
  --pre-slice false \
  --ignore-cache \
  --execute
dotnet run --project tools/PDFTraductor.Benchmarks -- \
  --input "<PDF>" \
  --scenario B \
  --pages 1-10 \
  --pre-slice true \
  --ignore-cache \
  --execute
dotnet run --project tools/PDFTraductor.Benchmarks -- \
  --input "<PDF>" \
  --scenario C \
  --pages 1-10 \
  --pre-slice true \
  --skip-subset-fonts \
  --ignore-cache \
  --execute
```

After running each scenario, copy the resulting JSONL line from
`data/performance/translation-benchmarks.jsonl` into the matrix in §2.2.

---

## 7. Open questions for the user

- [ ] Run A and B and paste the elapsed/CPU/RAM numbers here.
- [ ] Confirm the Quality Gate in §2.4 for B and C (the output PDFs still preserve code / formulas / layout).
- [ ] Decide whether `B` is worth shipping by default (if so, change `EnablePhysicalPageSlicing` default to `true` permanently).
- [ ] Decide whether `C` is safe to enable by default (if so, change `SkipSubsetFonts` default to `true` permanently).
- [ ] If B is much faster, decide chunk size for Phase 2 (25 / 50 / 100 / 200).
