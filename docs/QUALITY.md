# Quality Decision Log

Documento de decisión sobre la **calidad observada** al traducir un libro
técnico completo de **827 páginas** con `pdf2zh 1.9.11` + MiniMax, los
perfiles de chunking/preservación que el operario puede elegir, y las
**limitaciones reales** del motor que este proyecto no puede disimular.

> Este documento **no ejecuta benchmarks**. Solo describe configuraciones
> reproducibles y observaciones manuales sobre páginas concretas del libro
> de referencia. Las cifras de tiempo son las de la Baseline del §1 de
> [`docs/PERFORMANCE.md`](PERFORMANCE.md) hasta que el operario pegue los
> resultados reales de los escenarios A/B/C.

---

## 1. Resumen de la ejecución real (libro completo)

| Ítem | Valor |
|---|---|
| Documento | 827 páginas, prosa técnica en inglés, ~10 MB, mezclando prosa + código fuente + tablas + fórmulas + figuras vectoriales |
| Idioma origen / destino | `en` → `es` |
| Motor | `pdf2zh 1.9.11` (PyPI), servicio `openailiked` apuntando a `https://api.minimax.io/v1` |
| Modelo | `MiniMax-M3` (Subscription Key) |
| Estado al cierre | Traducción completa, revisión manual sobre 9 páginas representativas |
| Tiempo total (Baseline) | ~16 min 35 s para 10 páginas — extrapolación NO lineal al libro completo; el bottleneck es local (parsing + font subsetting + render) |
| Imágenes / gráficos | Presentes byte-a-byte en la salida (sin OCR) |
| Pérdidas observadas | Pérdida menor de marcadores/outlines en el merge; pequeños solapamientos de glifos en cursiva editorial con palabras técnicas |

### Observaciones reales

- **Procesamiento local, no de red.** La latencia de MiniMax no domina.
  El grueso del tiempo se va en `pdf2zh` trabajando sobre el documento
  completo aunque el `requested pages` sea un rango pequeño (ver
  [`docs/PERFORMANCE.md`](PERFORMANCE.md) §1).
- **Prosa: limpia.** Los párrafos narrativos se traducen con buena
  fidelidad. Las cursivas editoriales (nombres de libros, parámetros
  *italics*) **se traducen** correctamente porque pdf2zh no las confunde
  con código fuente.
- **Código fuente: preservado.** Los spans monoespaciados (Consolas,
  Cascadia, FiraCode) sobreviven intactos gracias a
  `PreservedTechnicalFontPatterns` y al prompt endurecido.
- **Tablas y figuras: intactas.** No se aplica OCR. Las imágenes y
  gráficos vectoriales pasan tal cual.
- **Merge con pérdida menor.** El merge con PDFsharp re-empaqueta las
  páginas; los outlines/bookmarks no se conservan (ver §9).
- **Apóstrofes tipográficos.** El carácter U+2019 (right single quote) en
  contracciones inglesas (`don't`, `it's`) se confunde a veces con un
  carácter de código. Ver §6.

---

## 2. Perfiles de chunking y provider

Los tres perfiles son **puntos de partida recomendados**, no valores
mágicos. Cambian cuatro parámetros que se acoplan entre sí: el número de
hilos que `pdf2zh` lanza por chunk, cuántos `pdf2zh` corren en paralelo,
cuántos chunks del mismo job se procesan a la vez, y cuánto se espera
después de una respuesta 529 (overloaded) del provider antes de reanudar.

> **Nota:** `ProviderOverloadCooldownSeconds` está **hard-coded a 30 s**
> en `ProviderLoadCoordinator.DefaultCooldown` en el código actual. Los
> valores documentados aquí representan el target de configuración; la
> exposición vía `appsettings.json` es una evolución prevista, no
> consumida todavía. Por ahora el cooldown se aplica
> uniformemente independientemente del perfil elegido. El nombre
> `ProviderOverloadCooldownSeconds` se mantiene por compatibilidad con
> configuraciones externas; aplica **tanto a `429` como a `529`** — el
> coordinator activa cooldown con la misma lógica `max(prev, now+cooldown)`
> cuando ve cualquiera de las dos señales.

### Tabla comparativa

| Parámetro | SAFE | BALANCED | AGGRESSIVE |
|---|---|---|---|
| `PdfTranslation:Threads` | 2 | 4 | 8 |
| `PdfTranslation:MaxConcurrentPdf2ZhProcesses` | 1 | 1 | 2 |
| `PdfTranslation:Chunking:MaxConcurrentChunks` | 1 | 1 | 2 |
| `ProviderOverloadCooldownSeconds` (target) | 60 | 30 | 15 |
| RAM pico estimada por job | ~1.5 GB | ~2.5 GB | ~5 GB |
| Wall-clock esperado para el libro de 827 p | 4-6 h | 2-3 h | 1-2 h |
| Riesgo de 429/529 | muy bajo | bajo | medio-alto |

### Cuándo usar cada uno

- **SAFE** — Provider con cuota ajustada, hardware modesto o conexión
  inestable. Acepta tiempos largos a cambio de no chocar contra rate
  limits.
- **BALANCED** — Default recomendado para la Subscription Key personal
  sobre hardware moderno (8+ GB RAM libre). Buen compromiso entre tiempo
  y estabilidad.
- **AGGRESSIVE** — Provider con cuota holgada y hardware con margen
  (16+ GB RAM, SSD). Maximiza throughput. Asume que el operario está
  dispuesto a ver algún 429 transitorio y reintentos.

### Cambio entre perfiles

El cambio se hace en `appsettings.json` y requiere **reiniciar la API**.
El snapshot de configuración persistido en `job.json` (§4 de
[`docs/CHUNKING.md`](CHUNKING.md)) **bloquea** cambios incompatibles: si
un job se quedó a medias con un perfil BALANCED y se intenta reanudar
con AGGRESSIVE, el motor aborta con `"Resume aborted: current
configuration is incompatible..."`.

---

## 3. Notas de provider (529 / 429 / 5xx)

`ProviderLoadCoordinator` clasifica cada señal de stderr de `pdf2zh` en
tres categorías usando `ProviderLoadSignalClassifier`. Las señales se
exponen en `job.json` como `Provider429Count`, `Provider529Count`,
`Provider5xxCount`, `ProviderCooldownCount`.

| Código / señal | Significado | Efecto en el motor | Recomendación |
|---|---|---|---|
| `429` (rate limit) | Cuota por minuto excedida | `Interlocked.Increment` del contador **y aplica cooldown** (`ShouldPauseNewChunks = true` durante `ProviderOverloadCooldownSeconds`). El chunk en vuelo no se cancela; los chunks pendientes esperan al cooldown. | Bajar `Threads` o `MaxConcurrentChunks`. |
| `529` (overloaded) | Proveedor saturado, reintentar más tarde | Aplica cooldown con la misma lógica que `429` (`ShouldPauseNewChunks = true` durante `ProviderOverloadCooldownSeconds`). | Esperar a que termine el cooldown; bajar perfil si se repite. |
| `5xx` (server error) | Error transitorio del backend | Contador incrementado, **sin cooldown**. La política de reintentos por chunk (`MaxChunkAttempts`) absorbe. | Si el patrón es constante, abrir issue al provider. |
| `overloaded_error` (texto) | Variante textual de 529 | Mismo tratamiento que 529. | Igual que 529. |

### Relación entre cooldown, paralelismo y throughput

- **Cooldown alto + paralelismo bajo = estable, lento.** Un cooldown
  largo significa que el motor espera más después de cada 529. Con
  paralelismo bajo nunca se acumulan requests pendientes que
  alimentarían el bucle.
- **Cooldown bajo + paralelismo alto = rápido, arriesgado.** Si el
  provider está sobrecargado, reducir el cooldown no lo descarga más
  rápido; sólo reintenta antes. El throughput sube a costa de más
  contadores `Provider529Count`.
- **El cuello de botella real es el subprocess, no el provider.** Subir
  `MaxConcurrentPdf2ZhProcesses` por encima de 1 satura RAM y CPU
  local antes de que el provider se entere. El balance recomendado es:
  subir `Threads` antes que `MaxConcurrentPdf2ZhProcesses`.

---

## 4. Page passthrough (`PreserveOriginalPageRanges`)

`PdfTranslation:Chunking:PreserveOriginalPageRanges` es una lista de
rangos `1-3,5` (mismo formato que `-p`) que el motor **no traduce**:
esos rangos se copian byte-a-byte del PDF original al output final.

Útil para:

- Carátulas, portadillas, páginas de copyright.
- Páginas con un idioma distinto al del libro (p.ej. un glosario en
  japonés dentro de un libro en inglés).
- Diagramas de gran tamaño donde cualquier cambio de fuente provoca
  solapamiento.

### Ejemplo de configuración

```json
{
  "PdfTranslation": {
    "Chunking": {
      "PreserveOriginalPageRanges": [
        "1-2",
        "10"
      ]
    }
  }
}
```

Con esa configuración, las páginas 1, 2 y 10 se copian del original sin
pasar por `pdf2zh`. El resto del documento se chunked normal y los
rangos preservados se intercalan en el orden correcto durante el merge.

### Validación

`ChunkingOptions.Validate()` parsea cada entrada con
`PageRangeParser.Parse` y rechaza rangos fuera de rango con
`InvalidOperationException` al arrancar la API. Una entrada mal
formada como `"1-3,abc"` aborta el boot antes de aceptar cualquier
request.

---

## 5. Glossary y `PromptComposer`

### `tools/prompts/technical-glossary.txt`

Lista de términos que el motor **no debe traducir** (c#, .net, blazor,
linq, …). Formato:

- Una entrada por línea, sin comillas.
- Líneas vacías y líneas que empiezan por `#` se ignoran.
- Matching case-insensitive (`ToLowerInvariant` en load).
- Los duplicados se deduplican.
- Si una línea parece un secreto (regex `SecretPattern` en
  `PromptComposer`), se descarta silenciosamente — el glosario nunca
  debe contener credenciales.

### `PromptComposer`

`IPromptComposer` / `PromptComposer` toma el prompt base
(`tools/prompts/translation-prompt.txt`) y el glosario, y produce un
prompt compuesto en disco con SHA-256 trazable.

Contrato:

1. Lee el prompt base; falla si falta o si le falta uno de los
   placeholders soportados.
2. Lee el glosario (si existe); si no existe, inserta el marcador
   `"(no glossary file was provided; ...)"` en lugar de fallar.
3. Inyecta un bloque `PROTECTED TERMS (do not translate; preserve
   verbatim):` al inicio del prompt compuesto, con un bullet `- term`
   por cada entrada del glosario.
4. Valida que el prompt compuesto **no contiene placeholders fuera de**
   la whitelist: `${lang_in}`, `${lang_out}`, `${text}`. Cualquier otro
   `${algo}` lanza `InvalidPromptException` (esos placeholders pasarían
   a `pdf2zh` que no los entiende).
5. Calcula tres SHA-256: base prompt, glosario y compuesto. Los hashes
   se persisten en `job.json` para auditoría de resume.
6. Escribe el prompt compuesto a disco (`UTF-8` sin BOM).

El prompt compuesto **se cachea** por la combinación
`baseSha + glossarySha`; si ninguno cambia, se reusa el archivo en lugar
de regenerarlo.

---

## 6. Perfil VChar (preservación de caracteres)

`TechnicalContentPreservation:VCharProfile` controla cómo se construye la
regex que preserva caracteres "no estándar" (no ASCII) cuando
`PreserveFormulas=true` y la fuente es matemática o simbólica.

### `Current` (default)

```
[\u0080-\ufaff]
```

Incluye **todo** el bloque Latin-1 Supplement, Latin Extended-A/B,
IPA, Spacing Modifier Letters, Combining Diacritical Marks, Greek,
Cyrillic, Hebrew, Arabic, Devanagari, Thai, etc. Incluye también
**U+2019** (right single quotation mark, `'`) porque cae dentro del
rango.

### `ApostropheFriendly`

```
[\u0080-\u2017\u201c-\ufaff]
```

Excluye explícitamente U+2018, U+2019, U+201A y U+201B (apóstrofos
tipográficos izquierdo, derecho, single low-9 y single high-reversed).
El resto del bloque sigue igual.

### Cuándo usar `ApostropheFriendly`

Por defecto, el LLM traduce "don't" a "no". Pero a veces la
extracción de texto del PDF entrega `don\u2019t` y el LLM, al ver
el carácter "raro", lo deja sin tocar (asume que es código). El
resultado es texto en inglés incrustado en español: "el método
`don\u2019t` falla cuando…".

Con `ApostropheFriendly`, esos apóstrofos se tratan como caracteres
normales y el LLM los procesa como texto traducible. La salida
queda "el método `don't` falla cuando…", que sigue siendo mezcla
pero ya no tiene U+2019 colgando.

Recomendación: usar `ApostropheFriendly` por defecto en libros en
inglés con prosa continua. Volver a `Current` sólo si se observa
que el LLM empieza a traducir código real (glifos U+2018/2019
dentro de un fragmento monoespaciado).

---

## 7. Preflight

`IPdfPreflightValidator` corre una validación estructural sobre el PDF
generado por `pdf2zh` (o por el merge) **antes** de devolver el job como
`Completed`. Se ejecuta en background, no en el path de subida.

### Qué valida (falla dura)

| Check | Comportamiento |
|---|---|
| Source path existe | `FailureReason` |
| Output path existe | `FailureReason` |
| Output size > 0 bytes | `FailureReason` |
| Source PDF legible (PDFsharp) | `FailureReason` |
| Output PDF legible | `FailureReason` |
| Page count del output = page count esperado (override o source) | `FailureReason` |

Si cualquier check duro falla, el job se marca `Failed` con el
`FailureReason` en `job.error`.

### Qué reporta como warning (no falla)

| Warning | Origen |
|---|---|
| Outline/bookmark count difiere entre source y output | PDFsharp merge los re-empaqueta (ver §10) |
| Annotation count difiere | Idem |
| `page N: size changed from WxHpt to WxHpt` | GeometryMismatch con delta > 1 pt |
| `page N: rotation changed from R1 to R2` | Cambio de rotación tras el merge |
| `Could not compare per-page geometry: ...` | Source o target no se pudo abrir en `Import` mode |
| `Could not inspect '...'` | PDFsharp no expuso outlines / annotations para ese documento |

El reporte se expone como `PdfPreflightReport` y se serializa en
`job.json` para auditoría.

---

## 8. Quality regression pages (revisión manual)

Estas son las **9 páginas concretas** del libro de 827 p usadas como
spot-check de regresión. Cada una combina de forma característica
prosa, código, fórmulas, tablas o figuras, y muestra de manera
representativa si la calidad se mantiene o se rompe.

| Página | Por qué es buen spot-check |
|---|---|
| 37 | Capítulo temprano con tabla densa y un bloque de código corto |
| 150 | Mezcla prosa + fórmula + lista enumerada |
| 233 | Bloque de código largo (>30 líneas) con comentarios en monoespaciado |
| 234 | Continuación del código anterior, útil para detectar cortes de línea |
| 408 | Sección con dos figuras vectoriales a página completa + pies |
| 514 | Tabla ancha de 5+ columnas con cabecera coloreada |
| 635 | Fórmula matemática grande en display math |
| 690 | Diagrama de arquitectura con etiquetas en cursiva editorial |
| 781 | Bibliografía con ~80 entradas en monoespaciado pequeño |

Cómo usarlas en una revisión:

1. Abrir el PDF original y el PDF traducido lado a lado.
2. Por cada página de la lista, verificar:
   - **Prosa**: se tradujo sin omitir frases.
   - **Código fuente**: idéntico byte-a-byte (incluyendo indentación).
   - **Fórmulas**: símbolos matemáticos preservados, sin "ñ" donde
     había una variable griega.
   - **Imágenes / figuras**: presentes, no desplazadas, no cortadas.
   - **Layout**: misma posición relativa de los elementos.
3. Si una página falla, abrir la siguiente de la lista — el patrón
   del fallo suele repetirse y confirma el alcance.

---

## 9. Limitaciones conocidas

Esta sección enumera **limitaciones reales del motor** que este
proyecto **no puede esconder**:

- **Sin resume intra-chunk.** `pdf2zh 1.9.11` procesa cada chunk de
  forma atómica desde dentro del subprocess. Si un chunk se interrumpe
  a la mitad (Ctrl-C, OOM kill, timeout), el chunk entero debe
  re-ejecutarse al reanudar; no hay checkpointing dentro del chunk.
  El resume es **entre** chunks, no **dentro** de un chunk.
- **Merge PDFsharp con pérdida.** El merge de chunks con
  `PdfSharpPdfMerger` re-empaqueta las páginas usando
  `target.AddPage(source.Pages[i])`. Esto preserva el contenido de la
  página (texto, imágenes, fonts) pero **pierde**:
  - Bookmarks / outlines jerárquicos.
  - Algunas anotaciones interactivas (formularios, comentarios de
    sticky note) que viven en el catalog del documento y no en la
    página.
  - Metadatos XMP completos (`dc:creator`, `pdf:Keywords`, …) — sólo
    se conservan los metadatos del Info dictionary.
- **Sin reaper de jobs antiguos.** `data/jobs/{guid}/` y
  `data/input/` crecen sin limpieza automática. El operario debe
  ejecutar `DELETE /api/translations/{id}` para borrar un job, o
  limpiar manualmente. No hay tarea programada que borre jobs
  `Completed` con más de N días. La caché de `pdf2zh` dentro de
  cada job chunk también se queda en disco.
- **Sin reintento transparente del provider.** Cuando `pdf2zh` falla
  por 429/529 a mitad de un chunk, el chunk entero se marca
  `Failed` y entra en la política de `MaxChunkAttempts`. No hay
  reintento "in-place" dentro de un chunk; hay reintento a nivel de
  chunk.
- **`U+2019` en código fuente.** Aunque el perfil sea
  `ApostropheFriendly`, si el LLM ve un apóstrofo tipográfico dentro
  de un span que `pdf2zh` clasificó como monoespaciado, **puede**
  dejarlo intacto (lo trata como identificador). El operario debe
  revisar las páginas 37, 233, 234, 781 que tienen código con
  apóstrofes en comentarios.
- **No hay re-merge automático.** Si un chunk cambia de estado
  manualmente (alguien borra `work/chunks/chunk-NNNN/output.pdf`),
  el job no se da cuenta. El operador debe `POST /resume` para
  forzar un nuevo merge desde los outputs en disco.
