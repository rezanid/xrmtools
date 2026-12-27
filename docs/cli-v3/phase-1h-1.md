# Phase 1H.1: Consumer-independent metadata projections

## Application boundary

`DataverseTableProjection` is an immutable value-equatable reference type.
Its constructor specifies table fields, attribute fields and selected names,
many-to-one fields, one-to-many fields, many-to-many fields, and alternate-key
fields. Five scoped flags enums describe the available fields; relationship
types have independent selections, rather than one blanket expansion switch.
`None` omits an expansion. Relationship endpoint groups are convenience
combinations of individual fields, not additional retrieval modes.

```csharp
var projection = new DataverseTableProjection(
    DataverseTableFields.PrimaryIdAttribute | DataverseTableFields.EntitySetName,
    DataverseAttributeFields.LogicalName | DataverseAttributeFields.AttributeType,
    ["name", "accountid"],
    manyToOneFields: DataverseRelationshipFields.Endpoints,
    keyFields: DataverseKeyFields.LogicalName | DataverseKeyFields.KeyAttributes);
var table = await metadata.GetTableAsync("account", projection);
```

`SelectedColumns`, `Descriptive` and `Full` remain optimized, neutral
conveniences. Callers can express other combinations directly, including
keys without relationships and independently narrow relationship types.
`Descriptive` has the same attribute requirements with or without many-to-many
relationships. SQL's derivation/readability fields belong to
`SqlLanguageServer.MetadataProjection`; FetchXML's narrower definition belongs
to `FetchXmlMetadataBinding.MetadataProjection`. Explorer uses `Full`. The
existing reader adapter composes these definitions; Runtime never examines a
consumer name. OData CSDL, choice, date-behavior and string-length APIs remain
specialized and unchanged.

There is no query framework, new assembly, public CLI change or new metadata
cache. Runtime no longer contains `IsSql`, `IsSqlEditor`, `IsFetchXml`, or
consumer-specific table-cache strings. A new consumer supplies field
requirements; it needs no new Runtime retrieval mode or conditional.

## Equality, requests and results

Projection equality compares the actual field masks and selected-name set.
Names are copied, deduplicated and sorted with ordinal case-insensitive
comparison. Input order, duplicate names, casing, flag-combination order and
factory-versus-constructor construction do not affect equality. Table cache
keys combine the case-insensitive table name with the projection itself.
Hash codes are prepared once; equality still checks all requirements.

Null selected names mean all attributes. Empty names mean no attributes;
unused attribute flags/names normalize to one no-expansion identity. Returned
name lists cannot be modified. Unknown flags and invalid used attribute names
are rejected at construction. Different fields, names, relationship types or
key requirements remain isolated; a cached superset is not substituted for a
different projection. Equivalent concurrent misses still share one operation.

Each nonempty field mask produces an explicit `$select`. Only requested
expansions are emitted. With no table fields, `$select=MetadataId` avoids
Dataverse's implicit full-metadata response. Attribute selections retain
the existing narrow `$filter`. Wire field order is canonical; Explorer's
extended-type field order changes, but its selected fields and byte count do
not. The existing source-generated JSON models and typed results are reused.
Unrequested expansion arrays are excluded from results even if a sender
returns them. Relationships now have one consumer-independent ordering:
kind, then case-insensitive schema name. This retains Explorer/FetchXML
ordering and makes SQL's previously server-ordered relationships deterministic;
SQL planning and editor regression tests retain their behavior.

The projection prepares its immutable query suffix on first use. Concurrent
initialization can build the same text twice, with atomic publication of one
equivalent string. This is reusable request text, not cached metadata, identity
or HTTP state. Preparation happens only on a metadata miss; warm session hits
do not build queries, normalize names, open files, authenticate or send HTTP.
Neutral presets are reused. Empty relationship results avoid sorting and
enumeration allocations.

## Field contract audit

Every individual selectable flag is tested through its exact HTTP selection,
the source-generated wire model and its returned application property. Tests
deliberately supply extra unselected fields; Runtime masks those fields rather
than letting an over-complete response populate a narrower result.

| Flags | Application properties |
| --- | --- |
| Table `LogicalName`, `TableType`, `PrimaryIdAttribute`, `EntitySetName` | Same names |
| Table `DisplayName`, `Description` | Nullable `DisplayLabel`, `DescriptionText` |
| Attribute `LogicalName`, `SchemaName`, `AttributeOf`, `ModifiedOn`, `IsPrimaryId`, `IsPrimaryName`, `IsValidForRead` | Same names |
| Attribute `AttributeType`, `AttributeTypeName` | Separate nullable strings with the same names |
| Attribute `IsCustomAttribute` | Existing nullable `IsCustom` |
| Attribute `DisplayName`, `Description` | Nullable `DisplayLabel`, `DescriptionText` |
| Many-to-one/one-to-many `SchemaName`, `ReferencedEntity`, `ReferencedAttribute`, `ReferencingEntity`, `ReferencingAttribute` | Same names |
| Many-to-one/one-to-many `ReferencedEntityNavigationPropertyName`, `ReferencingEntityNavigationPropertyName` | Existing `ReferencedNavigationProperty`, `ReferencingNavigationProperty` |
| Many-to-many `SchemaName`, `IntersectEntityName`, `Entity1IntersectAttribute`, `Entity2IntersectAttribute` | Same names |
| Many-to-many `Entity1LogicalName`, `Entity2LogicalName` | Existing `ReferencedEntity`, `ReferencingEntity` |
| Many-to-many `Entity1NavigationPropertyName`, `Entity2NavigationPropertyName` | Existing `ReferencedNavigationProperty`, `ReferencingNavigationProperty` |
| Key `LogicalName`, `SchemaName`, `KeyAttributes`, `EntityLogicalName` | Same names |
| Key `DisplayName` | Nullable `DisplayLabel` |

Table `LogicalName` and key `EntityLogicalName` are now present in both the
wire and application records, without inferring either from the requested
table. Attribute type and extended type no longer lose their independent
values when both are selected.

`DisplayName`, `Description` and `ColumnType` retain their existing presentation
behavior so SQL, FetchXML and Explorer need no consumer changes. Callers that
need metadata rather than presentation use the nullable raw properties above.
For example, `ColumnType == "Unknown"` with null `AttributeType` and
`AttributeTypeName` is a fallback, whereas an actual returned `"Unknown"` is
preserved in the corresponding raw type property. The same distinction holds
for a returned `"Column"` label versus the fallback `DisplayName`, and for
an actual empty description (`DescriptionText == ""`) versus absent metadata
(`DescriptionText == null`). False booleans remain false, not missing values.

Raw properties are null when unselected or unavailable; this does not
distinguish a missing JSON property from an explicit JSON null. Callers retain
their projection to distinguish unrequested from requested-but-unavailable
metadata. Label text follows the existing user-localized/fallback-label
selection. Explicitly selected key labels now support the same localized-label
fallback as table and column labels. Existing key projections do not select
labels and retain their logical-name presentation fallback.

No selections or HTTP request counts changed. These additions reuse parsed
strings rather than adding per-field wrappers or copies, but enlarge the
returned records and may add raw fields to serialized application output.
The existing application serializer is covered by a round-trip regression.

## Authentication and lifetime

The public Phase 1H session and its operation-scoped caches remain intact.
Sessions still capture the authentication revision, pin the principal, recover
interrupted mutations on creation, and check revision/cancellation around
sends, parsing and cached-result delivery. No token-provider, revision-store,
environment-notification or editor-publication guard was removed. Projections
contain no environment, credentials, tokens or metadata and can safely be
reused across sessions; results cannot.

Phase 1G's accepted final-check-to-transport-delivery race, external changes
that bypass Xrm Tools revisions, and platform/filesystem limitations remain
as documented in `phase-1g.md`. No delivery synchronization or Phase 2A work
was introduced.

## Deterministic verification

The Release CLI suite after the contract audit passed **1,193 tests**, with one
optional published OData ABNF corpus test skipped: 1,194 total, zero
errors/failures. The audit adds 45 individual-field cases plus omission,
independent-type/localized-label and application-serialization regressions.
The shared .NET Framework `XrmTools.Core` Release build also passed. This includes
the existing cross-process/token-lease, revision/cancellation, stale in-flight
parsing, environment-switching, SQL planning, FetchXML, OData and Explorer
regressions. New tests cover immutable selections, equivalent factory/manual
projections sharing both in-flight and completed work, each field dimension's
cache isolation, independently selected relationship types and keys, empty
selections, invalid flags, and exact field selection.

A field-respecting synthetic sender compares each adapter's query and payload
against the Phase 1H field sets. Each case makes one HTTP request, including a
subsequent cache hit. Request sizes below are decoded relative-URI UTF-8 bytes,
not full HTTP wire sizes; payloads are fixture JSON, not production estimates.

| Projection | Request bytes, before/after | Payload bytes, before/after |
| --- | ---: | ---: |
| SQL planning, all columns and endpoints | 411 | 392 |
| SQL editor | 477 | 649 |
| FetchXML | 604 | 836 |
| Explorer | 977 | 1,291 |
| Explorer, extended type | 1,010 | 1,356 |

Both actual VSIX CLI payloads were restaged and passed `Test-Payload.ps1` for
`win-x64` and `win-arm64`. A full VSIX container remains unverified because of
the pre-existing EnvDTE/template build conflict documented in Phase 1G/1H.
No dependency changes were made. No live Dataverse account or installed VSIX
editor was available.

## Matched performance measurements

The baseline was captured from the uncommitted Phase 1H implementation before
this refactor. Baseline and after runs use the same metadata fixtures,
BenchmarkDotNet 0.15.8, Release in-process short jobs, one launch, three warmups
and six iterations, Windows 11 ARM64, SDK 11.0.101/runtime 11.0.1.
The first requirement-based version increased cold allocations; it was
reworked before the final runs.

| Session operation | Baseline mean | After mean | Baseline allocation | After allocation |
| --- | ---: | ---: | ---: | ---: |
| Construction | 19.41 ns | 20.41 ns | 200 B | 200 B |
| Completed cache hit | 60.09 ns | 50.27 ns | 96 B | 96 B |
| Cold table, reused selected-name projection | 2.818 us | 2.636 us | 8,232 B | 6,808 B |
| Two distinct projection misses | 5.700 us | 4.975 us | 16,144 B | 14,312 B |
| Eight equivalent concurrent misses | 15.989 us | 15.350 us | 14,459 B | 14,246 B |

The last two benchmarks assert two and one HTTP requests respectively.
The cold selected-name row reuses a prepared projection; the distinct and
concurrent cases also include creation/preparation of new projections.

`MetadataReadBenchmarks` includes revision-aware connection/session creation
and JSON processing. The one-column fixture remains 378 bytes at 10, 100 and
500 columns, one request per operation. Explorer fixtures remain 2,548,
23,878 and 118,678 bytes, respectively, also one request each.

| Fixture | Baseline mean | Final/repeated means | Baseline allocation | After allocation |
| --- | ---: | ---: | ---: | ---: |
| One selected column, 100-column source | 3.535 us | 3.365-3.440 us | 8.58 KB | 8.12 KB |
| Explorer, 100 columns | 91.684 us | 85.512-98.337 us | 106.52 KB | 103.07 KB |
| Explorer, 500 columns | 469.544 us | 455.187-494.024 us | 470.39 KB | 466.93 KB |

A mixed-consumer run also produced a noisy 655.684 us 500-column mean with a
401.732 us 99.9% error margin; an isolated repeat measured 455.187 us. Small
10-column/one-column repeats also varied. These short runs do not establish
precise latency ratios or a universal non-regression threshold. Allocation,
field sets, payloads and request-count invariants are reproducible; no new
HTTP, deserialization or warm-cache allocation overhead is introduced.

Representative warm fixtures were also exercised:

- OData nested completion: 195.8 ns/240 B at 100 entities and 197.8 ns/240 B
  at 500; Phase 1H's 100-entity range was 201.8-234.2 ns/240 B.
- FetchXML warm relationship resolution with revisions: 237.4 us for its
  narrow projection, 303.4 us for Explorer, 15.88 KB each, no metadata reload.
- SQL warm catalog completion with revisions: 2.527 ms/276.28 KB for the
  301-item legacy response and 0.428 ms/119.44 KB for the compact response,
  no metadata reload. Single-invocation iteration setup makes these noisy,
  not directly comparable to the 100-item completion fixture.
- The 1,000-completion in-memory fixture with revisions measured SQL p50
  0.212-0.219 ms, p95 0.403-0.445 ms, 87,633-87,788 B/op; FetchXML p50
  0.217-0.220 ms, p95 0.380-0.383 ms, 106,484-106,563 B/op.
- Isolated OData LSP measurement with revisions: p50 0.592 ms, p95 1.283 ms,
  163,057 B/op. Concurrent full-suite runs measured p50 1.091-1.292 ms and
  241,383-241,479 B/op, illustrating contention/tiering sensitivity rather
  than a matched API-level result. Phase 1H recorded p50 0.536 ms, p95
  0.761 ms and 162,971 B/op. Each run made one metadata load including warmup,
  with no additional warm loads.

The neutral projection refactor improves the matched core allocation path;
whole-editor latency remains sensitive to JIT, test concurrency, run order
and shared-machine scheduling. The measurements above are not live-service
or installed-editor guarantees.

The subsequent field-contract correction was measured separately using the
same session benchmark settings and fixtures:

| Operation | Before audit | After audit | Allocation before/after |
| --- | ---: | ---: | ---: |
| Session construction | 21.17 ns | 20.67 ns | 200 / 200 B |
| Completed cache hit | 39.45 ns | 39.06 ns | 96 / 96 B |
| Cold table, reused selected-name projection | 2.900 us | 2.958 us | 6,808 / 6,984 B |
| Two distinct projection misses | 5.822 us | 6.020 us | 14,312 / 14,664 B |
| Eight equivalent concurrent misses | 17.605 us | 18.482 us | 14,248 / 14,171 B |

Warm allocations and HTTP counts are unchanged. The two-column cold fixture
adds 176 B per operation for the richer records/wire model and field-selection
state; no extra HTTP or deserialization pass was added. The concurrent timing
has a 6.203 us 99.9% error margin and is not a precise regression estimate.
These small cold-path costs are explicit rather than claiming that added
application fields are free. Reports are under
`src\XrmTools.Cli\out\phase1h1-contract-*`.

## Reproduction

```powershell
dotnet build src\XrmTools.Cli\Tests\XrmTools.Cli.Tests.csproj -c Release
dotnet run --project src\XrmTools.Cli\Tests\XrmTools.Cli.Tests.csproj -c Release --no-build --no-restore
dotnet run --project src\XrmTools.Cli\Benchmarks\XrmTools.Cli.Benchmarks.csproj -c Release -- --filter '*MetadataSessionOverheadBenchmarks*' '*MetadataReadBenchmarks*' --job short --inProcess --warmupCount 3 --iterationCount 6 --launchCount 1
$env:XRMTOOLS_MEASURE_LSP = '1'
$env:XRMTOOLS_MEASURE_LSP_REVISIONS = '1'
dotnet run --project src\XrmTools.Cli\Tests\XrmTools.Cli.Tests.csproj -c Release --no-build --no-restore -- -method '*MeasureLspSerialization'
```

Raw reports and logs are under ignored `src\XrmTools.Cli\out\phase1h1-*`.
Existing uncommitted Phase 1H changes were preserved; all changes remain
uncommitted on `feature/cli-v3`.
