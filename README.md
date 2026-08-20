# PDFTraductor

**Minimal API personal en .NET 10** que orquesta [PDFMathTranslate (`pdf2zh`)](https://github.com/Byaidu/PDFMathTranslate) usando tu **suscripción de MiniMax** (`sk-cp-…`) para traducir PDFs preservando el layout, las imágenes, los gráficos y el código fuente del documento original.

> **Importante:** PDFTraductor NO es una plataforma SaaS, NO hace OCR sobre imágenes y NO sube el PDF completo a MiniMax: sólo los fragmentos textuales que `pdf2zh` determine traducibles. La Subscription Key **nunca** se persiste en código, settings, README, git ni logs; vive sólo en la variable de entorno `MINIMAX_API_KEY`.

---

## 1. Requisitos

| Componente | Versión | Notas |
|---|---|---|
| .NET SDK | **10.0.100+** | `dotnet --list-sdks` |
| `uv` | cualquiera reciente | gestor de Python |
| Python | **3.11 o 3.12** (3.13 NO) | `pdf2zh 1.9.11` rechaza 3.13. El script `tools/setup-pdf2zh.ps1` lo provisiona aislado. |
| `pdf2zh` | **1.9.11** | instalado por `tools/setup-pdf2zh.ps1` |
| Suscripción MiniMax | Token Plan | `sk-cp-…` (env `MINIMAX_API_KEY`) |
| Visual C++ Redistributable | `vc_redist.x64.exe` | sólo si usas el ZIP prebuilt de Windows |

---

## 2. Instalación

```powershell
# 1. Clonar
git clone https://github.com/devquest94/PDFTraductor.git
cd PDFTraductor

# 2. Instalar el motor pdf2zh (Python 3.12 aislado + pdf2zh 1.9.11)
pwsh tools/setup-pdf2zh.ps1

# 3. Verificar
pdf2zh --version
dotnet --list-sdks
```

---

## 3. Configuración de secretos

**Antes** de arrancar la API, exportar la clave y el modelo. **Nunca** commitear valores reales.

```powershell
$env:MINIMAX_API_KEY = "sk-cp-XXXXXXXXXXXXXX"   # <- sustituir por tu Subscription Key real
$env:MINIMAX_MODEL  = "MiniMax-M3"              # default upstream es MiniMax-M2.7
$env:HF_ENDPOINT    = "https://hf-mirror.com"    # sólo si falla la descarga de DocLayout-YOLO
```

`/health` expone `miniMaxConfigured` (true/false) y `miniMaxModelAvailable` (true/false). Si la Subscription Key no incluye el modelo configurado, la API responde `400 ModelUnavailable` al subir un PDF y guarda el motivo en `job.error`.

---

## 4. Ejecutar

```powershell
dotnet build PDFTraductor.sln
dotnet test
dotnet run --project src/PDFTraductor.Api
```

La API arranca por defecto en `http://localhost:5080` (ver `src/PDFTraductor.Api/Properties/launchSettings.json`). Swagger UI en `/swagger`.

Comprobaciones rápidas:

```powershell
# Health
curl http://localhost:5080/health

# Swagger UI
start http://localhost:5080/swagger
```

---

## 5. API

| Método | Ruta | Body | Resultado |
|---|---|---|---|
| `POST` | `/api/translations` | `multipart/form-data`: `file` (PDF), `sourceLanguage`, `targetLanguage`, `pages` (opcional, ej. `1-10`) | `202` con `{ id, status:"queued", fileName }` |
| `GET` | `/api/translations/{id}` | — | `{ id, status, fileName, sourceLanguage, targetLanguage, pages, createdAt, startedAt, completedAt, outputFileName?, error?, chunkingEnabled?, chunkSizePages?, totalChunks?, completedChunks, failedChunks, cancelledChunks, currentChunk?, requestedPages?, completedPages, overallProgressPercent, activeProcessingElapsedMs, mergeElapsedMs, sliceElapsedMs, retriedChunks, chunkingApplied, physicalSlicesCreated }` |
| `GET` | `/api/translations/{id}/download` | — | Stream del PDF mono renombrado a `<nombreOriginal>.<lang>.pdf` |
| `POST` | `/api/translations/{id}/cancel` | — | Marca el job como `Cancelled` |
| `POST` | `/api/translations/{id}/resume` | `?confirm=true` (sólo cuando el estado previo es `Cancelled`) | `202` reencolando (cuando `Failed`/`Cancelled+confirm`), `200` idempotente cuando ya estaba `Completed`, `409 AlreadyActive` cuando está `Queued`/`Processing`, `409 ResumeRequiresConfirm` cuando está `Cancelled` sin `confirm=true`, `404` cuando el id no existe |
| `DELETE` | `/api/translations/{id}` | — | `204`. Borra input + artefactos + `job.json` |
| `GET` | `/health` | — | `{ status, pdfMathTranslate, miniMaxConfigured, miniMaxModelName, miniMaxModelVerified?, miniMaxModelAvailable? }` |

### 5.0. Chunking configuration (`PdfTranslation:Chunking`)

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

| Clave | Significado | Default |
|---|---|---|
| `Enabled` | Switch maestro. `false` corta al camino single-PDF (`pdf2zh <input>` directo). | `true` |
| `ChunkSizePages` | Máximo de páginas por chunk. Trabajos con `requested <= ChunkSizePages` también usan el fast-path (sin slicing por chunk). | `50` |
| `MaxConcurrentChunks` | Concurrencia de chunks. Clamped a `1` en este MVP. | `1` |
| `ResumeIncompleteJobs` | Permite reusar outputs de chunks ya completados entre llamadas. Requerido para que el resume sea efectivo. | `true` |
| `MaxChunkAttempts` | Reintentos por chunk antes de marcarlo `Failed`. `1` = sin reintentos. | `2` |
| `RetryBaseDelaySeconds` | Base para el jitter exponencial entre reintentos. | `5` |
| `DeleteChunkInputsAfterSuccess` | Libera el PDF físico del chunk cuando termina OK. | `true` |
| `DeleteChunkOutputsAfterMerge` | Libera los outputs por chunk tras el merge final. | `false` (conserva los outputs para re-merge / inspección). |

Detalles completos del ciclo de vida, snapshot de configuración,
validación de outputs por chunk y formato de los archivos en disco en
[`docs/CHUNKING.md`](docs/CHUNKING.md).

Defaults: `sourceLanguage=en`, `targetLanguage=es`.

### 5.1. Chunking profiles (SAFE / BALANCED / AGGRESSIVE)

Punto de partida para los cuatro parámetros que más afectan al
throughput. Valores exactos, trade-offs y página de referencia en
[`docs/QUALITY.md`](docs/QUALITY.md) §2.

| Parámetro | SAFE | BALANCED | AGGRESSIVE |
|---|---|---|---|
| `PdfTranslation:Threads` | 2 | 4 | 8 |
| `PdfTranslation:MaxConcurrentPdf2ZhProcesses` | 1 | 1 | 2 |
| `PdfTranslation:Chunking:MaxConcurrentChunks` | 1 | 1 | 2 |
| `ProviderOverloadCooldownSeconds` (target) | 60 | 30 | 15 |

`BALANCED` es el default recomendado para la Subscription Key personal
sobre hardware moderno. `SAFE` cuando la cuota del provider esté
ajustada o la conexión inestable. `AGGRESSIVE` sólo con margen de RAM
y SSD. Cambiar de perfil requiere reiniciar la API; si un job se
quedó a medias con un perfil, el snapshot de `job.json` bloquea el
resume con un perfil incompatible.

### 5.2. Endpoint `/resume` (Phase 1)

```
POST /api/translations/{id}/resume
       [?confirm=true]
```

Reencola un job `Cancelled` o `Failed` para que el `BackgroundService`
lo procese otra vez. El chunked engine reutiliza los outputs de
chunks ya completados (configurado por
`PdfTranslation:Chunking:ResumeIncompleteJobs=true`) — sólo se
re-procesan los chunks que estaban `Pending` o `Failed`. Por eso
`resume` es barato: si todos los chunks estaban `Completed`, el
engine llega al paso de merge sin re-traducir nada.

| Estado previo | `confirm` | Respuesta |
|---|---|---|
| `Queued` / `Processing` | — | `409 AlreadyActive` |
| `Completed` | — | `200 OK` (idempotente, sin requeue) |
| `Cancelled` | ausente / `false` | `409 ResumeRequiresConfirm` |
| `Cancelled` | `true` | `202 Accepted` (re-encolado) |
| `Failed` | — | `202 Accepted` (re-encolado) |
| inexistente | — | `404 NotFound` |

Detalles del ciclo de vida, snapshot de configuración, archivos en
disco y casos borde en [`docs/CHUNKING.md`](docs/CHUNKING.md) §3.

### 5.3. Preservation profiles (`VCharProfile`)

`TechnicalContentPreservation:VCharProfile` controla la regex que
preserva caracteres no-ASCII dentro de spans marcados como fórmulas
o símbolos. Dos perfiles:

| Profile | Regex | Incluye U+2019 (`'`) | Uso recomendado |
|---|---|---|---|
| `Current` (default) | `[\u0080-\ufaff]` | sí | Código con glifos mixtos |
| `ApostropheFriendly` | `[\u0080-\u2017\u201c-\ufaff]` | no | Prosa continua en inglés con apóstrofos tipográficos |

Por qué existe: el LLM a veces interpreta `don\u2019t` como
"identificador" y no lo traduce, dejando inglés incrustado en la
prosa española. `ApostropheFriendly` saca el U+2019 de la zona
protegida para que el LLM lo trate como carácter normal. Más
detalles en [`docs/QUALITY.md`](docs/QUALITY.md) §6.

### 5.4. Glossary y `PromptComposer`

`tools/prompts/technical-glossary.txt` es la lista de términos
técnicos que `pdf2zh` debe preservar sin traducir (c#, .net,
blazor, linq, xunit, …). Una entrada por línea; `#` marca
comentarios; matching case-insensitive.

`IPromptComposer` toma el prompt base + el glosario y produce un
prompt compuesto en disco con:

- Cabecera `PROTECTED TERMS` con un bullet por término.
- Hashes SHA-256 del prompt base, del glosario y del compuesto (se
  persisten en `job.json` para auditoría de resume).
- Validación de whitelist: sólo placeholders `${lang_in}`,
  `${lang_out}`, `${text}` se reenvían a `pdf2zh`. Cualquier otro
  `${algo}` lanza `InvalidPromptException` al boot.
- Redacción de líneas que parecen secretos (`sk-cp-…`,
  `Authorization`, `Bearer …`) dentro del glosario.

Si el archivo de glosario no existe, `PromptComposer` inserta el
marcador `(no glossary file was provided; the prompt is unchanged
from the base template.)` en lugar de fallar.

### 5.5. Preflight

`IPdfPreflightValidator` corre sobre el PDF generado (post-merge)
**antes** de marcar el job como `Completed`. No bloquea la request
de subida; corre en background.

| Resultado | Efecto en el job |
|---|---|
| Output ilegible, cero bytes, o `page_count_mismatch` | `Failed` con `FailureReason` en `job.error` |
| `outline_count` / `annotation_count` distinto del original | warning, no falla |
| Tamaño o rotación de página cambian > 1 pt | warning por página, no falla |

Reporte completo: `PdfPreflightReport` serializado en `job.json`
para auditoría. Detalles en [`docs/QUALITY.md`](docs/QUALITY.md) §7.

### 5.6. Flujo

```
Upload PDF ──┐
            ▼
  POST /api/translations ──► encolar (Channel<Guid>) ──► BackgroundService ──► pdf2zh ──► MiniMax ──► *.es.pdf
            │
GET /api/translations/{id} ◄─────── progreso (estado en data/jobs/{guid}/job.json)
            │
GET /api/translations/{id}/download ◄──── stream del mono renombrado
```

### 5.7. Variables de entorno propagadas al subproceso `pdf2zh`

`PdfMathTranslateEngine` mapea `-s openailiked` y propaga las credenciales como:

| Variable | Valor |
|---|---|
| `OPENAILIKED_BASE_URL` | `MiniMax.BaseUrl` (default `https://api.minimax.io/v1`) |
| `OPENAILIKED_API_KEY` | `$env:MINIMAX_API_KEY` |
| `OPENAILIKED_MODEL` | `$env:MINIMAX_MODEL` |
| `MINIMAX_API_KEY` | `$env:MINIMAX_API_KEY` (para futura integración nativa `-s minimax`) |
| `MINIMAX_MODEL` | `$env:MINIMAX_MODEL` |

---

## 6. Pipeline `pdf2zh`

Argumentos que invoca la API:

```text
pdf2zh <input.pdf>
  -li <sourceLanguage>
  -lo <targetLanguage>
  -s  openailiked
  -o  data/jobs/{guid}/out
  -t  <Threads>
  --prompt tools/prompts/translation-prompt.txt
  [-p <pages>  si el request incluye el campo "pages"]
```

Después: copia `<basename>-mono.pdf` a `data/jobs/{guid}/<nombreOriginal>.<lang>.pdf` y borra `*-dual.pdf`.

Detalles importantes:

- `pdf2zh` **no soporta** `--pages`: el campo HTTP `pages` se mapea a `-p` con sintaxis `1-3,5`.
- La caché interna de `pdf2zh` **se mantiene** activa (no se usa `--ignore-cache`).
- El primer arranque descarga el modelo `DocLayout-YOLO` (~700 MB). Si falla por red, fija `HF_ENDPOINT=https://hf-mirror.com`.
- `--mode precise` (backend v2) requiere submódulo y NO está habilitado por defecto.

---

## 7. Modelo nativo `minimax` vs OpenAI-compat

| Versión | `-s minimax` nativo | `-s openailiked` con `OPENAILIKED_BASE_URL=https://api.minimax.io/v1` |
|---|---|---|
| `pdf2zh 1.9.11` (PyPI actual) | NO incluido | **Soportado** (este proyecto usa esto) |
| `main` (post 1.9.11) | mergeado | también soportado |

Este MVP usa `-s openailiked` para máxima estabilidad. Para activar el servicio nativo cuando esté en una release estable, basta con cambiar `TranslationService` en `appsettings.json`.

---

## 8. Limitaciones conocidas

- **No OCR sobre imágenes.** El texto dentro de imágenes se queda intacto. Si necesitas traducirlo, rasteriza la página fuera de este flujo.
- **Conservación visual, no byte-a-byte.** PDFMathTranslate regenera el PDF; el motor upstream controla la fidelidad final. No se garantiza paridad binaria.
- **Progreso fiable.** pdf2zh CLI no expone `currentPage/totalPages`; `GET /api/translations/{id}` no rellena esos campos en la MVP.
- **Disco:** PDFs grandes + caché pueden crecer. Considera limpiar `data/jobs/` periódicamente.
- **`/health` requiere red** para verificar el modelo contra `https://api.minimax.io/v1/models`. Si no hay red, los campos aparecen como `unknown`.
- **Variable de entorno obligatoria sólo al traducir:** la API arranca sin `MINIMAX_API_KEY` y `/health` devuelve `miniMaxConfigured=false`. Sólo `POST /api/translations` la exige.

---

## 9. Tests

```powershell
dotnet test
```

41 tests xUnit cubren validación de PDF, sanitización de nombres, builder de argumentos, redacción de secretos, path traversal, transiciones de estado de jobs y los endpoints (`WebApplicationFactory` + `IPdfTranslationEngine`/`IJobStore`/verifier fakes — **no** se ejecuta `pdf2zh` real ni se llama a MiniMax en unit tests).

---

## 10. Estructura

```
PDFTraductor/
├── PDFTraductor.sln
├── src/PDFTraductor.Api/
│   ├── Endpoints/        (HealthEndpoints, TranslationEndpoints)
│   ├── Services/         (PathGuard, PdfValidator, JobStore, TranslationQueue,
│   │                       PdfArgumentBuilder, PdfMathTranslateEngine,
│   │                       MiniMaxModelVerifier, FileNameSanitizer)
│   ├── Configuration/    (PdfTranslationOptions, MiniMaxOptions)
│   ├── Models/           (JobRecord, JobStatus, Dtos, MiniMaxVerification)
│   ├── Logging/          (SecretRedactor, EnvironmentSensitiveValueProvider)
│   ├── Workers/          (TranslationBackgroundService)
│   ├── Program.cs
│   └── appsettings.json
├── tests/PDFTraductor.Tests/
│   ├── Fakes/
│   ├── PdfValidatorTests, JobRecordTests, PdfArgumentBuilderTests,
│   ├── FileNameSanitizerTests, PathGuardTests, SecretRedactorTests,
│   └── HealthEndpointTests, TranslationEndpointsTests
├── tools/
│   ├── prompts/translation-prompt.txt
│   └── setup-pdf2zh.ps1
├── data/                  (gitignored: input/, jobs/, output/)
├── AGENTS.md              (instrucciones operativas para agentes OpenCode)
└── README.md              (este archivo)
```

---

## 11. Privacidad y secretos

- Subscription Key se lee en **cada** request y se inyecta al `ProcessStartInfo.Environment` del subproceso `pdf2zh`.
- `SecretRedactor` reemplaza automáticamente `Bearer …`, `Authorization: …`, `MINIMAX_API_KEY=…`, `OPENAILIKED_API_KEY=…` y cualquier `sk-cp-…` en logs por `[REDACTED]`.
- Ejecuta `grep -r "sk-cp" src/` antes de commitear.

---

## 12. Performance engineering

The performance work follows a strict MEASURE → PROFILE → IDENTIFY → OPTIMIZE → BENCHMARK loop. The current baseline (10 pages from a 827-page book) is approximately **16:35 wall-clock** which is far too slow for the user's planned larger workloads.

### Phase 1 (current)

The following capabilities are already wired into the engine:

- **Physical page slicing** via [PDFsharp 6.2.4](https://www.nuget.org/packages/PDFsharp/6.2.4) (MIT). When `PdfTranslation:EnablePhysicalPageSlicing=true` and the user requests a strict page subset, the engine produces a minimal PDF containing only those pages (structural copy, no rasterization) and strips the `-p` argument so pdf2zh cannot accidentally process the rest of the document. The full-document fast path is detected by comparing the resolved page list to the source page count without re-opening the PDF. Disable to fall back to the legacy "full PDF + `-p`" behaviour.
- **Full-document `-p` strip**: `PhysicalSlicingDecision` exposes a `RemovePageArgument` boolean. The engine sets `fields.Pages = null` whenever `decision.RemovePageArgument` is true, regardless of whether `decision.Sliced` is true (we sliced) or false (we detected the full-document fast path). The `-p` flag is sent only when slicing is disabled AND the user provided a real subset.
- **`--skip-subset-fonts`** flag exposed through `PdfTranslation:SkipSubsetFonts`. Disables pdf2zh's font subsetting pass.
- **Per-phase performance instrumentation** (`PrepareInput`, `SlicePdf`, `BuildArguments`, `ResolveExecutable`, `StartProcess`, `Pdf2ZhProcessing`, `OutputDetection`, `OutputMove`, `Cleanup`, `Total`) emitting a single `[perf] JobId=...` summary line per translation. Disabled via `Performance:EnablePerformanceMetrics=false`. PhaseProgress percentages are extracted from BOTH stdout and stderr lines (tqdm-style) and labelled `PhaseProgress=` rather than `progress=` to avoid the user's "100% observed before end of job" observation.
- **Bounded ring buffer for stdout / stderr** (200 / 300 lines by default, `MaxCapturedStdoutLines` / `MaxCapturedStderrStderrLines` configurable). On failure the tail is included in the engine's `TranslationOutcome.ErrorDetail`. On success the tail is dropped.
- **Single source of truth for subprocess construction**: `ISubprocessStartInfoFactory` produces `ProcessStartInfo` with `UseShellExecute=false`, `RedirectStandardOutput=true`, `RedirectStandardError=true`, `CreateNoWindow=true`, `WorkingDirectory=<exe dir>`, all arguments added via `ArgumentList`, environment populated from the same `BuildSubprocessEnvironment` helper the production uses (only `OPENAILIKED_*` non-secret keys). The bench and the engine use the same factory; `string.Join` is used **only** in the human-readable bench log line, never in the subprocess command construction.
- **Translation-cache control**: `TranslationRequestFields.IgnoreTranslationCache` defaults to `false` in production (the engine never bypasses its cache by accident). The bench harness exposes `--ignore-cache` (default) and `--keep-cache` on its CLI; the A/B/C comparison matrix is contractually run with `--ignore-cache` so cached translations cannot contaminate the numbers. The bench result carries `IgnoreTranslationCache` + `CacheMode` (`"Ignored"` / `"Enabled"`) on the JSONL row to tell the reader which regime a row belongs to.
- **Heartbeat** every `ProgressHeartbeatSeconds` (default 10, clamped to ≥ 5) emitting `[Job X][pdf2zh][heartbeat] PID=… Elapsed=… CPU=… CpuDelta=… RAM=… PeakRAM=… Alive=…`. CpuDelta is the diff between consecutive CPU samples so a non-zero value means pdf2zh is still making progress. Stops when the process exits, the cancellation token fires or the engine completes.
- **Benchmark harness** at `tools/PDFTraductor.Benchmarks/`. Reads the SAME User Secrets as the API via `cfg.AddUserSecrets(typeof(MiniMaxOptions).Assembly, ...)` — no hard-coded GUID, no env-var copying, no `dotnet user-secrets list`. Dry-run by default (does NOT invent translation throughput). With `--execute` also spawns pdf2zh to measure end-to-end CpuTime + PeakRAM + OutputSize + PagesPerMinute. The translated output's size (the `*-mono.pdf`) is measured, not the input's. If `ExitCode=0` but no translated output is found, `Success=false` and `FailureReason="pdf2zh exited successfully but translated output was not found in '...'"`. Writes one JSONL line per scenario to `data/performance/translation-benchmarks.jsonl`.

### Running the A/B/C benchmarks

> **Note:** the bench is in **dry-run** mode by default. It does NOT call MiniMax and does NOT spawn pdf2zh unless you pass `--execute`. Use `--execute` only when the user is ready to spend real MiniMax tokens.

#### Dry-run

```powershell
dotnet run --project tools/PDFTraductor.Benchmarks -- `
  --input "<PDF>" `
  --scenario A `
  --pages 1-10 `
  --pre-slice false `
  --ignore-cache

dotnet run --project tools/PDFTraductor.Benchmarks -- `
  --input "<PDF>" `
  --scenario B `
  --pages 1-10 `
  --pre-slice true `
  --ignore-cache

dotnet run --project tools/PDFTraductor.Benchmarks -- `
  --input "<PDF>" `
  --scenario C `
  --pages 1-10 `
  --pre-slice true `
  --skip-subset-fonts `
  --ignore-cache
```

#### Real (`pdf2zh` + MiniMax)

```powershell
dotnet run --project tools/PDFTraductor.Benchmarks -- `
  --input "<PDF>" `
  --scenario A `
  --pages 1-10 `
  --pre-slice false `
  --ignore-cache `
  --execute
dotnet run --project tools/PDFTraductor.Benchmarks -- `
  --input "<PDF>" `
  --scenario B `
  --pages 1-10 `
  --pre-slice true `
  --ignore-cache `
  --execute
dotnet run --project tools/PDFTraductor.Benchmarks -- `
  --input "<PDF>" `
  --scenario C `
  --pages 1-10 `
  --pre-slice true `
  --skip-subset-fonts `
  --ignore-cache `
  --execute
```

After each run, copy the JSONL line from
`data/performance/translation-benchmarks.jsonl` into the matrix at
`docs/PERFORMANCE.md` §2.2.

### Configuration keys added

```json
{
  "PdfTranslation": {
    "EnablePhysicalPageSlicing": true,
    "SkipSubsetFonts": false,
    "ChunkSizePages": 0,
    "MaxConcurrentPdf2ZhProcesses": 1,
    "MaxConcurrentTranslationChunks": 1
  },
  "Performance": {
    "EnablePerformanceMetrics": true,
    "BenchmarkLogPath": "data/performance/translation-benchmarks.jsonl"
  }
}
```

### Decision log

`docs/PERFORMANCE.md` is the single source of truth for:
- the baseline,
- what was tried and what worked,
- what was tried and rejected (with reasons),
- the benchmark matrix,
- open questions for the user.

Every architectural change in this area is documented there before
merging.
