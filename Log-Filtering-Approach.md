# Server-side log filtering: proposed approach

## Goal and current behavior

Add server-side filtering of properties in Serilog compact-JSON NDJSON records while retaining forward file reads and streaming responses. This is a proposal for later evaluation, not an implemented feature.

Currently, `LogsController` reads UTF-8 lines as strings and writes batches to the response. `LogStreaming:BatchSize` configures the number of lines per batch; the starting default is 256. Batches can span files. The standard endpoint writes batches without forcing a flush after each one; `/api/logs/flush-per-chunk` flushes after every full batch and at completion. Transport and compression buffering mean batches are not necessarily network chunks. Compression remains optional.

Files are processed in descending filename order, preserving line order within each file. UTF-8 BOMs are removed, and line endings are normalized to LF, including an LF after an unterminated final line. Invalid UTF-8 is rejected. A line-count limit does not bound batch memory when individual lines are large. Each line is deserialized into a log-entry model; malformed JSON, non-object values, and incompatible known-field values are logged and skipped, even without a cutoff. The model uses a nullable `DateTimeOffset` for `@t`, nullable strings for the known Serilog text fields, and a `JsonElement` extension-data dictionary for other properties. In particular, numeric `@i` or `@l` values allowed by the broader CLEF specification are incompatible with this Serilog-oriented model. The original line is streamed, not a reserialized model. With `oldestTimestamp`, entries with missing or null `@t` are also logged and skipped, and streaming stops before the first entry at or before the cutoff. The prior preflight and `X-Skipped-Log-Files` header have been removed.

Stopping early assumes relevant records are encountered newest-first across and within files. The sample files are read oldest-first within each file, so an early cutoff can omit later entries that are newer than the cutoff.

Property filtering requires examining each candidate record, but does not necessarily require decoding every line to a .NET string or changing the direction of file reads.

## Options

| Approach | Benefits | Costs and considerations |
| --- | --- | --- |
| UTF-8 line framing and `Utf8JsonReader` | Low allocation; inspect relevant properties directly; write the original bytes for matches. | More parsing and buffer-management code, especially for nested values and records split across buffers. |
| UTF-8 line framing and `JsonDocument` | Simpler navigation for arbitrary or nested properties; no per-line UTF-16 string required. | Builds a temporary document for each inspected record; dispose it promptly. |
| `StreamReader.ReadLineAsync` and JSON parsing | Simple to implement and maintain. | Allocates a string for each line and decodes input to UTF-16. Preserving original bytes requires additional work or re-encoding. |
| Index or queryable log store | Can avoid scanning every record for repeated queries over large datasets. | Requires additional storage, ingestion and consistency management. Consider when measured scan costs justify it. |

## Recommended starting point

Evaluate byte-oriented line framing with `Utf8JsonReader`, particularly if the first set of filters is small and well-defined:

1. Read each file forward into pooled buffers and locate newline delimiters. Retain incomplete records across reads. Handle CRLF, a UTF-8 BOM at the start of each file, and a final line without a newline.
2. Parse each complete record as UTF-8. Use `ValueTextEquals` for property names, including escaped JSON property names. Inspect filter-relevant values and skip nested values when appropriate.
3. For each match, write the original record bytes to the existing compressed or uncompressed response stream. Preserve delimiters where present and ensure output records remain newline-delimited. Preserve file ordering, cancellation, and backpressure.
4. Return pooled buffers on every exit path. Define and enforce a maximum record size to prevent unbounded memory growth. A growable pooled buffer is a straightforward starting point; `PipeReader` with `ReadOnlySequence<byte>` is another option for handling records spanning segments without necessarily copying them.

This alternative would replace the current string-based batching path: each candidate record must be framed and inspected. Some string comparisons can remain in UTF-8, but operations such as culture-aware comparisons may require decoding. Compare it with the existing path before deciding whether the additional complexity is worthwhile.

## Decisions to make before implementation

- **Filter language:** Identify supported properties and operators, including string comparisons and case sensitivity, numbers, timestamps, nested fields, arrays, nulls and missing properties. Define whether multiple filters use AND or OR semantics.
- **Record validity:** Decide whether to skip, terminate on, or otherwise report malformed JSON, invalid UTF-8, oversized records and unreadable files. HTTP status and ordinary headers generally cannot be changed after streaming starts, so define a reporting strategy for later failures.
- **Parsing and duplicate properties:** Parsing can stop after a filter decision only if malformed content later in the record need not be detected. If full-record validation is required, parse through the end. Define duplicate-property behavior explicitly; do not assume it matches `JsonDocument` automatically.
- **Time filtering:** The current `oldestTimestamp` stops processing at the first entry at or before the cutoff; it is not an exhaustive filter when records are not globally newest-first. Decide whether future filtering should scan remaining entries instead.
- **Response behavior:** Decide how matching, zero matches and errors should be reflected in the streaming contract. Preserve or deliberately revise newline, compression and flush behavior; filtering changes the relationship between input chunks and output writes.
- **Resource limits:** Choose a maximum line size and behavior on overflow. Account for per-request pooled memory, concurrent requests, response buffering and slow clients.

## Validation and measurement

Benchmark the byte-reader and `JsonDocument` variants using representative file sizes, line sizes, property shapes and filter selectivity. Measure throughput, allocations, peak memory, latency to first result, compression impact and concurrent-request behavior. Compare with the existing unfiltered streaming path; use the results to decide whether the simpler document approach is sufficient.

Exercise records split at buffer boundaries, split UTF-8 sequences, escaped property names, nested values, CRLF, per-file BOMs, unterminated final lines, large records, missing or duplicate properties, malformed input, cancellation and slow clients. Verify ordering, exact output framing, compression and both streaming endpoints. No implementation or performance improvement is implied until these behaviors and measurements are verified.
