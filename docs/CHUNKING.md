# Chunking and Resume

This document describes how PDFTraductor splits large translations into
chunks, persists per-chunk state, and how to resume an interrupted or
failed job through the HTTP API.

## Scope

- Chunk planning, slicing, retry, merge and aggregates all live in
  `src/PDFTraductor.Api/Services/Chunking/ChunkedPdfTranslationEngine.cs`.
- The HTTP resume endpoint is in
  `src/PDFTraductor.Api/Endpoints/TranslationEndpoints.cs`.
- The background worker (`TranslationBackgroundService`) consumes the
  job queue and persists `job.json` plus one `chunk-NNNN/chunk.json`
  per chunk.

## Configuration (`appsettings.json` → `PdfTranslation:Chunking`)

```json
{
  "PdfTranslation": {
    "Chunking": {
      "Enabled": true,
      "ChunkSizePages": 50,
      "MaxConcurrentChunks": 1,
      "ResumeIncompleteJobs": true,
      "MaxChunkAttempts": 2,
      "RetryBaseDelaySeconds": 5,
      "DeleteChunkInputsAfterSuccess": true,
      "DeleteChunkOutputsAfterMerge": false
    }
  }
}
```

| Key | Meaning | Default |
|---|---|---|
| `Enabled` | Master switch. When `false`, the engine short-circuits to the single-PDF path (`pdf2zh <input>`). | `true` |
| `ChunkSizePages` | Maximum pages per chunk. Jobs whose requested page count is `<= ChunkSizePages` also use the fast path (no per-chunk slicing). | `50` |
| `MaxConcurrentChunks` | Concurrency for chunk execution. Always clamped to `1` in this MVP because parallel `pdf2zh` invocations oversubscribe CPU and RAM. | `1` |
| `ResumeIncompleteJobs` | Tells the engine to reuse already-completed chunk outputs across calls. Required for resume to be effective. | `true` |
| `MaxChunkAttempts` | Per-chunk retries before the chunk is marked `Failed`. `1` means no retry. | `2` |
| `RetryBaseDelaySeconds` | Base for exponential jitter delay between retries. | `5` |
| `DeleteChunkInputsAfterSuccess` | Free per-chunk sliced PDFs when the chunk completes successfully. | `true` |
| `DeleteChunkOutputsAfterMerge` | Free per-chunk translated PDFs once the merged `*.merged.pdf` exists. | `false` (keeps outputs for re-merge) |

## Lifecycle of a chunk

1. **Planning.** When a job is dequeued and chunking is enabled, the engine
   computes a `List<PageRange>` based on `Pages` (if the user requested a
   subset) or the full document. Empty plans abort with
   `"Chunk planner produced an empty plan..."`.
2. **Snapshot.** Before any work begins, a `JobConfigSnapshot` is written
   to `job.json`. The snapshot is the contract for **resume safety**: see
   the next section.
3. **Slicing.** For each chunk the engine calls `IPdfPageExtractor` to
   produce a minimal PDF in `data/jobs/{guid}/work/chunks/chunk-NNNN/input.pdf`.
   `job.SliceElapsedMs` and `job.PhysicalSlicesCreated` are updated.
4. **Attempt loop.** The engine invokes `ISinglePdfTranslationEngine` with
   `PreparedInput=true` so `pdf2zh` receives only the sliced pages (no
   `-p` flag). On failure, the engine classifies the error
   (`ChunkRetryClassifier`) into:
   - **Retry** (transient) → `RetryBaseDelaySeconds` exponential jitter,
     `job.RetriedChunks++`.
   - **FatalNoRetry** → chunk marked `Failed`, engine aborts.
   - **ExceededAttempts** → chunk marked `Failed`, engine aborts.
5. **Persistence.** After each chunk the engine calls
   `RecomputeAggregatesFromStore` and writes `job.json`. This means a
   crash at any point leaves a coherent checkpoint.
6. **Merge.** When every chunk is `Completed`, the engine merges the
   chunk outputs to `data/jobs/{guid}/output/{basename}.merged.pdf` and
   records the path in `job.OutputFilePath`.
7. **Final rename.** `TranslationBackgroundService` copies the merged
   file to `data/jobs/{guid}/{original}.{lang}.pdf` and marks the job
   `Completed`.

### Files on disk

```
data/jobs/{guid}/
├── job.json                              ← full job record + config snapshot
├── work/chunks/chunk-0001/chunk.json     ← per-chunk state
├── work/chunks/chunk-0001/input.pdf      ← physical slice (if not deleted)
├── work/chunks/chunk-0001/output/output.pdf ← translated slice
├── output/{basename}.merged.pdf          ← merged result (engine step)
└── {original}.{lang}.pdf                 ← final file served by GET /download
```

## Resume safety: the config snapshot

The snapshot recorded in `job.json` at planning time contains the values
that must NOT change between two attempts of the same job:

- `TranslationService`, `Model`, `BaseUrl`
- `ChunkSizePages`, `MaxConcurrentChunks`, `MaxChunkAttempts`,
  `RetryBaseDelaySeconds`, `ResumeIncompleteJobs`,
  `DeleteChunkInputsAfterSuccess`, `DeleteChunkOutputsAfterMerge`
- `Threads`, `SkipSubsetFonts`
- `PromptPath` + SHA-256 hash of the prompt file
- `PreservationEnabled` + pattern counts

If any field differs from the live configuration, the engine aborts with
`TranslationOutcome(false, "Resume aborted: current configuration is
incompatible with the snapshot persisted in job.json.", null)`. The
worker then persists `Status=Failed` with that reason and stops. This
prevents accidentally mixing results from two incompatible runs into the
same merged PDF.

Per-chunk output validation re-opens each chunk's `output.pdf` with
PDFsharp and verifies the page count. If a previously-`Completed` chunk
fails validation, its state is reset to `Pending` and it is reprocessed.

## HTTP API: resume

```
POST /api/translations/{id}/resume
       [?confirm=true]
```

Responses:

| Previous status | `confirm` | Response |
|---|---|---|
| missing | — | `404 NotFound` |
| `Queued` / `Processing` | — | `409 AlreadyActive` |
| `Completed` | — | `200 OK` with current view (idempotent, no requeue) |
| `Cancelled` | absent / `false` | `409 ResumeRequiresConfirm` |
| `Cancelled` | `true` | `202 Accepted` with `Status=Queued`, job re-enqueued |
| `Failed` | — | `202 Accepted` with `Status=Queued`, job re-enqueued |

Successful requeue side-effects:
- `Status=Queued`, `StartedAt=null`, `CompletedAt=null`, `Error=null`.
- `OutputFileName` and `OutputFilePath` cleared (a new merged file will
  overwrite them).
- The job id is enqueued back into `ITranslationQueue`. The next free
  worker picks it up; chunked state on disk (`job.json`,
  `work/chunks/*`, partial `output.pdf` files) is preserved and reused.

## Worker pool (bounded)

La ejecución concurrente de chunks se delega en
`ChunkWorkerPool` (`src/PDFTraductor.Api/Services/Chunking/ChunkWorkerPool.cs`).
El pool es **bounded** mediante un `SemaphoreSlim(maxParallel,
maxParallel)` creado por invocación: cada chunk pide un slot al
inicio y lo libera en `finally`, así el motor nunca ejecuta más de
`maxParallel` ejecuciones de `ISinglePdfTranslationEngine` a la vez.

```
Channel<Guid>                  ChunkWorkerPool.RunAsync(chunks, executor, maxParallel, ct)
  │                            │
  │ Guid(jobId)                │  N tasks (una por chunk)
  │ ──────────────────────►    │   │
  │                            │   ▼
  ▼                            │  semaphore.WaitAsync(ct)  ◄── capacity = maxParallel
BackgroundService              │   │  (bloquea si el pool está lleno)
  │                            │   ▼
  └─ ChunkedPdfTranslationEngine.RunAsync   executor(chunk, ct)  ◄── traducción pdf2zh
                               │   │            │
                               │   │            └── ChunkExecutionResult (Success/Fatal/...)
                               │   ▼
                               │  semaphore.Release()
                               │
                               └─ Task.WhenAll(...) ──► executedCount
```

Comportamiento:

- **Backpressure natural.** Si `maxParallel=1` y hay 17 chunks
  pendientes, el segundo espera en `WaitAsync` hasta que el primero
  libere el slot. No hay busy-loop ni polling.
- **Cancelación cooperativa.** El `CancellationToken` corta el
  `WaitAsync` (cualquier chunk en cola se queda sin slot) y el
  `executor` (que internamente propaga la cancelación a `pdf2zh`).
- **Fatal corto-circuito.** Si un chunk devuelve
  `ChunkExecutionOutcome.Fatal`, el pool marca `fatalSeen=1`. Los
  workers que aún no habían adquirido el slot salen sin ejecutar;
  los que ya están dentro terminan. `Task.WhenAll` siempre
  completa.
- **Exceptions dentro del worker se loguean y también disparan
  `fatalSeen`.** Un chunk que lanza una excepción no controlada no
  paraliza el motor.

Aislamiento contra el provider: además del pool bounded, el
`ProviderLoadCoordinator` (`Services/Concurrency/ProviderLoadCoordinator.cs`)
añade un **cooldown por sobrecarga**. Si `pdf2zh` emite stderr con
`429`, `529` o `overloaded_error`, el coordinator activa
`ShouldPauseNewChunks=true` durante el `ProviderOverloadCooldownSeconds`
configurado (default 30 s). El `ChunkedPdfTranslationEngine` lee
`CooldownRemaining` y, antes de adquirir el slot del pool, espera ese
tiempo con `Task.Delay`.

```
ChunkedPdfTranslationEngine
  │
  ├─ ProviderLoadCoordinator.CooldownRemaining > 0 ?
  │     │
  │     ▼
  │   Task.Delay(CooldownRemaining)  ◄── pausa global para todos los chunks
  │     │
  │     ▼
  ├─ ChunkWorkerPool.RunAsync(chunks, executor, maxParallel, ct)
  │     │
  │     └─ ... (bounded por SemaphoreSlim, ver diagrama anterior)
  │
  └─ executor(chunk) detecta "529" en stderr
        │
        ▼
      ProviderLoadCoordinator.Report(Overloaded)
        │
        ▼
      _cooldownUntilUtc = now + DefaultCooldown (30 s)
        │
        ▼
      siguientes chunks se pausarán antes de pedir slot
```

Implicación práctica: subir `MaxConcurrentChunks` por encima de 1
**no** reduce el tiempo si el provider está sobrecargado; el
cooldown actúa como un semáforo global y los workers se quedan
bloqueados en `Task.Delay` independientemente de cuántos slots
haya. Subir `Threads` (dentro de un solo `pdf2zh`) sí reduce el
tiempo porque cada proceso `pdf2zh` lanza sus propios hilos
internos.

---

## Worker behaviour (`TranslationBackgroundService`)

- **Snapshot check.** Delegated to the chunked engine. If the engine
  returns `Success=false` with `"Resume aborted: current configuration is
  incompatible..."`, the worker persists `Status=Failed` and stops.
- **Success.** `Status=Completed`, `CompletedAt=UtcNow`,
  `OutputFilePath` copied to `<original>.<lang>.pdf`, persisted.
- **Failure.** `Status=Failed`, `Error = engine.ErrorDetail` enriched
  with `Chunk N/M original pages start-end reason=...` for each failed
  chunk, persisted.
- **Cancellation.** `Status=Cancelled`, `Error="Cancellation requested."`,
  persisted. Chunk-level state on disk is preserved so a subsequent
  resume picks up where the cancellation left off.
- **Aggregate sync.** After every `RunAsync` (success or failure) the
  worker calls `IPdfTranslationEngine.RecomputeAggregates(job)`. This
  rewrites `CompletedChunks`, `FailedChunks`, `CancelledChunks`,
  `CompletedPages`, `OverallProgressPercent`, etc. directly from the
  chunk store, so any stale counts left behind by a crash are corrected
  before the final status is persisted.

## Job view (`GET /api/translations/{id}`)

Beyond the original fields, `TranslationJobView` now exposes:

| Field | Type | Notes |
|---|---|---|
| `chunkingEnabled` | bool? | From the persisted snapshot. Null when no snapshot exists yet. |
| `chunkSizePages` | int? | From the persisted snapshot. |
| `totalChunks` | int? | Number of planned chunks. Null when chunking was not applied. |
| `completedChunks` | int | Number of chunks with `Status=Completed`. |
| `failedChunks` | int | Number of chunks with `Status=Failed`. |
| `cancelledChunks` | int | Number of chunks with `Status=Cancelled`. |
| `currentChunk` | int? | 1-based index of the chunk currently executing. |
| `requestedPages` | int? | Resolved page count the user asked to translate. |
| `completedPages` | int | Sum of `PageCount` across `Completed` chunks (no work-in-progress included). |
| `overallProgressPercent` | double | 0-100 percentage of requested pages translated so far. |
| `activeProcessingElapsedMs` | long | Wall-clock spent inside `pdf2zh` subprocesses. |
| `mergeElapsedMs` | long | Wall-clock spent merging chunk outputs. |
| `sliceElapsedMs` | long | Wall-clock spent producing physical slices. |
| `retriedChunks` | int | Number of chunk-level retry attempts. |
| `chunkingApplied` | bool | True when the chunked engine actually created chunks. |
| `physicalSlicesCreated` | int | Number of per-chunk PDFs produced by the slicer. |

The previous fields (`status`, `fileName`, `sourceLanguage`,
`targetLanguage`, `pages`, `createdAt`, `startedAt`, `completedAt`,
`outputFileName`, `error`) are unchanged.

## Limitations

- The chunked engine's `MaxConcurrentChunks` is always effectively `1`
  in this MVP because parallel `pdf2zh` invocations oversubscribe CPU
  and RAM on the supported hardware.
- Resume is **opt-in via the HTTP endpoint**. There is no automatic
  watchdog that re-enqueues a job left in `Queued` after a process
  restart — the worker reads `Channel<Guid>` only on its startup loop.
- Config-snapshot incompatibility aborts the job instead of adapting.
  Fix the configuration (or delete the job) and `POST /resume` again.
- The merged file (`{basename}.merged.pdf`) is kept on disk after a
  successful run because `DeleteChunkOutputsAfterMerge` defaults to
  `false`. Set it to `true` if disk space is constrained and you do not
  need the per-chunk outputs for inspection.
- The fast path (`chunking disabled` or `requested pages <=
  ChunkSizePages`) does NOT use chunks. All the chunk fields on the job
  view remain at their defaults (zeros and nulls).