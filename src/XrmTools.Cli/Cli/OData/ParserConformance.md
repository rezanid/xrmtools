# OData 4.0 ABNF coverage

The Release CLI test runner evaluates the published [OASIS OData 4.0 Errata 03 ABNF corpus](https://docs.oasis-open.org/odata/odata/v4.0/errata03/os/complete/abnf/). The XML contains 577 cases. The runner records one result per case and exercises 526 cases through the editor URL parser and the syntax probe. [Corpus XML](https://docs.oasis-open.org/odata/odata/v4.0/errata03/os/complete/abnf/odata-abnf-testcases.xml)

| Corpus group | Cases | Required result |
| --- | ---: | --- |
| Valid URL syntax | 476 | Clean tree |
| Invalid URL syntax | 42 | Diagnostic |
| Invalid under the fixture schema | 8 | Clean syntax tree followed by a binding diagnostic |
| Outside this URL probe | 51 | Out of scope |

The probe combines the recovered tree, URI and expression checks, and 14 diagnostics produced by standalone grammar adapters. The adapters check cases where the fixture names a particular literal or identifier production, or expects exactly one option. For example, `0` is a valid numeric expression, while the standalone boolean rule rejects it. The Visual Studio editor accepts draft forms such as whitespace around query assignments and raw slashes inside quoted keys. Its syntax diagnostics cover the checks applicable to editor text.

The TSV reports the layer, outcome, and original source offset for each case. The tests enforce all 42 syntax rejections and the 476 clean valid trees. In this run 23 of the 42 syntax diagnostics start at the exact OASIS `FailAt` offset. The offsets use the original input spelling, including percent escapes.

The corpus publishes name constraints. A local CSDL fixture supplies the types and relationships needed for the eight deferred cases, covering incorrect keys, function and action routing, raw-value access, and repeated casts. The probe checks the same binder used by the language server on those eight cases and 13 nearby valid examples. The remaining cases continue to exercise the syntax layer.

## Initial baseline

| Corpus expectation | Clean tree | Parser diagnostic | Partial tree | Outside this URL probe | Total |
| --- | ---: | ---: | ---: | ---: | ---: |
| Valid | 474 | 2 | 0 | 44 | 520 |
| Invalid | 41 | 6 | 3 | 7 | 57 |
| Total | 515 | 8 | 3 | 51 | 577 |

No exercised case crashed or failed the source-span checks. A clean tree means that the parser returned no diagnostic and the probe's AST checks passed. Those checks cover containment of source spans, missing expression nodes, and unmodeled trailing text in typed query values and path arguments. A partial tree fails a structural or entry-point check without producing a parser diagnostic. The checks do not prove that the parser recognized every production in a clean case. None of the six invalid cases diagnosed by the parser matched the exact OASIS `FailAt` offset.

The probe passes full and relative URLs and resource paths directly to the parser. It wraps standalone queries, expressions, URI literals, identifiers, and named arguments in synthetic URLs to reach the corresponding editor nodes. HTTP headers and preferences, request-body primitives, JSON string literals, and the corpus's dummy entry rule are outside this probe. The runner does not apply the corpus's named model constraints.

## Findings from the initial baseline

| Finding | Evidence from the corpus | What would close the gap |
| --- | --- | --- |
| Custom query values can trigger an OData string diagnostic | Valid cases 415 and 418 use an encoded apostrophe in an opaque custom option value. Both produce the same unterminated-literal diagnostic. | Tokenize opaque values in their own context and keep the original spelling. |
| A recovered tree can accept malformed syntax | The parser accepts examples with a malformed URI scheme separator, an empty required query value, malformed identifiers, and invalid literal forms. Some errors it does report appear at a later token or at an opening parenthesis. | Add strict URI and literal checks with targeted diagnostic spans while keeping the editor's recovery behavior. |
| Some restrictions depend on the URL grammar rather than the model | The corpus rejects examples with a path after a terminal system segment, illegal options after `$ref` or `$count`, and `all()` without a lambda. | Validate terminal segments, system-option context, and lambda structure from the tree. |
| Other restrictions require model binding | The corpus distinguishes function imports from bound functions and checks whether particular property or stream types allow a following segment. | Bind paths and operations against a schema. Use the corpus model for OASIS tests and the selected environment's CSDL for editor diagnostics. |

The result is a reproducible URL-parser baseline, with broad coverage of valid request shapes and substantial gaps in rejecting invalid input. Dataverse compatibility requires a separate matrix of documented Web API restrictions and live sandbox tests. OASIS client and service conformance also cover protocol behavior beyond URL syntax. [OData 4.0 protocol conformance](https://docs.oasis-open.org/odata/odata/v4.0/errata03/odata-v4.0-errata03-part1-protocol-complete.pdf#page=67) · [Dataverse Web API query restrictions](https://learn.microsoft.com/power-apps/developer/data-platform/webapi/query-data-web-api)

## Run the corpus

From `src/XrmTools.Cli` with the .NET 11 SDK, run the following in PowerShell.

```powershell
dotnet build Tests/XrmTools.Cli.Tests.csproj -c Release
$corpusPath = Join-Path (Get-Location) 'Tests/obj/odata-v4.0-errata03-abnf-testcases.xml'
Invoke-WebRequest 'https://docs.oasis-open.org/odata/odata/v4.0/errata03/os/complete/abnf/odata-abnf-testcases.xml' -OutFile $corpusPath
$env:XRMTOOLS_ODATA_ABNF_CORPUS = $corpusPath
dotnet Tests/bin/Release/net11.0/XrmTools.Cli.Tests.dll -class '*ODataAbnfCorpusTests'
```

The runner verifies the corpus SHA-256 `B88DE65AD90240EEB5EB8B71FD17A9D3297440E4DE434DFA0456EF77EDCFD1B1` and writes `odata-v4.0-errata03-abnf-testcases.results.tsv` beside the XML. Case numbers are one-based in XML order. With `XRMTOOLS_ODATA_ABNF_CORPUS` unset, the regular test suite skips the probe and needs no download.
