# Phase 2B.2: CLI output and errors

## Public behavior

The Phase 2B.1 command definitions declare each action's supported formats. Parsing, `--help -f json` and `--schema` use those declarations; discovery remains offline. Environment commands emit text or tables and typed JSON results. SQL and FetchXML execution support tables, JSON, NDJSON, CSV and Markdown. SQL translation emits native FetchXML or JSON containing `fetchXml`. Private backend and language-server commands do not inherit public output options or framing.

Explicit `--format/-f` takes precedence over `--output/-o` extension inference. Recognized extensions are `.json`, `.ndjson`/`.jsonl`, `.csv`, `.md`/`.markdown`, `.xml`/`.fetchxml` and `.txt`, subject to each action's formats. Unknown or unsupported extensions require an explicit format. Without a file, terminals default to the action's human format and redirected stdout defaults to JSON. `--include-meta` selects JSON when no explicit format or file extension applies; it rejects non-JSON formats. Direct JSON is an object or array. Its optional `{data, meta}` envelope adds elapsed milliseconds, row count and environment when applicable. These resolve the extension and metadata questions for the implemented formats, not for future commands and formats.

Results go to stdout or the requested file, not both. Progress and diagnostics remain on stderr. With JSON or NDJSON selected, the final failure diagnostic is a structured JSON line on stderr; earlier sign-in guidance may be human-readable. Errors use the Phase 2A exit values: `1` operational or unexpected, `2` syntax or usage, `3` authentication, `4` authorization, `5` not found, `6` validation, `7` remote service, `8` network or timeout, `9` assertion, `10` conflict and `130` user cancellation. Errors omit raw remote bodies, credentials, and arbitrary exception messages; where available they include source coordinates, HTTP status, a recognized Dataverse code, or a GUID correlation ID.

## Streaming and failure behavior

Formatting and destination handling live in the CLI. Typed status records use source-generated JSON; query formatters consume shared FetchXML page traversal and write existing JSON row tokens directly. JSON delays opening the result until the first row or a successful empty completion, and flushes the first nonempty page. Envelope metadata follows the streamed array and is only written after retrieval and assertions succeed. SQL tabular formats can emit rows immediately because the projection supplies the columns. FetchXML tabular formats spool only display cells to a delete-on-close file to discover columns that may first occur on a later page. Memory is bounded by a page and column state, not total rows; the spool requires disk space proportional to the display data and delays the header until the columns are known.

On a late failure, stdout cannot be rolled back: a JSON document may be incomplete, an NDJSON consumer may have received complete earlier rows, and tabular output may be partial. Consumers must check the exit status even if their parser accepted the output. File exports write to a sibling temporary file and move or replace it only on success, preserving an existing destination on ordinary errors or cancellation. A closed stdout pipe fails with `output.broken_pipe` and exit `1` when the error stream is still available. Native closed-pipe behavior was exercised on Windows; Unix was not exercised.

## Release performance

Measured with .NET SDK 11.0.101 and runtime 11.0.1 on Windows ARM64. The export worker compares the retained Phase 2B.1 FetchXML formatter with the CLI formatter in the same Release build. Both used identical synthetic pages of up to 500 rows. Each result is the median of three independent workers per variant, with alternating order, four warmups per worker and tiered compilation disabled. Allocations include fixture generation; peak is process working set including warmup. First output is the first write to a counting sink, not time to pipe visibility. CSV output lengths match; the new JSON is compact, so lengths differ. Neither workload includes network latency.

| Format / rows | Elapsed ms, old -> new | Rows/s, old -> new | Allocated bytes, old -> new | Peak MB, old -> new | First write ms, old -> new |
| --- | ---: | ---: | ---: | ---: | ---: |
| JSON / 100 | 0.20 -> 0.18 | 491,400 -> 553,710 | 186,912 -> 186,968 | 38.32 -> 38.69 | 0.011 -> 0.145 |
| JSON / 100,000 | 121.06 -> 115.59 | 826,009 -> 865,104 | 164,453,656 -> 164,453,552 | 45.22 -> 45.61 | 0.009 -> 0.338 |
| CSV / 100 | 1.12 -> 1.25 | 89,381 -> 79,777 | 1,339,400 -> 330,216 | 42.27 -> 39.39 | 0.629 -> 1.129 |
| CSV / 100,000 | 445.18 -> 178.04 | 224,628 -> 561,666 | 924,028,152 -> 244,496,952 | 46.91 -> 45.26 | 244.0 -> 141.2 |

Large CSV throughput improved about 2.5x with 74% fewer allocated bytes. Large JSON throughput improved about 5% with effectively unchanged allocations. The old JSON first write was only an opening bracket; the new formatter waits for actual data to avoid contaminating stdout on early failures. Small CSV saves allocations but was slightly slower in this fixture.

Cold measurements launched fresh Release apphosts from `7d19289` and the final implementation, with default tiering, redirected streams, three discarded launches per case and 25 samples per batch. Batch order was old/new/new/old. Another counterbalanced run using the earlier startup probe corroborated the timings outside the noisy help batch. Synchronous discovery writes and flushes removed the initial repeatable 10-14 ms penalty from the asynchronous discovery path.

| Case | Old batch median / p95 (ms) | New batch median / p95 (ms) |
| --- | --- | --- |
| `--version` | 53.4 / 64.0; 52.9 / 55.7 | 53.5 / 59.9; 54.2 / 62.5 |
| `--help` | 55.0 / 59.1; 57.1 / 86.2 | 57.1 / 65.0; 78.6 / 94.8 |
| `sql run --schema` | 58.8 / 88.1; 56.9 / 58.6 | 58.6 / 61.4; 58.4 / 60.3 |

The second startup probe measured help medians of 53.5-54.1 ms before and 54.0-54.5 ms after. Typical startup remains close to baseline, but the isolated slow apphost help batch makes the measurement unsuitable for a tight latency guarantee.

To reproduce, build `src\XrmTools.Cli\Benchmarks` in Release. Use `--output-worker <before|after> <json|csv> <100|100000>` in independent processes with `DOTNET_TieredCompilation=0`; use `--output-startup <path-to-xrmtools.exe> <command ...>` with default tiering for cold apphost measurements.

## Verification and remaining work

The Release CLI suite passed 1,222 of 1,223 tests, with one optional OData ABNF corpus test skipped. Coverage includes output selection, escaping, Unicode, null and empty results, schemas and envelopes, redacted errors and exit values, stderr separation, late streaming failures, existing destination preservation, and a real Windows broken pipe. The suite also exercised private backend and LSP process smoke tests. The packed local .NET tool and both staged VSIX payloads (`win-x64`, `win-arm64`) passed offline smoke tests with their respective runtimes. The full VSIX container build and live Dataverse sign-in were not exercised in this phase.

Environment management redesign, repository binding, public metadata commands and broader query changes are deferred. Existing paging and limits are unchanged; continuation token scope and resumability remain open. FetchXML tabular exports still cannot provide an early complete header without a known projection. No new format or metadata conventions are implied for unimplemented commands.
