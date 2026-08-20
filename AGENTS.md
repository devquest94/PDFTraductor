# AGENTS.md — PDFTraductor

Instrucciones operativas para agentes OpenCode que trabajen en este repositorio.
Idioma de trabajo: **español**. Código, CLI, logs y mensajes técnicos en inglés cuando sea el idioma original.

## 1. Qué es este proyecto

Herramienta **personal y local** (no SaaS) que traduce PDFs preservando el layout, exponiendo una **Minimal API en .NET 10** que orquesta el motor **PDFMathTranslate (`pdf2zh`)**. El único LLM permitido es **MiniMax** vía Subscription Key.

> **Regla crítica — protección de archivos estructurales.** Nunca borrar `PDFTraductor.slnx`, `.csproj`, `appsettings*.json`, `tools/prompts/*`, `docs/*` ni ningún archivo de la estructura del repositorio para resolver un lock de compilación. Si un ejecutable está bloqueado por un proceso en ejecución (`PDFTraductor.Api`, `PDFTraductor.Benchmarks`), detener **exclusivamente** ese proceso (`Stop-Process -Name "<process>" -Force`). La estructura del repositorio es el contrato; un lock de build nunca se resuelve eliminando archivos.

```
Upload PDF  →  .NET API  →  Channel<Job>  →  pdf2zh subprocess  →  MiniMax  →  *.es.pdf
```

Nada de Clean Architecture, BD, Docker, auth, frontend, CQRS, MediatR, RabbitMQ, Redis.

## 2. Estado del repo

- Repo recién inicializado. Sólo existe `README.md` (vacío) y un commit inicial en `master`.
- Remote: `https://github.com/devquest94/PDFTraductor.git`.
- No hay `AGENTS.md` previo, ni `opencode.json`, ni `.opencode/`, ni CI.
- Rama por defecto: **`master`** (crear `feat/<scope>` para trabajo nuevo).

## 3. Versiones y herramientas verificadas (NO improvisar)

| Componente | Versión /约束 | Notas |
|---|---|---|
| .NET SDK | **10.0.100+** (10.0.400 ya instalado) | TargetFramework `net10.0`. Verificar con `dotnet --list-sdks`. |
| `pdf2zh` (PyPI estable) | **`1.9.11`** (jul 2025) | Releases: <https://github.com/Byaidu/PDFMathTranslate/releases> |
| Python para `pdf2zh` | **3.11 o 3.12** exclusivo | `pdf2zh` **no soporta 3.13+**. El sistema tiene 3.13.14 → instalar Python 3.12 aislado (usar `uv`, NO `pip install` global). |
| Asset Windows recomendado | `pdf2zh-v1.9.11-with-assets-win64.zip` | Incluye fuentes + modelo DocLayout-YOLO pre-bundleados. Requiere `vc_redist.x64.exe`. |
| Workaround de red HF | `$env:HF_ENDPOINT = "https://hf-mirror.com"` | Sin esto la descarga del modelo falla en muchas regiones. |
| MiniMax `BASE_URL` | `https://api.minimax.io/v1` | **Debe terminar en `/v1`** (los 404 si falta son la primera causa de fallo). |
| MiniMax `MODEL` por defecto upstream | `MiniMax-M2.7` | El usuario quiere **`MiniMax-M3`** — sobreescribir siempre vía env var. |

## 4. Bloqueadores reales del entorno (leer antes de tocar nada)

1. **`pdf2zh` aún no está instalado** en este equipo. El primer paso obligatorio es ejecutar `tools/setup-pdf2zh.ps1` (o seguir sus pasos).
2. **Python 3.13 está en `PATH` pero no sirve** para `pdf2zh`. El script de setup debe usar `uv tool install --python 3.12 pdf2zh` (método oficial). Nunca `pip install pdf2zh` con el Python del sistema.
3. **`-s minimax` NO existe en `pdf2zh` 1.9.11.** El servicio MiniMax nativo fue mergeado en `main` después del último release. **No usar `-s minimax`** salvo que se instale desde `git+https://github.com/Byaidu/PDFMathTranslate.git@main` (inestable). **Por defecto usar `-s openailiked`** (OpenAI-compatible). Documentar cualquier desviación.
4. **No existe flag `--pages`.** El campo `pages` del request HTTP se mapea a `-p` con sintaxis `1-3,5` (rangos, comas, páginas sueltas — ver `docs/ADVANCED.md` upstream).
5. **El ZIP prebuilt de Windows requiere `vc_redist.x64.exe`** si no está instalado el runtime VC++. Incluir chequeo en el script de setup.

## 5. Reglas no negociables

- **Sólo traducir la capa textual real del PDF.** Imágenes, fotos, gráficos, diagramas, fórmulas, vectores, anotaciones → **NO TOCAR**. Nunca OCR sobre imágenes (aunque tengan texto dentro).
- **No prometemos preservación byte-a-byte del PDF.** El requisito es no OCR, no modificación intencional de imágenes / gráficos / contenido rasterizado, y preservar visualmente esos elementos delegando en PDFMathTranslate. La fidelidad final depende del motor upstream.
- **Código fuente, comandos, URLs, paths, emails, identificadores técnicos, fórmulas, acrónimos → preservar.** La preservación es **por capas**, no se garantiza al 100 % para todo el contenido: (a) pdf2zh aplica exclusiones por fuente (`PreservedTechnicalFontPatterns`, defaults monoespaciadas reales como Consolas/Cascadia/Mono; **NUNCA** usar `.*Ital.*` u otras regex tan amplias que capturen cursiva editorial — eso impediría traducir prosa normal en cursiva) y por fórmula (`PreservedFormulaFontPatterns` + `PreservedCharacterPatterns`); (b) lo que escape a esa detección cae al prompt de MiniMax (`tools/prompts/translation-prompt.txt`). El prompt dice preservar placeholders soportados `${lang_in}`, `${lang_out}`, `${text}` — no inventar más. Cualquier contenido preservado determinísticamente lo es **cuando pdf2zh identifica el span por una fuente que coincide con `PreservedTechnicalFontPatterns`**; el resto depende del prompt y **no puede garantizarse al 100 %**.
- **MiniMax es el ÚNICO proveedor LLM permitido.** Prohibido OpenAI, DeepL, Google, Azure, Gemini u otros. Si se usa `openailiked`, el `BASE_URL` debe apuntar a MiniMax (`https://api.minimax.io/v1`).
- **Subscription Key (`sk-cp-...`) NUNCA en código fuente, `appsettings.json`, `appsettings.*.json`, `README.md`, scripts versionados, commits, logs.** Sólo variable de entorno **`MINIMAX_API_KEY`** (leída en runtime, propagada al subproceso).
- **El modelo debe ser configurable sin recompilar** vía `MINIMAX_MODEL` (default upstream `MiniMax-M2.7`; recomendado por el usuario `MiniMax-M3`).
- **Descargar siempre solo `-mono.pdf`.** Renombrar a `<nombreOriginal>.<langDestino>.pdf` (ej. `software-engineering.es.pdf`). Nunca servir `-dual.pdf`.
- **No inventar progreso falso.** Si pdf2zh CLI no expone `currentPage/totalPages`, omitir esos campos en `GET /api/translations/{id}`.
- **No desactivar la caché de pdf2zh.** No pasar `--ignore-cache` salvo debugging manual.
- **No subir el PDF completo a MiniMax.** Sólo los fragmentos textuales que pdf2zh determine traducibles.
- **`MINIMAX_MODEL` configurable sin recompilar.** Default inicial `MiniMax-M3`. La Subscription Key puede no tener acceso a un modelo concreto; la API debe detectar e informar claramente este caso (no fallar en silencio). Ver `IMiniMaxModelVerifier` (§8).

## 6. Estructura objetivo del repo

```
PDFTraductor/
├── PDFTraductor.sln
├── src/PDFTraductor.Api/
│   ├── Endpoints/         (Minimal API endpoints)
│   ├── Services/          (PdfTranslationEngine, JobStore, etc.)
│   ├── Models/            (DTOs, JobRecord, opciones tipadas)
│   ├── Configuration/     (PdfTranslationOptions, MiniMaxOptions)
│   ├── Workers/           (TranslationBackgroundService : BackgroundService)
│   ├── Program.cs
│   └── appsettings.json   (sin secretos)
├── tests/PDFTraductor.Tests/   (xUnit)
├── tools/
│   ├── prompts/translation-prompt.txt
│   └── setup-pdf2zh.ps1
├── data/                  (gitignored)
│   ├── input/             (PDFs subidos, nombres por GUID)
│   ├── jobs/{jobId}/      (job.json + artefactos)
│   └── output/
├── .gitignore
└── README.md
```

`data/` y todos los `.pdf` van a `.gitignore`. Verificar antes de commitear.

## 7. Comandos exactos (Windows / PowerShell)

```powershell
# Verificar SDK
dotnet --list-sdks

# Compilar toda la solución
dotnet build PDFTraductor.sln

# Tests
dotnet test

# Ejecutar API (puerto por defecto 5xxx configurable)
dotnet run --project src/PDFTraductor.Api

# Setup del motor (una vez; idempotente)
pwsh tools/setup-pdf2zh.ps1

# Verificar instalación del motor
pdf2zh --version

# Variables de entorno requeridas antes de dotnet run
$env:MINIMAX_API_KEY = "sk-cp-..."    # NUNCA commitear
$env:MINIMAX_MODEL  = "MiniMax-M3"
$env:HF_ENDPOINT    = "https://hf-mirror.com"   # si hay problema de red HF
```

Orden recomendado al desarrollar: **`setup-pdf2zh.ps1` → `dotnet build` → `dotnet test` → `dotnet run`** → probar `/health` → probar Swagger.

## 8. Configuración y secretos

- Opciones tipadas: `PdfTranslationOptions` (ruta a `pdf2zh`, dirs input/output/jobs, `MaxPdfSizeMB`, `Threads`, `PromptPath`) y `MiniMaxOptions` (`Model`, `BaseUrl`). Bind desde sección `PdfTranslation` / `MiniMax` de `appsettings.json`.
- `appsettings.json` y `appsettings.*.json` **sólo valores no sensibles** (rutas, límites, nombres de servicio, prompt path). Verificar con `grep -r "sk-cp" src/` antes de cada commit.
- `MINIMAX_API_KEY` se lee **en cada request** y se inyecta al `ProcessStartInfo.Environment` del subproceso pdf2zh. **Su ausencia NO impide arrancar la API** (`/health` debe responder `miniMaxConfigured=false`). Los endpoints que **inician una traducción** (`POST /api/translations`) deben rechazarla con `400` claro mientras la clave no exista. La verificación se cachea en memoria y se refresca con TTL.
- `IMiniMaxModelVerifier` lanza una sonda `GET {BaseUrl}/models` con la `Authorization: Bearer` para detectar: (a) clave inválida → `keyValid=false`; (b) clave OK pero modelo no disponible → `modelAvailable=false`; (c) todo OK → `keyValid=true, modelAvailable=true`; (d) error de red → `unknown`. Resultado expuesto en `/health` (`miniMaxModelVerified`, `miniMaxModelAvailable`) y en el detalle de error de jobs fallidos por modelo no accesible.

## 9. API surface (contratos a implementar)

| Método | Ruta | Body / Params | Respuesta |
|---|---|---|---|
| `POST` | `/api/translations` | `multipart/form-data`: `file` (PDF), `sourceLanguage` (default `en`), `targetLanguage` (default `es`), `pages` (opcional) | `202` `{ id, status:"queued", fileName }` |
| `GET`  | `/api/translations/{id}` | — | `{ id, status, fileName, currentPage?, totalPages?, percentage?, error? }` |
| `GET`  | `/api/translations/{id}/download` | — | Stream del `<nombre>.<lang>.pdf` (mono renombrado) |
| `POST` | `/api/translations/{id}/cancel` | — | `{ id, status:"Cancelled" }` |
| `DELETE` | `/api/translations/{id}` | — | `204` (borra input + artefactos + `job.json`) |
| `GET`  | `/health` | — | `{ status, pdfMathTranslate:bool, miniMaxConfigured:bool }` (nunca la key) |

- **No mantener la request HTTP abierta** durante la traducción. Devolver `202` con `id` y procesar en `Channel<T>` + `BackgroundService`.
- **Upload grande:** configurar `KestrelServerOptions.Limits.MaxRequestBodySize`, `FormOptions.MultipartBodyLengthLimit` y `IISServerOptions` si aplica. Default configurable vía `PdfTranslationOptions.MaxPdfSizeMB` (**valor inicial 500**, target real del usuario = PDF de ~900 págs / >10 MB). Usar `MultipartReader` con stream a disco, **no** cargar en memoria.
- **Path traversal:** cualquier ruta resuelta con `Path.GetFullPath` debe pasar `StartsWith(rootDir + Path.DirectorySeparatorChar)` antes de cualquier I/O. Aplicar en upload, download, delete y working directory del subproceso.

## 10. Pipeline de invocación de `pdf2zh`

Argumentos **verificados contra 1.9.11** (revisar `pdf2zh --help` antes de cambiar):

```
pdf2zh "<input.pdf>" \
  -li <sourceLanguage> \
  -lo <targetLanguage> \
  -s openailiked \
  -o "<jobs/{jobId}/out>" \
  --prompt "<repo>/tools/prompts/translation-prompt.txt"
```

Más, según opciones configurables:
- `-p "<ranges>"` si el request trae `pages` (formato `1-3,5`).
- `-t <threads>` desde `PdfTranslationOptions.Threads` (default razonable: 4).
- `--ignore-cache` **NO** (queremos caché).

**Después** de la ejecución:
1. Buscar `<basename>-mono.pdf` en el directorio de salida (NO `-dual.pdf`).
2. Mover/copiar a `data/output/<jobId>/<nombreOriginal>.<langDestino>.pdf` con nombre legible.
3. Borrar `-dual.pdf` y temporales para ahorrar disco.

**Seguridad del proceso** (`IPdfTranslationEngine`):
- `ProcessStartInfo.ArgumentList.Add(...)` para cada argumento. **Nunca** concatenar strings.
- `RedirectStandardOutput = true`, `RedirectStandardError = true`.
- `WorkingDirectory` = directorio del job (no la raíz del repo).
- Validar que el ejecutable existe y es invocable al arrancar (`PdfTranslationOptions.Pdf2ZhExecutable`).
- Capturar `ExitCode`; mapear a `Failed` con stderr resumido en `job.error` (sin secretos).
- `CancellationToken` → `process.Kill(entireProcessTree: true)`.
- Propagar `MINIMAX_API_KEY` y `MINIMAX_MODEL` en `startInfo.Environment` (junto con `OPENAILIKED_BASE_URL=https://api.minimax.io/v1`, `OPENAILIKED_API_KEY=$MINIMAX_API_KEY`, `OPENAILIKED_MODEL=$MINIMAX_MODEL` para que `openailiked` use MiniMax).

## 11. Prompt de traducción

Archivo: `tools/prompts/translation-prompt.txt`. Sólo tres placeholders soportados por `pdf2zh`: **`${lang_in}`, `${lang_out}, `${text}`** — nada más. El prompt debe exigir preservar: código fuente, identificadores, paths, URLs, emails, números, fórmulas, comandos, placeholders. Output = sólo el texto traducido, sin explicaciones, sin comillas, sin prefijos.

## 12. Estados y persistencia de jobs

```
Queued → Processing → Completed
                 ↘ Failed
                 ↘ Cancelled
```

Persistencia por archivo: `data/jobs/{jobId}/job.json`. Esquema mínimo:

```json
{
  "id": "guid",
  "status": "Processing",
  "originalFileName": "software-engineering.pdf",
  "sourceLanguage": "en",
  "targetLanguage": "es",
  "pages": "1-10",
  "createdAt": "...",
  "startedAt": "...",
  "completedAt": null,
  "error": null,
  "outputFileName": null
}
```

Reescritura atómica (temp file + `File.Move`). No usar BD.

## 13. Validaciones de entrada

- Extensión `.pdf` (case-insensitive).
- `Content-Type` `application/pdf` o `application/octet-stream`.
- **Magic number** `%PDF-` en los primeros bytes del stream (no fiarse sólo del header HTTP).
- Tamaño ≤ `MaxPdfSizeMB`.
- Nombre de archivo: generar siempre **`{guid}.pdf`** en disco; conservar el nombre original **sólo** para mostrarlo al usuario y para el nombre de descarga final. Nunca usar el nombre del cliente para construir paths.

## 14. Logging

Usar `ILogger<T>` estándar de ASP.NET Core. Eventos a registrar:

```
JobCreated, FileSaved, TranslationStarted, CommandBuilt, ProcessStarted,
ProcessExited, OutputFound, JobCompleted, JobFailed, JobCancelled,
TotalElapsedMs
```

**NUNCA** loguear: `MINIMAX_API_KEY`, `Authorization`, `OPENAILIKED_API_KEY`, `sk-cp-*`, ni siquiera truncado. Añadir un `LoggerFilter` o `Redactor` que remplace esos valores antes de escribir.

## 15. Manejo de errores de MiniMax

Mapear `HttpRequestException` / respuestas no-2xx del subproceso a mensajes comprensibles en `job.error` (sin filtrar la key):

| Código / señal | Mensaje en `job.error` |
|---|---|
| `401`, `403` | "MiniMax rechazó la clave: verifica `MINIMAX_API_KEY`." |
| `429` | "MiniMax aplicó rate limit; reintentar más tarde." |
| Cuota agotada | "Cuota de MiniMax agotada." |
| Timeout | "Timeout contacting MiniMax." |
| Otro 4xx/5xx | "MiniMax devolvió <código>: <mensaje genérico>." |

Una excepción de MiniMax **no debe tumbar la API**. Aislar en el `BackgroundService` con try/catch que actualiza `job.status = Failed` y persiste.

## 16. Tests (no abusar)

xUnit. **Unit tests SÍ mockean `IPdfTranslationEngine` y `IJobStore`** (con hand-rolled fakes o `Moq`). Lo que **no** se hace en unit tests:

- Invocar el binario real `pdf2zh`.
- Llamadas reales a MiniMax HTTP.
- Tocar la red (salvo `WebApplicationFactory` con `HttpClient` stub).

La ejecución real de `pdf2zh` y la verificación con MiniMax real pertenecen a **integration / manual tests** (no automatizados en CI).

Cubrir:

- Validación de PDF (magic number, tamaño, extensión).
- Sanitización / generación de nombres seguros (GUID, sin path traversal).
- Creación y transición de estados de `JobRecord`.
- Builder de argumentos para `pdf2zh` (verifica `ArgumentList`, no string concat).
- Detección del archivo `-mono.pdf` y renombrado al nombre final.
- Resolución de paths con `Path.GetFullPath` y guard de path traversal.
- Mapeo de páginas (`pages="1-3,5"` → `-p "1-3,5"`).
- Redacción del logger.
- Endpoints con `WebApplicationFactory` y `IPdfTranslationEngine` falso (no se ejecuta subproceso).
- `IMiniMaxModelVerifier` con `HttpMessageHandler` mockeado.

## 17. Primera prueba real (orden obligatorio)

**No procesar el PDF completo (~900 páginas reales) en la primera ejecución.** Flujo de validación manual:

1. Probar `/health` → todos `true`.
2. Abrir Swagger.
3. Subir el PDF con un rango concreto — por ejemplo `pages="232-234"` para validar mezcla prosa+código+output+stack trace.
4. `GET /api/translations/{id}` hasta `Completed`.
5. Descargar y revisar **manualmente**: calidad, fuentes, posiciones, imágenes, gráficos, tablas, código, saltos de línea, solapamientos.
6. Sólo después, lanzar el documento completo.

Importante: aunque la configuración por defecto intenta preservar **todo** el contenido técnico vía pdf2zh `-f` + `-c` + prompt endurecido, **la verificación visual sigue siendo obligatoria**. El test 232-234 sirve para confirmar (a) que la prosa se traduce, (b) que los spans monoespaciados se preservan, (c) que los identificadores en cursiva editorial **se traducen**, y (d) que no hay regresiones visuales. No afirmar "100 % preservado" sin esa revisión.

## 18. Skills OpenCode relevantes en este workspace

Cuando aplique, cargar:
- `dotnet-conventions` — convenciones C# / .NET.
- `dotnet-release-workflow` — al preparar release.
- `architecture-guardrails` — antes de agregar un componente nuevo.
- `testing-workflow` — al escribir tests.
- `commit-workflow` y `terse-commit` — al commitear.
- `pdf` — si hay que operar con PDFs.
- `terse-bilingual` — para respuestas concisas en español.

## 19. Criterios de aceptación (checklist del usuario)

Antes de declarar terminado, todos deben pasar:
1. `dotnet build` sin errores.
2. `dotnet test` en verde.
3. Swagger permite subir PDF y obtener `jobId`.
4. Job queda `Queued` y luego avanza a `Processing` → `Completed`.
5. pdf2zh recibe el archivo correctamente.
6. pdf2zh utiliza MiniMax (verificable en logs: servicio `openailiked` apuntando a `https://api.minimax.io/v1`).
7. `MINIMAX_API_KEY` **nunca** aparece en código, settings, README, git, logs.
8. `GET /api/translations/{id}` funciona.
9. Descarga devuelve `<original>.<lang>.pdf` (mono).
10. Imágenes originales presentes y sin modificar.
11. Gráficos presentes y sin modificar.
12. No hay OCR sobre imágenes.
13. Código fuente intacto en la salida.
14. Texto natural traducido.
15. PDFs grandes procesados vía disco/stream, sin OOM.
16. Error de MiniMax no derriba la API.
17. Errores quedan registrados.
18. README documenta instalación y uso.

## 20. Caveats y cosas que pueden fallar

- **Disco:** PDFs grandes + caché de pdf2zh pueden llenar `data/jobs/` rápido. Considerar limpieza periódica de jobs antiguos o job de GC. Documentar el comportamiento actual si no se implementa.
- **Memoria del proceso .NET:** pdf2zh puede consumir mucha RAM en PDFs grandes. Aislar en subproceso ya mitiga esto; no intentar cargar PDFs en `MemoryStream`.
- **Modelo DocLayout-YOLO:** primera ejecución descarga ~700 MB. Usar el ZIP `with-assets` para evitarlo. Si falla, `HF_ENDPOINT=https://hf-mirror.com`.
- **Cambio de flag `-s minimax`:** si en el futuro se actualiza a una versión donde `-s minimax` exista, **revisar y simplificar** la configuración de env vars (eliminar el workaround `openailiked`). Documentar el cambio en CHANGELOG.
- **Idiomas:** los códigos que acepta pdf2zh son los definidos en `docs/ADVANCED.md` upstream (Google/DeepL codes). Validar antes de aceptar valores arbitrarios.

## 21. Si encuentras una limitación real de pdf2zh

El usuario fue explícito: **no inventar soluciones que reemplacen al motor ni ocultar el problema**. Cuando un requisito no pueda cumplirse por una limitación real, documentar en el README bajo "Limitaciones conocidas":

- Qué requisito está afectado.
- Cuál es la limitación concreta de pdf2zh.
- Qué comportamiento real se observa.
- Cuál es la alternativa más segura (o si no la hay, decirlo).