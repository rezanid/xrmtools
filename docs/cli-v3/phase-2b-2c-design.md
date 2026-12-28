# Phase 2B.2C — Equipment Rental reference application and deterministic fixtures (design)

Status: **approved with adjustments; milestone 1 (offline data generation), milestone 3 (schema and solution lifecycle) and milestone 4A (Minimal provisioning and lifecycle) implemented.** No production code was changed. The sandbox holds the `EquipmentRental` solution and the Minimal dataset; Demo, Standard and Large have not been provisioned.

Adjustments made at approval:

- D1–D10 are approved, as amended below.
- The C# generator is replaced by a deterministic, streaming **PowerShell** generator. There is no additional .NET project.
- PSDataverse stays the provisioning tool. Its streaming bulk operations and retry are being improved in its own repository; this sample does not duplicate that infrastructure.
- The minimum PSDataverse version is deferred until those improvements ship.
- Ownership collisions are detected before any row is overwritten or deleted; see [Ownership and collision detection](#ownership-and-collision-detection).
- Dataset transitions, including from a larger dataset to a smaller one, are defined; see [Dataset transitions](#dataset-transitions).
- A Power Fx formula column joins the [future coverage roadmap](#future-coverage-roadmap).

Milestone 1 results are in [Milestone 1: offline generation](#milestone-1-offline-generation). Milestone 3 results are in [Milestone 3: schema and solution lifecycle](#milestone-3-schema-and-solution-lifecycle).

## Summary

This document proposes a small, self-contained **Equipment Rental** Dataverse application under `samples/EquipmentRental`. Its roles:

- The deterministic data source for live integration and performance tests.
- The running example for documentation and demos.
- The future target for code generation, plugin, Custom API and MCP work.

Its parts:

- **Schema.** Two standard tables (account and contact) and six custom tables, with column types, relationship kinds, keys, choices and calculated values chosen to exercise Xrm Tools. It ships as source-controlled unpacked solution XML, built offline with `dotnet build` and deployed through the Web API by a script that verifies the target first.
- **Data.** Datasets are produced by a deterministic, streaming PowerShell generator, plus hand-curated core records that carry the edge cases. Each dataset has a committed manifest: counts, aggregates and checksums.
- **Provisioning.** PowerShell scripts stream the generated rows through PSDataverse as idempotent upserts in dependency order, with deterministic IDs. Batching, parallelism and retry belong to PSDataverse. Re-running the scripts is the recovery mechanism.
- **Testing.** The existing read-only live suite gains opt-in fixture tests that verify an environment *stamp* and assert against the committed manifests. Provisioning never runs inside a test process.

Several findings change the approach you suggested; see [Challenges to the brief](#challenges-to-the-brief). Ten decisions need your approval; see [Decisions requiring approval](#decisions-requiring-approval).

## Investigation

### Sandbox (read-only)

Inspected with the Phase 2B.2B safeguards: an isolated temporary `XRMTOOLS_HOME`, inherited `XRMTOOLS_*` variables removed, credentials loaded only from user scope, and the organization ID verified before every query. All requests were GET; one additional connection through PSDataverse also verified the organization first.

| Fact | Value | Design consequence |
| --- | --- | --- |
| Solution `XrmToolsIntegration` | Unmanaged, 1.0.0.0, created 2026-12-27, **no components** | Nothing to migrate; free to decide where the schema lives |
| Publisher | `XrmTools`, prefix `xrmt`, choice-value prefix **12881** | Option values start at 128,810,000 |
| Other publisher | `XrmToolsTests`, prefix `xt`, solution `DataverseSolution` 1.0.0.0 | Existing test assets share the environment; fixture scripts must not touch them |
| Base language / currency | 1033 / **EUR** (only currency) | Money columns use the organization base currency, resolved at run time and never hard-coded |
| Auditing | Disabled | Provisioning volume does not create audit storage |
| Existing business data | 0 accounts, **2 contacts** | Tests must never assume "all contacts are fixture contacts" |
| Bulk messages | Create/Update/UpsertMultiple supported on `account` and `contact` (via PSDataverse `Test-DataverseBulkOperationSupport`) | Bulk transport can be used for standard tables as well |
| Business units | One | Ownership is not a fixture dimension |

Two Xrm Tools limitations surfaced while querying; both are noted for later phases and not addressed here:

1. **`sql run` rejects projecting `EntityName`-typed columns** (for example `sdkmessagefilter.primaryobjecttypecode`) with `query.invalid_sql`.
2. **Dataverse HTTP 400 errors from `fetchxml run` lose Dataverse's message.** The structured error says only "Dataverse rejected the request." with a correlation ID, which made the failing query hard to diagnose.

### PSDataverse (source, docs and installed module)

Reviewed sources:

- The source repository at `C:\Users\reza\source\repos\rezanid\PSDataverse` (branch `codex/update-actions-node24`, version 2.0.0-rc2).
- Its command reference.
- The write-transport guide and benchmarks.
- The installed module: 2.0.0-**rc1**, PowerShell 7.6+ required; this machine runs 7.7.1.

| Capability | Actual behavior (source) | Consequence for provisioning |
| --- | --- | --- |
| Authentication | `Connect-Dataverse` supports client secret (`SecureString`), certificate, token provider, interactive, device code; named connections with `-NoDefault` | Use an explicit named connection; never rely on the default connection |
| Streaming requests | `Invoke-DataverseRequest` (alias `Send-DataverseOperation`) accepts pipeline input and schedules it through a **bounded channel (capacity 2 × DOP)**; completion-ordered output by default | **Bounded memory is achievable** when the script streams operations into this cmdlet |
| Concurrency | Default ceiling 20; honors the `x-ms-dop-hint` header | Start at the guide's recommendations and let the server lower DOP |
| `$batch` | `-BatchSize N` groups operations into **one transactional change set per envelope**; envelopes run concurrently | Suitable for mixed or ordered groups; one failure rolls back the envelope |
| Bulk messages | `Invoke-Dataverse{Create,Update,Upsert}Multiple -Rows <Object[]>` checks capability (cached), adds `@odata.type`, splits into chunks of 1–1,000 and runs the chunks concurrently | **Materializes the whole row set and builds every chunk before sending.** Not bounded for 250,000 rows; build chunks in the script instead (below) |
| Failure context | A failed bulk chunk yields `DVERR-1020` with the chunk number, one-based row range and content ID, without row contents | Lets a failed chunk be retried at smaller size or row by row |
| Retries | GET/HEAD/OPTIONS use Polly (5 retries). **Writes use a no-op policy; a 429 on a write batch throws `ThrottlingExceededException`, which is surfaced and not re-queued** | Provisioning must retry failed chunks itself. This is safe **only because every operation is idempotent** (deterministic-ID upserts) |
| `Clear-DataverseTable` | Submits `BulkDelete` for **every row** of a table and **has no `-Connection` parameter** (uses the default connection) | **Unsafe for fixture cleanup.** Never use it here |
| Measured throughput | September 2026 benchmark, small rows: best create about 165 ops/s (five concurrent 20-operation `$batch` envelopes), best update about 132 ops/s (two concurrent 50-row UpdateMultiple), individual delete about 33 ops/s | Basis for the estimates below; must be re-measured on this sandbox |

Suggested upstream PSDataverse improvements. None blocks this design.

1. Accept rows from the pipeline in the bulk cmdlets and chunk them on the fly.
2. Add an opt-in retry for writes that are known to be idempotent, honoring `Retry-After`.
3. Add `-Connection`/`-ConnectionName` and a query filter to `Clear-DataverseTable`.

### Repository

- `src/Testbed` already contains a `.cdsproj` built on `AlbanianXrm.CDSProj.Sdk`, plus classic and SDK-style plugin projects used for manual VSIX testing.
  - The sample is a different artifact: a reproducible reference application with data. Testbed should stay as is for now; consolidation is a later decision.
- There is no root `Directory.Build.props`. `src/Directory.Build.props` and `src/XrmTools.Cli/global.json` apply only beneath `src`, so `samples/` is naturally isolated from production builds.
- PAC CLI 2.14.1 is installed as a global .NET tool.
- Phase 2A defines repository binding through a committed `xrmtools.json` containing an environment URL. That conflicts with "never commit environment-specific configuration" for a public sample; see decision D7.

## Data model

Design goals:

- Realistic enough that the domain explains itself in tutorials.
- Small enough to learn in five minutes.
- Every interesting Dataverse feature appears exactly where a real application would put it.

```mermaid
erDiagram
    ACCOUNT ||--o{ CONTACT : "parentcustomerid"
    CONTACT |o--o| ACCOUNT : "primarycontactid (cycle)"
    XRMT_EQUIPMENTCATEGORY |o--o{ XRMT_EQUIPMENTCATEGORY : "parent (self, hierarchy)"
    XRMT_EQUIPMENTCATEGORY ||--o{ XRMT_EQUIPMENT : "category (restrict)"
    XRMT_LOCATION |o--o{ XRMT_EQUIPMENT : "home location (remove link)"
    XRMT_EQUIPMENT }o--o{ XRMT_TAG : "N:N xrmt_equipment_tag"
    ACCOUNT |o--o{ XRMT_RENTAL : "customer (polymorphic)"
    CONTACT |o--o{ XRMT_RENTAL : "customer (polymorphic)"
    CONTACT |o--o{ XRMT_RENTAL : "site contact"
    XRMT_LOCATION ||--o{ XRMT_RENTAL : "pickup location"
    XRMT_LOCATION |o--o{ XRMT_RENTAL : "return location"
    XRMT_RENTAL ||--o{ XRMT_RENTALLINE : "lines (parental, cascade)"
    XRMT_EQUIPMENT ||--o{ XRMT_RENTALLINE : "equipment (restrict)"

    XRMT_EQUIPMENTCATEGORY {
        guid xrmt_equipmentcategoryid PK
        string xrmt_name
        string xrmt_code AK
        lookup xrmt_parentcategoryid
        money xrmt_defaultdailyrate
    }
    XRMT_LOCATION {
        guid xrmt_locationid PK
        string xrmt_name
        string xrmt_code AK
        choice xrmt_locationtype
        int xrmt_timezonecode
        decimal xrmt_latitude
        decimal xrmt_longitude
    }
    XRMT_EQUIPMENT {
        guid xrmt_equipmentid PK
        string xrmt_name
        string xrmt_assettag AK
        lookup xrmt_categoryid
        lookup xrmt_homelocationid
        choice xrmt_condition "global"
        multichoice xrmt_requirements
        dateonly xrmt_purchasedate
        datetime xrmt_nextserviceon "tz-independent"
        money xrmt_dailyrate
        decimal xrmt_weightkg
        int xrmt_meterhours
    }
    XRMT_TAG {
        guid xrmt_tagid PK
        string xrmt_name AK
        string xrmt_color
    }
    XRMT_RENTAL {
        guid xrmt_rentalid PK
        string xrmt_rentalnumber AK
        customer xrmt_customerid
        lookup xrmt_sitecontactid
        lookup xrmt_pickuplocationid
        lookup xrmt_returnlocationid
        datetime xrmt_pickupon "user-local"
        datetime xrmt_dueon "user-local"
        datetime xrmt_returnedon "nullable"
        choice xrmt_channel
        money xrmt_totalamount
        bool xrmt_depositpaid
    }
    XRMT_RENTALLINE {
        guid xrmt_rentallineid PK
        lookup xrmt_rentalid AK
        int xrmt_linenumber AK
        lookup xrmt_equipmentid
        int xrmt_quantity
        money xrmt_dailyrate
        int xrmt_days "calculated"
        money xrmt_linetotal "calculated"
        choice xrmt_returncondition "global"
    }
```

### Tables

| Table (logical / entity set) | Ownership | Primary name | Purpose and deliberate features |
| --- | --- | --- | --- |
| `account` / `accounts` (standard) | User | `name` | Business customers. Gains two custom columns: `xrmt_customertier` (local choice) and `xrmt_region` (text). This exercises standard-table extension in code generation. Uses standard `parentcustomerid`/`primarycontactid`. |
| `contact` / `contacts` (standard) | User | `fullname` | Individual customers and site contacts. No custom columns. |
| `xrmt_equipmentcategory` / `xrmt_equipmentcategories` | Organization | `xrmt_name` | Three-level hierarchy through a self-referencing lookup (hierarchy enabled). Organization-owned reference data. |
| `xrmt_location` / `xrmt_locations` | Organization | `xrmt_name` | Depots and partner yards. Timezone-format whole number, decimal coordinates. |
| `xrmt_equipment` / `xrmt_equipments` | User | `xrmt_name` | The rentable asset. Its display name "Equipment" **collides with the standard `equipment` (Facility/Equipment) table**: a deliberate disambiguation case for search and completion. |
| `xrmt_tag` / `xrmt_tags` | Organization | `xrmt_name` | Free-form labels via a native N:N. |
| `xrmt_rental` / `xrmt_rentals` | User | `xrmt_rentalnumber` | Rental agreement. Polymorphic customer, two lookups to the same table, custom status reasons. |
| `xrmt_rentalline` / `xrmt_rentallines` | User (assign/share cascade from rental) | `xrmt_name` | One equipment item on a rental. Composite alternate key that includes a lookup; calculated columns. |

### Columns

Required-level legend: **R** required, *Rec* recommended, blank optional. Every table also has the system columns: primary ID, `createdon`, `modifiedon`, owner, `statecode`/`statuscode` and `overriddencreatedon`.

#### `xrmt_equipmentcategory`

| Column | Type | Req | Notes |
| --- | --- | --- | --- |
| `xrmt_name` | Text (100) | R | Primary name; not unique (two "Drills" under different parents) |
| `xrmt_code` | Text (20) | R | **Alternate key** `xrmt_code_key` (e.g. `CAT-EXC-MINI`) |
| `xrmt_parentcategoryid` | Lookup → self | | Hierarchical relationship; root categories are null |
| `xrmt_defaultdailyrate` | Currency | | Null on some categories |
| `xrmt_description` | Multiline (4,000) | | Long text and line breaks in core data |

#### `xrmt_location`

| Column | Type | Req | Notes |
| --- | --- | --- | --- |
| `xrmt_name` | Text (100) | R | Includes non-Latin names in core data (e.g. `東京デポ`, `مستودع دبي`) |
| `xrmt_code` | Text (10) | R | **Alternate key** `xrmt_code_key` |
| `xrmt_locationtype` | Choice (local) | R | Depot, Warehouse, Partner yard; **non-contiguous values** (…000, …001, …005) |
| `xrmt_timezonecode` | Whole number, format *Time zone* | | Format-specific metadata |
| `xrmt_latitude`, `xrmt_longitude` | Decimal (precision 6) | | Negative values; exact decimal round trip |
| `xrmt_capacity` | Whole number | | 0 allowed |
| `xrmt_email` | Text, format *Email* | | Text formats in metadata |
| `xrmt_website` | Text, format *URL* | | Same |

#### `xrmt_equipment`

| Column | Type | Req | Notes |
| --- | --- | --- | --- |
| `xrmt_name` | Text (200) | R | Includes quotes, commas, `<`/`&`, emoji, combining characters, max length, SQL keywords (`Select`, `Order`) |
| `xrmt_assettag` | Text (20) | R | **Alternate key** `xrmt_assettag_key`; includes `O'Brien-01` (OData key escaping) |
| `xrmt_serialnumber` | Text (50) | | Nullable; duplicates allowed |
| `xrmt_categoryid` | Lookup → category | R | Restrict delete |
| `xrmt_homelocationid` | Lookup → location | | Remove link on delete; null for some rows |
| `xrmt_condition` | Choice (**global** `xrmt_conditiongrade`) | R | New, Excellent, Good, Fair, Damaged |
| `xrmt_requirements` | **Multi-select** choice (local) | | Operator licence, Outdoor only, Requires power, Heavy transport; 0, 1 and all selected |
| `xrmt_purchasedate` | Date only (*DateOnly* behavior) | | Includes 2028-02-29 |
| `xrmt_nextserviceon` | Date and time (*TimeZoneIndependent*) | | Third date behavior |
| `xrmt_purchaseprice` | Currency | | Includes 0 and large values (precision limits) |
| `xrmt_dailyrate` | Currency | R | |
| `xrmt_weightkg` | Decimal (precision 2) | | |
| `xrmt_meterhours` | Whole number | | |
| `xrmt_isserialized` | Yes/No | | Default No |
| `statuscode` | Status reason | | Active: Available, On rent, In maintenance; Inactive: Retired |

#### `xrmt_tag`

| Column | Type | Req | Notes |
| --- | --- | --- | --- |
| `xrmt_name` | Text (50) | R | **Alternate key**. String keys are case-insensitive in Dataverse, so `Hydraulic` and `hydraulic` would collide; a generator test rejects case-only duplicates |
| `xrmt_color` | Text (7) | | `#RRGGBB`; nullable |

#### `xrmt_rental`

| Column | Type | Req | Notes |
| --- | --- | --- | --- |
| `xrmt_rentalnumber` | Text (20) | R | Primary name and **alternate key**; supplied by the generator (`R-000001`), **not autonumber** (autonumber values are server-assigned and non-deterministic) |
| `xrmt_customerid` | **Customer** (account or contact) | R | Polymorphic lookup; both targets in core data |
| `xrmt_sitecontactid` | Lookup → contact | | A second relationship to contact |
| `xrmt_pickuplocationid` | Lookup → location | R | Two relationships to the same table |
| `xrmt_returnlocationid` | Lookup → location | | Same, nullable |
| `xrmt_pickupon`, `xrmt_dueon` | Date and time (*UserLocal*) | R | Includes DST transitions and year boundaries |
| `xrmt_returnedon` | Date and time (*UserLocal*) | | Null while on rent |
| `xrmt_channel` | Choice (local) | | Web, Phone, Walk-in, Partner |
| `xrmt_totalamount` | Currency | | **Stored** by the generator as the sum of line totals (see Calculated values) |
| `xrmt_depositpaid` | Yes/No | | |
| `xrmt_notes` | Multiline (10,000) | | Null, empty-equivalent and long values |
| `statuscode` | Status reason | | Active: Draft, Reserved, On rent; Inactive: Returned, Cancelled |

#### `xrmt_rentalline`

| Column | Type | Req | Notes |
| --- | --- | --- | --- |
| `xrmt_name` | Text (100) | R | `"{rental number}/{line}"` |
| `xrmt_rentalid` | Lookup → rental | R | **Parental** relationship (cascade delete/assign/share) |
| `xrmt_linenumber` | Whole number | R | With `xrmt_rentalid` forms the **composite alternate key** `xrmt_rental_line_key` (a key containing a lookup) |
| `xrmt_equipmentid` | Lookup → equipment | R | Restrict delete: equipment with history cannot be deleted |
| `xrmt_quantity` | Whole number | R | 1 for serialized items |
| `xrmt_dailyrate` | Currency | R | Price at booking (may differ from equipment rate) |
| `xrmt_days` | Whole number, **calculated** | | `DIFFINDAYS(xrmt_rentalid.xrmt_pickupon, xrmt_rentalid.xrmt_dueon)` (calculated from a parent column) |
| `xrmt_linetotal` | Currency, **calculated** | | `xrmt_quantity * xrmt_dailyrate * xrmt_days` |
| `xrmt_returncondition` | Choice (**global** `xrmt_conditiongrade`) | | The reason the condition choice is global |

### Choices

| Choice | Scope | Values (prefix 12881) |
| --- | --- | --- |
| `xrmt_conditiongrade` | Global (equipment, rental line) | 128810000 New, …001 Excellent, …002 Good, …003 Fair, …009 Damaged (gap) |
| `xrmt_locationtype` | Local | 128810000 Depot, …001 Warehouse, …005 Partner yard |
| `xrmt_requirements` | Local, multi-select | 128810000–128810003 |
| `xrmt_channel` | Local | 128810000–128810003 |
| `account.xrmt_customertier` | Local | Bronze, Silver, Gold |
| Status reasons | Per table | As listed above |

### Relationships and cascades

| Relationship | Type | Cascade |
| --- | --- | --- |
| `xrmt_equipmentcategory_parent` | 1:N self, hierarchical | Remove link |
| `xrmt_equipmentcategory_equipment` | 1:N | **Restrict** delete |
| `xrmt_location_equipment_home` | 1:N | Remove link |
| `xrmt_location_rental_pickup`, `xrmt_location_rental_return` | Two 1:N to the same table | Restrict / Remove link |
| `xrmt_account_rental_customer`, `xrmt_contact_rental_customer` | Customer (two relationships behind one lookup) | Restrict |
| `xrmt_contact_rental_sitecontact` | 1:N | Remove link |
| `xrmt_rental_rentalline` | 1:N | **Parental** |
| `xrmt_equipment_rentalline` | 1:N | Restrict |
| `xrmt_equipment_tag` | Native N:N (intersect `xrmt_equipment_tag`) | — |
| `contact_customer_accounts`, `account_primary_contact` (standard) | Existing | Existing; creates a **reference cycle** the provisioner must break |

### Calculated values

| Column | Mechanism | Reason |
| --- | --- | --- |
| `xrmt_rentalline.xrmt_days`, `xrmt_linetotal` | Classic **calculated** columns | Computed on read, so deterministic for given inputs. Exercise calculated metadata (`SourceType`, `FormulaDefinition`) in code generation and queries. |
| `xrmt_rental.xrmt_totalamount` | **Stored** value written by the generator | A rollup column would be recalculated by an asynchronous system job (every 12 hours by default) and is non-deterministic at test time. A stored total lets tests check `SUM(lines) = total` consistently. |

Rollup columns stay out. A Power Fx formula column is on the [future coverage roadmap](#future-coverage-roadmap) (D9). Image and file columns are deferred: they need separate upload requests, consume file capacity and are not needed by current Xrm Tools features.

### Intentional edge cases (core data)

These are hand-authored in `data/core/*.json`, present in **every** dataset, and the only records whose individual values tests may assert.

| Area | Cases |
| --- | --- |
| Text | Unicode in BMP and beyond (emoji), combining characters, Arabic (RTL), Japanese, maximum column length, leading or trailing spaces, embedded newline, quotes, commas, `<`, `&`, `;`, SQL keywords as values, `%` and `_` (LIKE wildcards), apostrophes in alternate keys |
| Nulls | Every optional column null in at least one row; a rental with zero lines; a location with no equipment; equipment never rented; a category without children |
| Numbers | 0, negative coordinates, maximum-precision decimals, large money values |
| Dates | Leap day, year boundary, DST transitions (Europe and US), all three date behaviors, null `returnedon` |
| Choices | Non-contiguous values, multi-select with none, one and all values, inactive state with each status reason |
| Relationships | Polymorphic customer (account and contact), two lookups to the same location, the account↔primary-contact cycle, a three-level category hierarchy, N:N with zero, one and many tags |
| Naming | Display names that collide with standard tables; duplicate names with distinct keys |

## Datasets

**Core** is curated; **generated** volume is added on top by a seeded generator.

| Dataset | Rentals | Lines | Equipment | Accounts / contacts | Locations / categories / tags | Total rows | Purpose |
| --- | ---: | ---: | ---: | ---: | --- | ---: | --- |
| Minimal | 25 (12 core + 13 generated) | 53 | 20 | 5 / 8 | 4 / 8 / 6 | 152 | Every PR-level live test; all edge cases; seconds to provision |
| Demo | 250 | 623 | 150 | 40 / 100 | 8 / 15 / 12 | 1,418 | Tutorials, screenshots, demos |
| Standard | 10,000 | 24,913 | 1,500 | 500 / 1,500 | 25 / 30 / 20 | 40,785 | Paging past 5,000, streaming exports, realistic performance; **stays below the 50,000 FetchXML aggregate limit** |
| Large | 100,000 | 249,778 | 8,000 | 4,000 / 12,000 | 50 / 40 / 30 | 386,006 | Scale, bounded memory, throughput; **deliberately exceeds the 50,000 aggregate limit** so the CLI's behavior there is tested |

Row and line counts are the actual generated values; totals include the equipment–tag associations. Minimal holds the 12 core rentals plus 13 generated ones, because one core rental per edge case was clearer than stretching 25 hand-written rentals.

Datasets are **nested by identity, not by value**:

- Generated record `i` has the same ID in every dataset that contains it.
- Rental draws that do not depend on pool size come first in each record's random stream: line count, pickup, duration and status. The rental number, dates, status and line count (so line IDs) are therefore identical across datasets.
- Values drawn from reference pools differ between datasets: customer, locations, equipment, rates (so totals) and equipment–tag pairs. Pool sizes differ, and pools sized independently of the dataset would make small datasets unrealistic.
- Switching dataset is therefore a *transition*: upsert the target set, then remove rows the target does not contain (see [Dataset transitions](#dataset-transitions)).
- Value-level assertions use only core records. Volume tests assert manifest aggregates.

Rough provisioning estimates use the measured PSDataverse throughput of about 130–165 ops/s. They must be re-measured on this sandbox, whose round trip is about 190 ms from this workstation.

| Dataset | Estimate |
| --- | --- |
| Minimal | Seconds |
| Demo | Under 30 s |
| Standard | About 4–5 min |
| Large | About 40–50 min to create |

Deleting Large row by row would take hours at about 33 ops/s, which shapes the cleanup design below.

## Determinism

| Concern | Rule |
| --- | --- |
| Record IDs | **UUIDv5** (RFC 9562, SHA-1 name-based) in a fixed Equipment Rental namespace, from `"{table}:{natural key}"` (for example `xrmt_rental:R-000123`). The same ID in every environment and run, and computable by tests. |
| Random values | A counter-mode generator: SHA-256 over `"<seed>\n<table>:<index>\n"` followed by a little-endian 32-bit counter, consumed as little-endian 32-bit words. Every record has its own stream and is independently reproducible. **Not `System.Random`**, whose seeded sequence is not guaranteed across .NET versions. Modulo reduction has a bias below 10⁻⁶ for the pool sizes used, which is irrelevant for fixtures. |
| Text pools | Curated word lists embedded in the generator module; multilingual and versioned with it. |
| Culture and encoding | All formatting uses the invariant culture; files are UTF-8 without BOM with LF line endings. A test regenerates under `de-DE` and requires byte-identical output. |
| Day counts | A generated due time is the pickup time plus whole days, so the calendar-day difference is the same in every time zone. Times fall between 10:00 and 12:00 UTC, which keeps the local date equal to the UTC date from UTC−10 to UTC+12 for readability. Line total = quantity × daily rate × days. |
| Dates | Absolute dates relative to a fixed anchor (2026-01-01T00:00:00Z), always written in UTC. Relative-date operators (`last-x-days`, …) are tested by **equivalence**: the relative query must equal an explicit range computed at test time. They are not tested against stored expectations. |
| `createdon` | Set through `overriddencreatedon` on create, which makes it deterministic and queryable. `modifiedon`, owner and version numbers are never asserted. |
| Currency | The organization base currency, discovered at provision time; amounts are currency-independent. |
| State | `statecode`/`statuscode` are set in the create payload where Dataverse allows it. Otherwise a follow-up state pass runs (verified in a spike; see implementation step 3). |
| Ordering | Tests always order by natural key (`xrmt_rentalnumber`, `xrmt_assettag`, …). |
| Oracle | For each dataset the generator emits a **manifest**: per-table counts, per-status counts, sums (exact decimals), min/max dates, distinct-reference counts and a SHA-256 over canonical NDJSON per table. Manifests are small and committed. A generator test fails if a regenerated manifest differs, so any data change is an explicit, reviewed diff. |

Fixture membership:

- **Custom tables:** belong entirely to the sample.
- **account and contact:** identified by deterministic IDs. They are also discoverable by `accountnumber` prefix `ER-` and contact `emailaddress1` at `@equipmentrental.example` (an RFC 2606 reserved domain, so no real addresses), letting read-only tests filter fixture rows from the sandbox's existing contacts.

## Repository layout

```text
samples/EquipmentRental/
  README.md                         Domain, setup, generation and tutorial entry point
  .gitignore                        artifacts/ (generated data, packed solutions, local target file)
  data/
    core/*.json                     Curated edge-case records (reviewed by hand)
    datasets.json                   Dataset definitions: seed, as-of instant, table counts, generator version
    manifests/{minimal,demo,standard,large}.json   Committed oracles
  scripts/
    EquipmentRental.Data.psm1       Generator, transition planner, ownership classifier (milestone 1)
    New-EquipmentRentalData.ps1     Generate, -Check against or -UpdateManifest the committed manifests (milestone 1)
    EquipmentRental.Target.psm1     Fail-closed target verification, PSDataverse connection, Web API helper (milestone 3)
    New-EquipmentRentalSchema.ps1   Idempotent schema bootstrap through the metadata Web API (milestone 3)
    Deploy-EquipmentRentalSolution.ps1  Build + ImportSolutionAsync + scoped publish + key wait (milestone 3)
    Sync-EquipmentRentalSolution.ps1    ExportSolution + pac solution unpack into solution/src (milestone 3)
    Publish-EquipmentRentalData.ps1     Guard → upsert → remove → verify → stamp (PSDataverse) (later)
    Test-EquipmentRentalData.ps1        Read-only verification against a manifest (later)
    Remove-EquipmentRentalData.ps1      Fixture-scoped cleanup (later)
  tests/
    EquipmentRental.Data.Tests.ps1      Pester: determinism, integrity, calculations, transitions, ownership
    Measure-EquipmentRentalData.ps1     Time, throughput, peak memory and allocations per dataset
    Test-EquipmentRentalSchema.ps1      Read-only: live metadata against the generator and the design (milestone 3)
    Invoke-EquipmentRentalSpike.ps1     Provisioning assumptions with temporary SPIKE rows, cleaned up (milestone 3)
  solution/
    EquipmentRental.cdsproj         Microsoft.PowerApps.MSBuild.Solution; dotnet build → unmanaged + managed zip
    src/                            Unpacked solution (pac solution unpack --packagetype Both), canonical source
```

- Generated NDJSON (`artifacts/data/<dataset>/`), exported and packed solution zips (`artifacts/solution`, `solution/bin`, `solution/obj`) stay out of Git. There is no local target file: scripts take the target from parameters or from user-scope variables.
- Only `data/core`, `datasets.json`, the manifests, the scripts and `solution/` sources are committed.
- Data generation has no .NET project. `solution/EquipmentRental.cdsproj` is the only project; it builds on its own (`dotnet build samples/EquipmentRental/solution/EquipmentRental.cdsproj`) and is independent of `src/XrmTools.slnx`. A separate `.slnx`, `global.json` or `Directory.Build.props` turned out to be unnecessary for a single project.
- Future phases add `plugins/`, `customapis/` and `webresources/` beside `solution/` and register them into the same solution. That later work is how the sample becomes the code generation and registration fixture.

## Solution lifecycle

As designed, PAC CLI did everything. As implemented, **PAC runs offline only** (`unpack`, and the build through the cdsproj), and every environment operation goes through the Web API on the verified PSDataverse connection. PAC 2.14.1 accepts a client secret only as a command-line argument, which would be visible in the process list, and it persists auth profiles. That closes the former open item.

- **Authoring.** `New-EquipmentRentalSchema.ps1` creates the schema through the metadata Web API in the unmanaged `EquipmentRental` solution, instead of maker-portal authoring followed by `pac solution clone`. The script is idempotent: every component is checked before it is created, so a re-run is both the update and the recovery path. It supports `-WhatIf`.
- **Sync.** `Sync-EquipmentRentalSolution.ps1` exports unmanaged and managed packages (`ExportSolution`) and runs `pac solution unpack --packagetype Both` into `solution/src`. With `-OutputFolder` it unpacks elsewhere, so the environment can be diffed against source control. The unpacked XML is the reviewed source of truth.
- **Build.** `dotnet build samples/EquipmentRental/solution/EquipmentRental.cdsproj -c Release` produces `EquipmentRental.zip` and `EquipmentRental_managed.zip` offline, with no credentials.
- **Deploy.** `Deploy-EquipmentRentalSolution.ps1` runs these steps in order:
  1. Builds the cdsproj.
  2. Verifies the target and the publisher.
  3. Refuses an unmanaged package over a managed solution, and the reverse.
  4. Imports through `ImportSolutionAsync`, waits for the system job, and fails on any `result="failure"` in the import job.
  5. Publishes only the solution's own tables and choices with `PublishXml`; never `PublishAllXml`, which would publish other makers' pending changes.
  6. Waits until the alternate key indexes of the solution's own tables are **Active**.
  - Reimporting the same version is safe.

## Provisioning design (PSDataverse)

### Separation and target safety

- Provisioning (writes) and testing (reads) are **separate processes with separate entry points**. The live test suite stays GET-only (enforced by `LiveHttpRecorder`) and never invokes provisioning.
- Every script takes the target **only** from explicit parameters or an untracked local target file. There is no fallback to `XRMTOOLS_ENV`, PAC's selected profile or PSDataverse's default connection, and the scripts pass `-Connection` to every PSDataverse call.
- Before any write, the scripts check the target:
  1. WhoAmI `OrganizationId` must equal the expected ID.
  2. `RetrieveCurrentOrganization` must report the same ID and Web API host as the expected URL.
  3. The target must contain the `xrmt` publisher and the sample solution at the expected version or newer.
  4. Interactive runs show the organization name, URL and dataset and require confirmation. Unattended runs require `-Confirm:$false` **and** a matching `-ExpectedOrganizationId`.
- Scripts never print or persist secrets. The secret is read from the user-scope variable straight into a `SecureString`.
- **Defense in depth (D6).** Run tests under a second application user holding a read-only security role (`Equipment Rental Reader`, shipped in the solution). Then read-only is enforced by Dataverse, not only client-side.

### Generation → streaming apply

```mermaid
flowchart LR
    G[New-EquipmentRentalData.ps1<br/>core + seeded volume] -->|NDJSON per table<br/>+ manifest| F[(artifacts/data)]
    F --> P[Publish script<br/>guard + dependency order]
    P -->|row stream| V[PSDataverse<br/>bulk upsert, batching,<br/>parallelism, retry]
    V --> D[(Dataverse)]
    P -->|read-only ID and key scan| D
    P -->|verify: paged ID scan<br/>+ aggregates| D
    P -->|stamp| S[xrmt_FixtureStamp<br/>environment variable]
```

1. **Generate** (offline, implemented): `New-EquipmentRentalData.ps1 -Dataset standard -Check` writes one NDJSON file per table and the manifest, and fails unless the manifest equals the committed one. Rows use the Web API *read* shape (`_<lookup>_value`, option values, explicit nulls), so the same files are the oracle for read-only tests. The publish script maps lookups to `<navigation>@odata.bind` with a small per-table map, the one place that needs entity set and navigation property names from the solution.
2. **Guard** (read-only): verify the target, then page through existing rows of each table (`$select=<pk>,<natural key>`, streamed) and classify each one (see [Ownership and collision detection](#ownership-and-collision-detection)). Any *Conflict* stops the run before a single write. The scan also yields *missing*, *present* and *extra* counts and a time estimate. `-WhatIf` stops here.
3. **Apply.** Rows are read lazily (`[IO.File]::ReadLines`) and piped table by table into PSDataverse's streaming bulk upsert with an explicit `-Connection`. **Batching, concurrency, throttling and retry are PSDataverse's responsibility.** They are being improved upstream; the sample does not build its own chunking, journal or retry loop. Memory stays bounded as long as the cmdlet consumes the pipeline incrementally, which the upstream work guarantees.
4. **Verify** (read-only): an ID-set diff as in Guard, which must show no missing and no extra fixture rows. The script also checks manifest aggregates, using FetchXML aggregates below 50,000 rows and paged sums above.
5. **Stamp**: write the environment variable value `xrmt_FixtureStamp` (JSON: dataset, generator version, manifest SHA-256, provisioning start/end, solution version). It is written **last**, only after verification passes, so a partial provisioning never looks complete. The definition ships in the solution; the value is not part of solution source.

### Dependency order

Tables are applied in this order; PSDataverse may parallelize within a table.

| Step | Work | Operation |
| --- | --- | --- |
| 0 | Categories **parents before children**, locations, tags, accounts without `primarycontactid` | Upsert |
| 1 | Contacts (→ `parentcustomerid`), equipment (→ category, location) | Upsert |
| 2 | `account.primarycontactid` (breaks the account↔contact cycle); equipment↔tag associations **only for missing pairs** | Update; associate (`POST …/xrmt_equipment_tag/$ref`) |
| 3 | Rentals (→ customer, contact, locations) | Upsert |
| 4 | Rental lines (→ rental, equipment) | Upsert |
| 5 | State changes Dataverse refuses on create, if any (spike) | Update |
| 6 | Removals for a dataset transition, children first | Disassociate; delete |
| 7 | Verify, then stamp | GET; single PATCH |

- N:N associations are not idempotent: re-associating an existing pair fails, and inside a `$batch` change set that failure would roll back the whole envelope. The script therefore reads existing intersect rows first and sends only missing pairs.
- **Spike fallback.** If `UpsertMultiple` with client-supplied primary IDs misbehaves on standard tables, the affected table falls back to `PATCH {set}({id})`, which is Dataverse's standard per-row upsert, with the same idempotency.

### Idempotency and recovery

- Every write is a deterministic-ID upsert, a diffed association or a fixture-owned delete, so **re-running the whole script is always safe** and converges to the target manifest. That is the recovery mechanism; there is no journal.
- Transient failures and throttling are retried by PSDataverse. Retrying is safe precisely because every operation is idempotent; that is why deterministic IDs and upserts are non-negotiable.
- Deterministic failures surface from PSDataverse per row. The script reports table, natural key and Dataverse error code, never row contents, and fails the run after the table completes.
- Verify must be clean before the stamp is written. The Guard step marks the stamp `"status": "incomplete"` before the first write, so read-only tests fail closed rather than reading half-provisioned data.

### Ownership and collision detection

Deterministic IDs make fixture rows recognisable without a marker column. `Get-EquipmentRentalRowOwnership` classifies an existing row from its table, ID and natural key:

| Class | Rule | Action |
| --- | --- | --- |
| **Fixture** | The ID equals UUIDv5(`<table>:<key>`). Only the generator produces this pair. | May be upserted or deleted. |
| **Conflict** | The key belongs to the fixture universe (core keys, generated key patterns such as `R-000123`, or the tag word list), compared **case-insensitively** like Dataverse alternate keys, but the ID differs. Or a row found at an expected fixture ID carries a different key. | **Stop before any write.** Upserting by ID would overwrite someone else's row; upserting by key would fail on the alternate key. Report table, key and ID only. |
| **Foreign** | Anything else, including rows without a key. | Never modified or deleted. |

Additional rules for the provisioning milestone:

- The classification runs over every existing row of every sample table during Guard, streamed, so memory stays proportional to the target dataset.
- **Foreign rows referencing fixture rows.** Before deleting a fixture row, the script queries for foreign rows that reference it: a foreign rental line under a fixture rental, a foreign rental for a fixture customer, foreign equipment in a fixture category. Parental cascades would silently delete those foreign rows, and restrict cascades would fail midway. Any such reference stops the run before removals start, reporting the referencing table and ID.
- For account and contact, only rows with the fixture key shapes (`accountnumber` prefix `ER-`, `emailaddress1` at `@equipmentrental.example`) are candidates. Existing sandbox contacts are Foreign by construction.

### Dataset transitions

`Get-EquipmentRentalTransition -From <dataset dir> -To <dataset dir>` plans the move between any two datasets (or from an empty environment) offline. It reads only ID columns and holds one ID set per table for the target, so memory is proportional to the target dataset, which matters for Large → Minimal.

The plan always has this order:

1. **Guard**: verify target identity; classify ownership; check foreign references to rows that will be removed; mark the stamp incomplete.
2. **Upsert every target row** in dependency order (above). Retained rows are also upserted, because their pool-dependent values differ between datasets (see [Datasets](#datasets)) and a demo may have edited them.
3. **Remove rows not in the target**, children first: equipment–tag pairs, rental lines, rentals, equipment, contacts, accounts, tags, locations, then categories **leaf first** (the plan's `CategoryOrder`, from the source hierarchy).
4. **Verify** fixture rows against the target manifest.
5. **Stamp** the target dataset.

Why this order is safe:

- Upserting first means every retained row already references only target rows before anything is deleted. For example, a retained Minimal rental that pointed at Large-only equipment is repointed first, so removals never hit a restrict cascade or cascade into retained data.
- Removing children first means parental cascades never delete rows the plan did not list.
- A failure at any point leaves the stamp `incomplete`, and re-running the same transition converges.
- **Larger → smaller** is the same plan with a large removal phase. Large → Minimal removes about 386,000 rows. Row-by-row deletion is slow, so for that direction D8 allows a scoped asynchronous `BulkDelete` on sample-owned custom tables, filtered to fixture IDs, with an explicit `-AllowBulkDelete` switch.
- **Smaller → larger** has no removals except equipment–tag pairs whose pool-dependent choice changed.

The Pester suite checks these properties offline for Demo → Minimal, Minimal → Demo, empty → Minimal and no-op transitions: per-table counts add up, the result converges to the target ID set, no removed row is referenced by a target row, upserts precede removals, children are removed before parents, and categories are removed leaf first.

### Cleanup (fixture-scoped)

- Cleanup is a transition to the empty dataset: `Remove-EquipmentRentalData.ps1` runs Guard, then the removal phase over the fixture ID set. A 404 counts as already deleted.
- Rows the generator did not create are never deleted: other contacts, other publishers' data, and Foreign rows in custom tables. `Clear-DataverseTable` is not used.
- The stamp is cleared first, so tests fail closed during and after cleanup.
- **Large is provision-and-keep.** Deleting about 386,000 rows individually takes hours. A full reset uses the D8 `BulkDelete` path.

## Integration with the live suite

No new test infrastructure; extend `src/XrmTools.Cli/LiveTests`:

- **Opt-in.**
  - `XRMTOOLS_LIVE_TESTS=1` keeps today's 23 schema-agnostic tests.
  - `XRMTOOLS_LIVE_FIXTURE=minimal|demo|standard|large` additionally enables fixture tests.
  - Without it, fixture tests skip. With it, a missing or mismatched stamp **fails** the run: wrong dataset, different manifest hash or `incomplete` status. This matches the existing fail-closed policy.
- **Oracle access.** An `EquipmentRentalFixture` locates the repository root and reads `samples/EquipmentRental/data/core` and the manifest for the requested dataset. There is **no project reference** from `src` to `samples`.
  - Deterministic IDs are recomputed with the same UUIDv5 rule, a few lines duplicated deliberately.
  - An offline unit test in the live-suite project checks the C# implementation against the same reference IDs the Pester suite uses (RFC vector and `xrmt_rental:R-000001`).
- **What fixture tests cover:**
  - Exact core values through SQL and FetchXML, covering escaping, Unicode, nulls, choices, multi-select, polymorphic lookups and all three date behaviors.
  - Manifest aggregates and counts; joins across the documented relationships.
  - Paging beyond 5,000 rows (Standard and Large); the aggregate-limit error on Large.
  - Streaming export memory against real volume; metadata for every column type, key, relationship and calculated column (dogfooding the schema and acting as a drift check against `solution/src`).
- **Verifier.** `tools/Verify-XrmTools.ps1 -IncludeLiveTests -LiveFixture minimal` passes the variable through. A future CI job could provision Minimal (write credentials) and then run tests (read-only credentials) as two jobs.
- **Read-only enforcement** is unchanged: `LiveHttpRecorder` still rejects any non-GET to Dataverse.

## Challenges to the brief

1. **PSDataverse's bulk cmdlets do not provide bounded memory**: they take `Object[]` and pre-build every chunk. The design uses PSDataverse's streaming request cmdlet with script-built `UpsertMultiple` operations instead. **Resolved at approval:** streaming bulk operations are being added to PSDataverse upstream, and the sample will use them rather than script-built operations.
2. **PSDataverse does not retry writes, even when throttled.** Parallel provisioning will meet 429s at Standard and Large scale. Safe retry depends on idempotent operations, which is why deterministic IDs and upserts are non-negotiable rather than nice-to-have. **Resolved at approval:** retry is being added to PSDataverse upstream; the sample relies on it and keeps its operations idempotent.
3. **`Clear-DataverseTable` must not be used**: it is table-wide and bound to the default connection.
4. **"Fixture-scoped cleanup" for Large is impractical** row by row; Large should be provisioned once and kept.
5. **Rollup and autonumber columns undermine determinism**: rollups recalculate asynchronously and autonumber values are server-assigned. The design keeps them out of asserted data. A stored total and generator-supplied numbers are used instead.
6. **Large may be the wrong fit for a shared development sandbox.** About 386,000 rows consume database capacity that is shared tenant-wide, and every metadata or CSDL benchmark then runs on a heavier environment. Measure Standard's storage first, extrapolate, and consider a separate environment for Large (D5).
7. **Committing environment identity conflicts with your new rule.** Phase 2B.2B hard-coded the sandbox URL and organization ID in `LiveSettings.cs` (uncommitted, awaiting your review) to make retargeting impossible. Phase 2A's repository binding also commits a URL. Under "never commit environment-specific configuration", both need a decision (D7).
8. **One System Administrator identity** for both provisioning and read-only tests makes "read-only" a client-side promise only (D6).
9. **Existing `XrmToolsIntegration` is empty.** It is a choice, not a constraint, whether the sample uses it (D1).

## Alternatives considered

| Area | Alternative | Why not (now) |
| --- | --- | --- |
| Data provisioning | C# provisioning through `XrmTools.Connections` | Would add write paths to Xrm Tools before the CLI's write safeguards exist (Phase 2B), and couples the sample to internal APIs. PSDataverse is external, already measured and requested. |
| Data provisioning | `pac data import` with a Configuration Migration schema | Supports deterministic IDs, but offers no control over chunking, concurrency, streaming or per-chunk recovery; the XML data format is hard to review at volume. |
| Data provisioning | Array-based `Invoke-DataverseUpsertMultiple` as of 2.0.0-rc | Unbounded memory at Large (above). Superseded by the upstream streaming work. |
| Data provisioning | Script-side chunking, journal and retry (originally proposed) | Duplicates what PSDataverse is gaining upstream. **Rejected at approval.** Idempotent operations make a plain re-run sufficient recovery. |
| Data provisioning | `$batch` for everything | Viable fallback, but transactional envelopes and lower measured update throughput; kept for N:N and as the spike fallback. |
| Data generation | C# generator project (originally proposed) | Faster (seconds for Large) but adds a .NET project, SDK pin and build step to a sample whose other tooling is PowerShell. **Rejected at approval.** The PowerShell generator measured 45 s for Large with a flat ~160 MB peak working set (see [Milestone 1](#milestone-1-offline-generation)), which is acceptable for a step that runs rarely and offline. |
| Data generation | Parallel PowerShell generation (`ForEach-Object -Parallel` per table or range) | Records are independently reproducible, so it is possible, but runspace start-up and ordered file assembly add complexity for a 45 s step. Revisit if Large generation becomes a bottleneck. |
| Data generation | `System.Random(seed)` | Seeded sequence not guaranteed across .NET versions. |
| Data generation | Committing all generated data | Large NDJSON is about 100 MB of churn. Manifests plus a deterministic generator give the same guarantees. |
| Schema source | Hand-authored solution XML or "schema as code" | Reinvents PAC; maker-portal authoring with `clone`/`unpack` is the supported, reviewable path. |
| Schema source | Reuse `src/Testbed` (`AlbanianXrm.CDSProj.Sdk`) | Testbed serves manual VSIX scenarios. The sample should use the Microsoft solution project produced by `pac solution init/clone`, which tutorials will reference. |
| Relationships | Explicit intersection table instead of native N:N | Simpler provisioning, but loses native N:N metadata (intersect entity, `$ref` semantics), which Xrm Tools must support. |
| Calculated values | Rollup for rental total | Asynchronous and non-deterministic at test time. |
| Datasets | Strictly nested datasets (identical values) | Requires reference pools independent of dataset size, which makes generated data unrealistic. IDs, dates and statuses are nested; pool-dependent values are not, and transitions cover switching. |

## Implementation plan

| Step | Deliverable | Writes to Dataverse | Exit criteria |
| --- | --- | --- | --- |
| 1. Approval | Decisions below resolved | None | **Done** |
| 2. Generator and core data (offline) | `scripts/EquipmentRental.Data.psm1`, `New-EquipmentRentalData.ps1`, `data/core`, `datasets.json`, manifests, Pester tests, measurement script | None | **Done.** See [Milestone 1](#milestone-1-offline-generation) |
| 3. Schema and spike | Solution in sandbox, cloned to `solution/src`; cdsproj builds offline; deploy script with target verification. **Spike:** create and update state, `overriddencreatedon`, UpsertMultiple with client IDs on account/contact/custom tables, N:N duplicate behavior, PAC secret handling | Solution import; spike rows in throwaway records, deleted afterwards | Import idempotent; key indexes active; spike findings documented; choice values in `EquipmentRental.Data.psm1` confirmed against the real schema. **Done.** See [Milestone 3](#milestone-3-schema-and-solution-lifecycle) |
| 4. Provisioning (Minimal, Demo) | `Publish-`/`Test-`/`Remove-EquipmentRentalData.ps1`: guard, ownership and foreign-reference checks, upsert, transitions, verify, stamp, on PSDataverse's streaming bulk operations | Minimal and Demo data | Re-run is a no-op; interrupted run converges on re-run; Demo ↔ Minimal transitions verified; Foreign rows untouched; secrets never logged. **Done** on PSDataverse 2.0.0-rc2: Minimal in [4A](#milestone-4a-minimal-provisioning-and-lifecycle), Demo, live transitions and grouped reference checks in [4B](#milestone-4b-demo-transitions-and-reference-check-optimization) |
| 5. Live fixture tests | `EquipmentRentalFixture`, fixture tests, verifier `-LiveFixture` | None (read-only) | Fail-closed on stamp mismatch; deterministic results; timings recorded |
| 6. Scale | Standard provisioning and measurement; capacity report; Large only after D5 | Standard (and possibly Large) | Throughput, peak memory, 429 behavior and storage documented; paging and aggregate-limit tests pass |
| Later | Plugins, Custom APIs, web resources, model-driven app, MCP scenarios on the same solution | Phase-specific | Per roadmap phases 4–7 |

## Future coverage roadmap

Schema features deliberately left out of the first solution, and the milestone that should add each:

| Feature | Why later | Added when |
| --- | --- | --- |
| **Power Fx formula column**, for example `xrmt_rentalline.xrmt_linetotal` as a formula over quantity, rate and rental days, beside the existing calculated column | Formula columns are evaluated at read time and are not stored; Xrm Tools must surface their metadata (formula definition, read-only behavior, no FetchXML aggregates) and code generation must treat them as read-only. The generator already computes the same value, so tests can assert it once the column exists. | With code generation (roadmap phase 4), or earlier if metadata commands need it |
| Rollup column | Asynchronous recalculation makes it non-deterministic at test time | Only with an explicit recalculation step in provisioning |
| Image and file columns | Separate upload requests and file capacity | When Xrm Tools supports file columns |
| Autonumber column | Server-assigned values | As a metadata-only case, never asserted by value |
| Plugins, Custom APIs, web resources | Need registration migration first | Roadmap phases 4–7 |

## Milestone 1: offline generation

Implemented in `samples/EquipmentRental` with no Dataverse access, credentials or .NET project.

### What is generated

- One NDJSON file per table (Web API read shape) plus `manifest.json` for each dataset. The manifest holds per-table row counts, byte counts, SHA-256 hashes and aggregates (status counts, customer kinds, lines, totals, quantity and day sums, first and last pickup).
- All four manifests are committed under `data/manifests`. `New-EquipmentRentalData.ps1 -Check` fails with exit code 1 on any difference, and `-UpdateManifest` turns an intentional change into a reviewable diff.
- Core records are validated on load: unknown columns, missing required values, unknown choices or statuses, unresolved or isolated references, duplicate keys and case-only key duplicates fail with the file and key named.

### Bounded memory

Only reference pools are held in memory: categories, locations, tags, accounts with their primary contact, contacts and active equipment. They are at most about 24,000 small objects for Large. Rentals and lines are generated and written one at a time through a buffered `StreamWriter`. Manifests are accumulated as counters and sums.

### Measurements

Environment: `pwsh -NoProfile` 7.7.1 on .NET 11.0.1, Windows on ARM64 (4 cores, Apple Silicon virtualized). Each run is a fresh process, includes module load and JIT, and checks its output against the committed manifest. Times are the median of 3 runs (Large: 1 run). Measured with `tests/Measure-EquipmentRentalData.ps1`.

| Dataset | Rows | Median time | Rows/s | Written | Peak working set | Above process baseline | Allocated | Gen 2 GCs |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Minimal | 152 | 0.35 s | 434 | 0.1 MB | 161 MB | 55 MB | 44 MB | 2 |
| Demo | 1,418 | 0.63 s | 2,251 | 0.6 MB | 157 MB | 50 MB | 131 MB | 3 |
| Standard | 40,785 | 6.27 s | 6,505 | 17.6 MB | 154 MB | 46 MB | 2.8 GB | 3 |
| Large | 386,006 | 44.98 s | 8,582 | 169.2 MB | 166 MB | 58 MB | 26.8 GB | 4 |

- **Memory is flat**: peak working set is 154–166 MB from 152 to 386,006 rows. Most of it is PowerShell itself. Allocation volume is high (about 69 KB per row), but it is short-lived Gen 0 garbage with only 4 Gen 2 collections for Large.
- **Optimization history** (all byte-identical; verified against the first implementation's output for every dataset): Standard went from 9.1 s to 6.3 s and Large from 72 s to 45 s. The gains came from replacing per-row `Utf8JsonWriter` calls with string concatenation over `JsonEncodedText`, and reading random words from a `uint32[]` block instead of `BitConverter` calls. In PowerShell each .NET method call costs about 1.5–2 µs, so the remaining time is dominated by per-value method calls. A C# generator would be one to two orders of magnitude faster; it was rejected at approval, and 45 s for a rarely run offline step is acceptable.

### Tests

`Invoke-Pester -Path samples/EquipmentRental/tests` runs 69 tests in about 31 s (Pester 5.9). They cover:

- **Determinism**: an RFC 9562 UUIDv5 vector, the documented namespace derivation, an independent Python `uuid.uuid5` cross-check, case-sensitive IDs, a stable random stream, byte-identical regeneration, culture independence (`de-DE`), the committed Minimal, Demo and Standard manifests, UTF-8 without BOM and LF line endings.
- **Content** (Minimal, Demo, Standard): row counts, IDs derived from natural keys and unique, natural keys unique case-insensitively, every lookup resolving to the right table, stored totals equal to the sum of line totals, dates and statuses consistent with the as-of instant, return conditions only on returned rentals, valid choice and status values, the account and primary-contact cycle, an acyclic category hierarchy at most three levels deep, no references to isolated records, reserved example domains only, and presence of every curated edge case.
- **Transitions and ownership**: see [Dataset transitions](#dataset-transitions) and [Ownership and collision detection](#ownership-and-collision-detection).
- **Validation**: seven invalid-core cases and a dataset smaller than the core data.

Large is verified by the measurement script against its committed manifest. It is not in the Pester run because it takes 45 s.

### Deviations from the original design

- Minimal has 12 core rentals plus 13 generated, rather than 25 core rentals.
- Core equipment is 12 records; generated equipment fills each dataset's total.
- Core keys follow `ER-A-<NAME>` for accounts and `<name>@equipmentrental.example` for contacts.
- The leap-day case is core rental R-C004 (2024-02-28 to 2024-03-01) and equipment purchased on 2020-02-29 and 2024-02-29.
- NDJSON uses the Web API read shape; mapping to `@odata.bind` moves to the publish script.

### Limitations and open items

- Custom choice and status reason values (128,810,000 and up) were proposals; milestone 3 confirmed them against the real schema, and the manifests did not change.
- The generator requires PowerShell 7.5 or later (`ConvertFrom-Json -DateKind String`).
- Ownership classification and transition planning are implemented and tested offline only. The foreign-reference check before deletion is designed but needs Dataverse queries, so it arrives with provisioning.
- Pester 5 must be installed separately; Windows ships only Pester 3.4.
- The generator is not integrated into `tools/Verify-XrmTools.ps1`. Adding the Pester run there is cheap (31 s) and could follow once the sample is reviewed.

## Milestone 3: schema and solution lifecycle

Implemented against the sandbox `sand-us-01` (`https://sand-us-dyn-01.crm.dynamics.com/`, organization `7a436fda-394e-f111-b31d-000d3a5cc332`), using the application user from the `XRMTOOLS_TEST_*` variables. No dataset was provisioned and no production code changed.

### Safeguards

- **Fail-closed target identity.** `EquipmentRental.Target.psm1` opens a uniquely named PSDataverse connection with `-NoDefault`, so nothing can fall back to a developer's default connection. It then checks two things before any other request: the `WhoAmI` organization ID, and `RetrieveCurrentOrganization` (organization ID and web application host). Both a wrong organization ID and a wrong URL were tried and stop the scripts.
- **Publisher check.** The `XrmTools` publisher must have prefix `xrmt` and choice value prefix 12881.
- **Solution scope.** Every component is created with the `MSCRM.SolutionUniqueName` header, so it lands in the `EquipmentRental` solution.
- **No global publishing.** Publishing is always a `PublishXml` limited to the sample's own tables and choice.
- **Confirmation.** Writing scripts support `-WhatIf` and require confirmation (`ConfirmImpact = High`).
- **No secrets exposed.** Secrets are never printed, persisted or passed on a command line. Error messages carry Dataverse's message only, never request headers or bodies.
- **Environment configuration stays outside Git.** The URL and organization ID come from parameters or the user-scope variables `XRMTOOLS_TEST_URL` and `XRMTOOLS_TEST_ORGANIZATION_ID` (D7).

### What was created in the sandbox

Everything is in the unmanaged solution `EquipmentRental` 1.0.0.0, publisher `XrmTools`:

- **Global choice `xrmt_conditiongrade`.**
- **Six custom tables**, with their default forms and views:
  - `xrmt_equipmentcategory`, `xrmt_location` and `xrmt_tag` are organization-owned.
  - `xrmt_equipment`, `xrmt_rental` and `xrmt_rentalline` are user-owned.
- **Columns** as in [Columns](#columns), plus `account.xrmt_customertier` and `account.xrmt_region`.
- **1:N relationships**, with the cascades in [Relationships and cascades](#relationships-and-cascades):
  - Eight ordinary 1:N relationships, including the hierarchical self-relationship on categories.
  - The `xrmt_customerid` customer lookup, backed by two relationships.
- **The N:N relationship `xrmt_equipment_tag`.**
- **Calculated columns** `xrmt_rentalline.xrmt_days` and `xrmt_linetotal`.
- **Status reasons:**
  - Equipment: Available, On rent, In maintenance, Retired.
  - Rental: Draft, Reserved, On rent, Returned, Cancelled.
- **Six alternate keys**, all **Active**. The rental line key is composite: rental plus line number.
- **Account and contact** are in the solution as **shell-only root components** (behavior 2), so the solution carries only the sample's account columns and relationships, not the standard tables' metadata.

Changes to other components in the sandbox:

- `XrmToolsIntegration` still has no components.
- No business data was created, apart from the temporary spike rows. All spike rows were deleted, and the custom tables contain 0 rows.

### Reconciliation with the generator

`tests/Test-EquipmentRentalSchema.ps1` reads the generator's own table, choice and status definitions from `EquipmentRental.Data.psm1`, so the generator stays the single source of truth. It compares them with live metadata.

- **Generator checks.** For each of the 94 columns the generator writes, it checks existence, type, that the column is writable and not calculated, maximum length, decimal precision, lookup targets, and choice values with labels. It also checks status reasons with their states, entity set names, and the N:N intersect.
- **Design checks.** Ownership, date behavior and format, calculated columns, relationship cascades, the hierarchical flag, required levels of custom columns, alternate-key attributes and index status.

Result: **340 checks, 0 differences**, 91 GET requests, about 19 s.

All proposed choice and status values were used exactly. The **manifests did not change**, and the Pester suite still passes.

The verifier found one real defect after the schema was first created. **`CreateEntity` ignores `MaxLength` and `RequiredLevel` of the primary-name column**: all six primary columns were created with 850 characters and as optional. The schema script now corrects them with an attribute update (`PUT` with `MSCRM.MergeLabels`) when they differ. Their lengths are 100, 100, 50, 200, 20 and 100, and they are required. Shortening the columns was accepted while alternate keys on two of them were Active, and the keys stayed Active.

### Spike results

`tests/Invoke-EquipmentRentalSpike.ps1` wrote only rows whose natural keys contain `SPIKE`, with fixture IDs `UUIDv5("<table>:<key>")`. It deleted them in a `finally` block and verified that none remained. All 37 checks passed in about 49 s.

| Assumption | Result | Consequence for provisioning |
| --- | --- | --- |
| Upsert by deterministic ID (PATCH) creates; an identical second upsert succeeds | Yes (204 both times) | Re-run is a no-op, as designed |
| `overriddencreatedon` on an upsert that creates | Honored. On a later update it is ignored and `createdon` is unchanged | Created dates are deterministic on first provisioning |
| UpsertMultiple with client IDs: custom table, account, contact with parent account | Works; `overriddencreatedon` honored; second run takes the update path | Bulk upsert is usable for every table, standard ones included |
| **Inactive `statecode` in the create payload** | **Rejected** (`0x80048408`, "not a valid status code for state code Active") | **Inactive rows need two steps on first creation: create active, then update the state.** Re-upserting an existing inactive row with the same state succeeds, so re-runs stay single-step. Not yet tested: whether UpsertMultiple behaves the same. |
| Active custom status reason (On rent) on create | Works | — |
| Customer lookup bound to a contact | Works through `xrmt_CustomerId_contact@odata.bind`. Lookup navigation properties use the lookup schema name (`xrmt_CategoryId`, `xrmt_CustomerId_account`) | The publish script maps NDJSON lookups to these names |
| Calculated `xrmt_days`, `xrmt_linetotal` | Correct across the European and US DST changes and late-UTC-evening pickups. `DIFFINDAYS` on UserLocal columns counts **UTC calendar days** for the application user | Matches the generator, which uses UTC dates and keeps times in the 10:00–12:00 UTC window, the same calendar day in every offset |
| Decimal(6) negative value | Exact round trip (`-33.8688200000`) | — |
| Multi-select choice, date-only leap day, time-zone-independent value | Exact round trips | — |
| Composite alternate key containing a lookup | Addressable only as `xrmt_rentallines(_xrmt_rentalid_value=<id>,xrmt_linenumber=1)`; the lookup's logical name is rejected | Use the `_value` form in key-based requests |
| Alternate key with an apostrophe | Works with the quote doubled | — |
| Case-only duplicate of an alternate key | Rejected (`0x80060892`, duplicate key) | Collisions surface as errors, as the ownership design assumes |
| Associating an existing N:N pair again | No error, still one pair | N:N provisioning is idempotent without a pre-check |
| Restrict delete (equipment with lines, pickup location) | Rejected (`0x80040227`) | Cleanup must delete children first, as designed |
| Parental delete of a rental | Lines are deleted with it | Rental deletion removes its lines in one request |
| Hierarchy query `Under` | Returns the child category | — |

### Solution build and reimport

| Step | Result | Time |
| --- | --- | --- |
| Schema bootstrap, re-run with nothing to do | 0 changes; keys Active | 18 s |
| Primary-column reconciliation (6 updates and a publish) | Applied | 54 s |
| Export (unmanaged / managed, about 48 KB each) and unpack | `solution/src`: 112 files | 40 s |
| `dotnet build -c Release` | 0 warnings; unmanaged and managed zips | 1–4 s |
| Reimport of the same version, twice (`ImportSolutionAsync`, `OverwriteUnmanagedCustomizations = false`) | No import failures; keys Active | 682 s and 763 s |
| Re-export after reimport, unpacked and compared with `solution/src` | **No differences** (`git diff --no-index` empty) | 40 s |
| Read-only verification after reimport | 340 checks, 0 differences | 19 s |

### Metadata Web API findings

- **Metadata writes are slow.** Each takes about 15–30 s. Creating the hierarchical relationship exceeded PSDataverse's 600 s HTTP timeout, yet completed on the server. Because the schema script is idempotent, re-running it is the recovery path.
- **Read-after-write lag.** A newly created global choice can be missing from list reads, and a new key can briefly read as missing. The script therefore reads by name, and treats a missing key as pending.
- **Unsupported query functions.** Metadata queries do not support `startswith`; the scripts use `eq` filters or filter on the client.
- **`CreateCustomerRelationships` parameters** must be typed `ComplexLookupAttributeMetadata` and `ComplexOneToManyRelationshipMetadata`.
- **Calculated-column XAML** follows the structure of exported Microsoft solutions:
  - Every operand is wrapped in `SelectFirstNonNull`.
  - Operators are binary.
  - A parent column is read through `InputEntities("related_<lookup>#<entity>")`.
  - `TargetType` equals the result type.
  - An unwrapped intermediate result fails with "Expecting only one operand".
- **Reimport is slow.** Importing this 48 KB solution takes over 11 minutes even when nothing changes, so deployment is not a per-test-run operation.
- **Package version.** The PAC template floats `Microsoft.PowerApps.MSBuild.Solution` on `1.*`. The cdsproj pins it to `2.14.1`, matching PAC, so builds are reproducible.

### Deviations and limitations

- **No maker-portal authoring and no `pac solution clone`.** The schema was created by script, so it is reproducible and reviewable before export. PAC is used offline only (see [Solution lifecycle](#solution-lifecycle)). Maker-portal edits followed by a sync remain possible.
- **Read-only role not shipped (D6).** The `Equipment Rental Reader` role and the second application user need an app registration. They are deferred to the live fixture milestone.
- **Live checks are opt-in only.** `Test-EquipmentRentalSchema.ps1` and the spike are not yet part of `tools/Verify-XrmTools.ps1 -IncludeLiveTests`. Integration belongs to milestone 5, the live fixture tests.
- **UpsertMultiple with inactive state on create** is untested; the provisioning milestone must confirm it. *Milestone 4A: rejected as well, for the whole chunk; see below.*
- **`DIFFINDAYS` time zone.** UTC calendar-day semantics were verified for the application user only. An interactive user with a different time-zone setting might see other values for rentals outside the generator's UTC window. The generator never produces such rentals.
- **No solution versioning convention yet.** The solution stays at 1.0.0.0. A convention for versioning schema changes should be decided with the next schema change.

## Milestone 4A: Minimal provisioning and lifecycle

Minimal is provisioned in the sandbox with PSDataverse, verified against its committed manifest and left in place
with a complete fixture stamp. The full lifecycle passed live: dry run, provision, verify, idempotent re-run, drift
repair, interrupted run and recovery, scoped cleanup and reprovisioning. Demo, Standard and Large were not
provisioned, and no production code changed.

### Deliverables

| File | Purpose |
| --- | --- |
| `scripts/EquipmentRental.Provisioning.psm1` | Engine: settings, model from live metadata, streaming row reader, live scan, plan, stages, write executor, foreign-reference check, stamp and verification |
| `scripts/Publish-EquipmentRentalData.ps1` | Generate, guard, apply, verify and stamp. `-WhatIf` is a GET-only dry run |
| `scripts/Test-EquipmentRentalData.ps1` | Read-only verification against the dataset, the manifest and the stamp |
| `scripts/Remove-EquipmentRentalData.ps1` | Fixture-scoped cleanup, with a dry run |
| `tests/EquipmentRental.Provisioning.Tests.ps1` | 78 offline tests with mocked PSDataverse commands |
| `tests/Invoke-EquipmentRentalLifecycle.ps1` | Live lifecycle harness: one process per step, logs and JSON reports, snapshot of unrelated data |
| `solution/src/environmentvariabledefinitions/xrmt_FixtureStamp` | Stamp definition, part of the solution |

`EquipmentRental.Target.psm1` selects PSDataverse, `New-EquipmentRentalSchema.ps1` creates the stamp definition,
`Test-EquipmentRentalSchema.ps1` checks it (342 checks) and the spike gained write-path checks.

### Decisions in the implementation

- **Explicit PSDataverse selection.** `-PSDataverseModulePath` imports exactly that build, or `-UseInstalledPSDataverse` uses the installed module. Anything else is an error; there is no fallback.
  - The version is read from the module manifest, because the loaded binary module reports 1.0.0.0.
  - Capabilities are checked from command metadata against what the settings need. Examples: a pipeline-bound `InputRow` with `ChunkSize` and `MaxDop` on `Invoke-DataverseUpsertMultiple`, and `-BatchSize` on `Invoke-DataverseRequest`.
  - The installed 2.0.0 (rc1) has no streaming bulk commands. It works only with a settings file that selects `Batch` or `Request` transports.
- **Settings** set transport, chunk size and concurrency per table and operation. Precedence is table, then `defaults`, then built-in. Unknown keys and unsupported transports are rejected. Retries, throttling and chunking stay in PSDataverse.
- **Stages** are derived from the plan, and only missing or different work is planned.
  1. Upserts in dependency order, with self-references split by level.
  2. The deferred account primary contacts.
  3. Missing N:N pairs.
  4. Rentals, then rental lines.
  5. `DELETE …/$ref` for lookups that must become empty.
  6. Inactive states.
  7. Disassociations, then deletes, children first.

  Empty Minimal plans 178 writes: 129 rows, 22 states, 4 primary contacts and 23 pairs. Cleanup plans 152: 129 rows and 23 pairs.
- **Payloads.**
  - Polymorphic lookups bind through the navigation property of the referenced table, read from live metadata.
  - Inactive states and null binds are never sent in upserts.
  - `overriddencreatedon` is sent on create only, and calculated columns are never written.
- **Outcome accounting.**
  - Bulk transports trust silence only when every error mapped to rows and no terminating error occurred.
  - `Batch` and `Request` transports confirm each item by ContentId.
  - "Not found" counts as success for deletes and disassociations.
  - Anything unconfirmed is **ambiguous**. Ambiguous items are never re-sent blindly; the run stops, and the next run re-reads the target.
- **Fixture stamp.** The run marks the stamp `incomplete` before the first write and `complete` only after verification. Cleanup marks it `removing` and deletes the value last. A run that plans 0 writes against a current stamp only verifies and reports `unchanged`, without writing.
- **`-WhatIf`** is captured as the dry-run flag and then cleared, because it otherwise propagates into module commands. Writes require both a non-dry run and `ShouldProcess`.

### Live findings and fixes

| Finding | Effect | Resolution |
| --- | --- | --- |
| **Whole numbers parsed as `[decimal]` serialize as `128810000.0` in PSDataverse's bulk commands.** Dataverse rejects that literal for Int32 and choice columns (`0x80048d19`). A single PATCH of the same body succeeds. | First provisioning attempt: categories created, locations rejected, run stopped with the stamp `incomplete` | The reader keeps integral JSON numbers as `[int]`/`[long]` and fractions as exact `[decimal]`. Regression test added. The partial fixture was then removed with the cleanup script. |
| Payload errors were truncated before the useful part, and the inner OData message names the offending literal | Diagnosis needed a manual probe | `Format-EquipmentRentalError` drops the help link and appends the first inner exception message. Test added. |
| **`Invoke-DataverseRequest -AutoPaginate` emits bare page objects without ContentId**, unordered under `MaxDop` | Foreign-reference results could not be matched to their queries | Pages of 5000 without `-AutoPaginate`; a rare `@odata.nextLink` is followed sequentially for its own query |
| **Dataverse creates rows that reference fixture accounts and contacts.** Fixed addresses (`customeraddress` 1–3; contacts have three) and activity feed auto-posts (`post`). Deleting fixture rows also leaves recycle-bin `deleteditemreference` rows for the same deterministic IDs. | The first real cleanup stopped, as designed, with 55 references | Narrow, value-checked allowances bound to the removed rows and the provisioning identity: address numbers 1–3 created by that identity, auto-posts (source Auto Post), and recycle-bin entries created by that identity. They are counted in the report. Manual posts, comments and likes on fixture-wall posts, other addresses, activities, notes and other users' recycle-bin entries still block. |
| System N:N intersect tables (`listmember`, `bulkoperationlog`) expose their keys as lookups (`_listid_value`) | 6 queries failed (`0x80060888`), so cleanup failed closed | Intersect attribute types are read from metadata, and lookups are selected as `_<attribute>_value` |
| `postregarding`, `postrole` and `subscriptionmanuallytrackedobject` refuse RetrieveMultiple (`0x80040800`), with OData and FetchXML alike. A FetchXML **link-entity join** from `account` or `contact` to these tables is accepted. | 5 queries failed, so cleanup failed closed. A first revision skipped these tables, which was not an approved exception. | Checked through joins (`<fetch count="5000">` on the removed table, inner link to the internal table). Allowed: `postregarding` of a removed row (its own feed index), and `postrole` whose post is an auto-post regarding a removed row. Mentions from any other post and every Outlook tracking row (`subscriptionmanuallytrackedobject`) block. A join result with `morerecords` fails closed. Nothing is skipped. |
| **UpsertMultiple with an inactive state** is rejected like a single create, and the failure covers the whole chunk (`DVERR-1020` with input rows) | Confirms the two-step design | Inactive states are only set in the State stage |

### Lifecycle results

Run `20261228-145538`, PSDataverse 2.0.0-rc2 (staged build, explicit path), with the fail-closed foreign-reference check: **28 checks, 0 failed.** (The earlier run `20261228-141119`, made with skipped internal tables, also passed 28 checks.)

| Step | Result | Time |
| --- | --- | ---: |
| 0. Pre-check | Fixture, pairs and stamp absent | about 7 s |
| 1. Dry run | 178 planned writes, no stamp written | 7.5 s |
| 2. Provision | `provisioned`, verified, stamp `complete` | 26.6 s |
| 3. Verify | Test passes against the manifest | 7.4 s |
| 4. Re-run | `unchanged`: 0 planned writes, no write stage, stamp not rewritten | 7.4 s |
| 4b. Drift | An edited rental is detected by Test; Publish repairs exactly 1 row; Test passes | 7.5 + 12.2 + 7.3 s |
| 5. Interrupt and recover | Process killed when the rental upsert stage started. Stamp `incomplete`, Test fails closed, re-run converges with the 100 remaining writes (25 rentals, 53 lines, 22 states), Test passes | 18.6 + 14.4 s |
| 6. Cleanup | Dry run plans 152; cleanup removes the fixture and the stamp, and verifies; unrelated data unchanged | 27.2 + 49.9 s |
| 7. Reprovision | `provisioned`; Test passes; unrelated data unchanged; **Minimal left in place** | 25.8 s |

The unrelated-data snapshot covers 880 records: non-fixture rows of the 8 sample tables (including the 2 pre-existing contacts) with `modifiedon`, every solution with version and `modifiedon`, and the `XrmToolsIntegration` component count. It was identical before and after.

### Performance (Minimal)

Run `20261228-145538`. Totals are whole-process times as measured by the harness.

| Phase | Provision | Reprovision | Recovery | Re-run (unchanged) |
| --- | ---: | ---: | ---: | ---: |
| Generate and check manifest (local) | 293 ms | 312 ms | 285 ms | 293 ms |
| Connect, target, solution, metadata | 3,805 ms | 3,955 ms | 3,793 ms | 3,987 ms |
| Scan (11 GET requests) | 2,210 ms | 2,395 ms | 2,290 ms | 2,501 ms |
| Apply | 15,152 ms | 14,574 ms | 3,766 ms | — |
| Verification scan | 2,816 ms | 2,438 ms | 2,325 ms | — |
| **Total** | **26.6 s** | **25.8 s** | **14.4 s** | **7.4 s** |

Per-stage results from the reprovision run (all items confirmed; no rejected, ambiguous or not-found items):

| Stage | Rows | Transport | Time | Rows/s |
| --- | ---: | --- | ---: | ---: |
| Upsert categories (3 levels) | 8 | UpsertMultiple | 1,016 ms | 7.9 |
| Upsert locations, tags | 10 | UpsertMultiple | 918 ms | 10.9 |
| Upsert accounts | 5 | UpsertMultiple | 1,384 ms | 3.6 |
| Upsert contacts (2 levels) | 8 | UpsertMultiple | 1,750 ms | 4.6 |
| Upsert equipment | 20 | UpsertMultiple | 693 ms | 28.9 |
| Deferred primary contacts | 4 | Batch | 577 ms | 6.9 |
| Associate equipment–tag | 23 | Batch | 4,022 ms | 5.7 |
| Upsert rentals | 25 | UpsertMultiple | 924 ms | 27.1 |
| Upsert rental lines | 53 | UpsertMultiple | 1,393 ms | 38.0 |
| States (account, contact, equipment, rentals) | 22 | Batch | 1,836 ms | 12.0 |

Cleanup (`6-cleanup`, 49.9 s in total):
- Foreign-reference check: 341 relationships and 353 queries (346 direct or joined, plus the comment and like checks on fixture-wall posts) in 20.6 s. The joins add no measurable time compared with the earlier skipping revision (about 21 s).
- Disassociations: 23 in 3.1 s.
- Deletes: 129 rows in about 16 s, about 8 rows/s with single requests at concurrency 4.

Observations:
- Fixed overhead (connect plus scan) is about 6 s per run. At Minimal size, account and contact stages are dominated by per-request latency and server-side work. The state stage varies between runs (1.8–3.5 s); one inactive contact has taken up to 2 s to deactivate.
- The `Batch` association of 23 pairs is the slowest write stage. Larger datasets should measure `Request` with higher concurrency for associations.
- The foreign-reference check dominates cleanup: every account and contact relationship is probed. Standard (about 2,000 accounts and contacts) would need about 14,000 queries at 50 IDs per query. *Resolved in 4B: the check now sends 146 queries for Minimal and Demo, about 220 for Standard.*

### Sandbox modifications in milestone 4A

- Added the `xrmt_FixtureStamp` environment variable definition (String) to the `EquipmentRental` solution, followed by a scoped `PublishXml` of that definition only. No global publish was run.
- Spike and probe rows (`SPIKE` keys, temporary locations with `SP-` codes) were created and deleted. None remain.
- Minimal data was written and removed repeatedly, with fixture-scoped cleanup only:
  1. A partial first attempt (8 categories) was removed with the cleanup script.
  2. A lifecycle run that stopped at cleanup left Minimal provisioned; it was then removed manually.
  3. A lifecycle run (`20261228-141119`) provisioned, cleaned up (steps 5 and 6), recovered and reprovisioned it.
  4. For the fail-closed revision, read-only probes inspected `post`, `postrole`, `postregarding`, `subscriptionmanuallytrackedobject` and `deleteditemreference`. Minimal was then removed with the scoped cleanup, and the final lifecycle run (`20261228-145538`) repeated the full sequence.

  Minimal's 129 rows and 23 pairs remain, with a `complete` stamp value.
  - Dataverse created and removed the dependent addresses and auto-posts with those rows.
  - Each cleanup left recycle-bin entries (`deleteditemreference`) for the fixture IDs.
- `XrmToolsIntegration`, other solutions, the 2 pre-existing contacts and all other non-fixture records are unchanged (snapshot comparison).
- A temporary export confirmed that the stamp **value** is not part of the solution. The unpacked export is identical to `solution/src`.

### Limitations and open items

- **Allowance rules for system-maintained rows.** These rules refine "rows referenced by unrelated data". Each is value-checked and bound to the removed rows or the provisioning identity, and nothing is skipped: any row that matches no rule blocks cleanup. They remain a policy choice, open to review:
  - Fixed addresses 1–3 created by the provisioning identity.
  - Auto-posts, their feed index (`postregarding`) and their own post roles. Comments and likes on those posts block.
  - Recycle-bin entries created by the provisioning identity.

  Assumptions: `postregarding` is the removed row's own feed index (one row per regarding record, cascade-deleted with it), and a fixture-wall auto-post is created by SYSTEM, so the post rule cannot require the provisioning identity. Fixture-wall auto-posts are found with a page of 5,000; more fails closed.
- **No write retries.** PSDataverse never retries writes, and the scripts add none. A throttled or timed-out write is reported as rejected or ambiguous, and a re-run converges. Throttling behavior at volume is a milestone 6 measurement.
- **`createdon` drift cannot be repaired.** `overriddencreatedon` applies on create only. Verify reports it; fixing it requires removing and reprovisioning.
- **Transitions are tested offline only.** Demo ↔ Minimal plans are covered by Pester; live transitions belong to milestone 4B (*done*). Large cleanup with `BulkDelete` (D8) is not implemented.
- **Recycle-bin entries accumulate** with every cleanup in environments that have the recycle bin enabled. They are harmless to provisioning, but they are environment data the scripts do not remove.
- **The lifecycle harness snapshot** reads entire sample and account/contact tables. That suits this sandbox, not a large organization.
- **Minimum PSDataverse version** is still deferred (D10). 2.0.0-rc2 has every capability the default settings need.

## Milestone 4B: Demo, transitions and reference-check optimization

Milestone 4B provisioned Demo, exercised live Minimal ↔ Demo transitions, and rebuilt the foreign-reference check so that its cost no longer grows with the number of removed rows. It used the staged PSDataverse 2.0.0-rc2. Neither PSDataverse nor production Xrm Tools code was changed, and the schema is unchanged.

### Deliverables

- `scripts/EquipmentRental.Provisioning.psm1`: a rewritten foreign-reference check (grouped, joined, direct and scan strategies; paging cookies; cascade consequences; stricter allowances), a summary formatter and Read settings of 250 IDs per query (capped at 400).
- `Publish-` and `Remove-EquipmentRentalData.ps1`: print the strategy summary and record `foreignReferenceCheck` statistics in the run report.
- `settings/transitions.json`: a measured, opt-in settings file for dataset transitions. The built-in defaults are unchanged apart from `Read`.
- `tests/Invoke-EquipmentRentalLifecycle.ps1 -Scenario Transitions`: the eight-step live transition lifecycle.
- `tests/EquipmentRental.Provisioning.Tests.ps1`: reference-check tests against a simulated Web API that interprets FetchXML and OData queries, paging cookies, the `Prefer` header and rejected queries.

### Investigation

Read-only probes of the sandbox established the following.

**Relationships.** Removing accounts and contacts involves 341 relationships, but only 144 distinct referencing tables:

| Removed table | Relationships | Referencing tables |
| --- | ---: | ---: |
| account | 130 | 109 |
| contact | 142 | 118 |
| each custom sample table | 10–13 | — |

Cascade-on-delete behaviors: Cascade 184, RemoveLink 91, NoCascade 28, Restrict 16, plus 22 N:N relationships.

**The old design's real cost.** The 4A check sent one OData `In()` query per relationship per 50 IDs. For Standard that is about 13,100 queries, of which about 7,200 come from rentals and rental lines, which the earlier 14,000 estimate counted only partly. Fixture IDs are UUIDv5 hashes, so no ID-range predicate can replace the ID lists.

**Does cascade behavior warrant different strategies? No.** Every behavior harms either foreign data or the run:

| Behavior | Consequence |
| --- | --- |
| Cascade | Deletes the foreign row. |
| RemoveLink | Modifies the foreign row. |
| Restrict | Fails the delete midway through cleanup. |
| NoCascade | Leaves a dangling reference that silently reattaches when the deterministic ID is reused. |

Behavior is therefore used only to explain findings (the `Consequence` column), never to skip a relationship.

**Server-side joins.** A FetchXML query rooted at the referencing table, with up to 10 outer `link-entity` joins to account or contact and a root `or` filter of `entityname` conditions, returns exactly the rows that reference a scoped row:
- The account scope is `accountnumber like 'ER-A%'`; the contact scope is `emailaddress1 like '%@equipmentrental.example'`. Every core and generated key of all four datasets matches.
- Root lookups come back as `_x_value`; outer-link columns appear only when matched, as `alias.attr`.
- One query per referencing table replaces one query per relationship per ID chunk, and its count does not depend on how many rows are removed.
- Rows that reference retained scoped rows (for example Minimal's core records during Demo → Minimal) are ignored after classification.

**Exceptions to joins:**
- `sharepointdocument` (TableType Standard) rejects joins with 0x80040216.
- The elastic tables `msdyn_proactive_delivery`, `msdyn_personal_pin`, `msdyn_admin_pin` and `powerpagessiteaifeedback` reject them with 0x80041103.

Both accept OData `In()` queries, so they use the direct strategy. Any other rejection of a grouped query falls back to direct queries, and a failure there blocks the run.

**URL limits.** Dataverse accepted `In()` filters with 600 IDs (23.5 KB) and FetchXML `in` conditions with 450 IDs (28 KB). URLs are limited to about 32 KB. `Read.ChunkSize` now defaults to 250 and is capped at 400.

**A latent 4A defect.** `@Microsoft.Dynamics.CRM.morerecords` and the paging cookie are returned only when the request sends `Prefer: odata.include-annotations` naming them. The 4A fail-closed check on joined queries therefore could never fire.
- Nothing was missed in practice: at most 13 rows were involved.
- Every FetchXML query now sends the header.
- Grouped queries follow paging cookies. The cookie must be URL-decoded twice and XML-escaped.
- A full page without the annotation fails closed, as does a non-pageable joined query that reports more rows.
- A test removes the header and must fail.

**Metadata.** The unfiltered `EntityDefinitions` list is 396 KB. Table types are now read with `LogicalName eq … or …` filters of 100 names per request, and relationship metadata is read in parallel.

### Stronger protection

The milestone reviewed two cases that 4A allowed too broadly.

**Fixture addresses modified by others.** `customeraddress` rows 1–3 are created by Dataverse with the account or contact. The probe found all fixture addresses with both `createdby` and `modifiedby` equal to the provisioning application user.
- The rule now requires both.
- An address edited by anyone else, including SYSTEM, blocks cleanup, because that edit is user data the cascade would delete.

**Auto-posts unrelated to provisioning.** Fixture-wall auto-posts are created by SYSTEM, with `createdonbehalfby` set to the user whose action triggered them. Their text (`<pi id="Contact.Create.Post">`) mentions only that user.
- The `post` and `postrole` rules now require `source` = Auto Post, `createdonbehalfby` = the provisioning identity and a regarding row that is being removed.
- An auto-post triggered by another user's action (for example an assignment) blocks cleanup.
- Comments and likes on allowed posts still block.

The check refuses to classify rows without a verified user ID. Removals whose key falls outside the scope filters are reported as failures, never skipped.

### Reference-check benchmarks

These are read-only runs of the check alone, in a fresh process. Baseline is the 4A implementation (a snapshot copy) and New is this milestone's, both with default settings. Median of 3 iterations, except the Demo baselines with 2. Queries exclude metadata requests.

| Workload | Version | Median | Queries | HTTP requests | Response bytes | Allocated | Peak working set |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Minimal cleanup (129 rows) | Baseline | 20.6 s | 353 | 405 | 603 KB | 96.8 MB | 216 MB |
| | New | 5.4 s | 146 | 163 | 220 KB | 85.9 MB | 200 MB |
| | New, `Read.MaxDop` 16 | 3.0 s | 146 | 163 | 220 KB | 86.2 MB | — |
| Demo → Minimal (1,069 rows) | Baseline | 32.5 s | 667 | 719 | 1,279 KB | 365.9 MB | 223 MB |
| | New | 5.2 s | 146 | 163 | 640 KB | 369.1 MB | 216 MB |
| | New, `Read.MaxDop` 16 | 3.8 s | 146 | 163 | 640 KB | 388.3 MB | 220 MB |
| Demo cleanup (1,198 rows) | Baseline | 29.2 s | 677 | 729 | 1,433 KB | 410.9 MB | 226 MB |
| | New | 5.2 s | 146 | 163 | 646 KB | 381.7 MB | 216 MB |

How the new check resolved the 341 relationships:

| Strategy | Relationships | Queries |
| --- | ---: | ---: |
| Proven by the scan | 12 | — |
| Grouped | 318 | 133 |
| Joined | 5 | 5 |
| Direct | 6 | 6 |
| Comment and like checks | — | 2 |

That is 146 queries in total; with relationship and table-type metadata the check sends 163 HTTP requests.

Both versions reached identical conclusions on every workload: no blocking reference, no failure, and the same allowed rows. For Demo removals those were `deleteditemreference` 1,069, `post`, `postregarding` and `postrole` 127 each, and `customeraddress` 346. A paging check with the page size forced to 10 followed 16 cookie pages and returned the same 211 rows.

Observations:
- Time and query count no longer grow with the number of removed rows. The check is about 4× faster on Minimal and 6× faster on Demo, with half the response bytes.
- **Allocations did not improve.** They are dominated by per-row PowerShell work and PSDataverse response handling for the classified rows (1,891 rows for Demo), not by the number of queries. The peak working set stays around 215 MB. Streaming queries and single-pass `JsonDocument` parsing keep memory bounded, but per-row cost is the next optimization target.
- Read and write chunk sizes are now independent: `Read.ChunkSize` controls ID lists, while write stages keep their own settings.

### Lifecycle results

Run `20261228-170057`, default settings, 37 of 37 checks passed. A repeat with `settings/transitions.json` (run `20261228-171053`) also passed all 37 checks.

| Step | Result | Time (default / tuned) |
| --- | --- | ---: |
| 1. Verify Minimal | Stamp `complete` for minimal; Test passes | 7.3 / 7.2 s |
| 2. Minimal → Demo | The dry run plans 1,585 writes, including no row removals, 1,069 creates, 204 associations and 7 disassociations. The transition verifies and the stamp is `complete` for demo. | 8.1 + 58.0 / 8.8 + 42.4 s |
| 3. Verify Demo | Test passes against `data/manifests/demo.json` | 9.2 / 9.4 s |
| 4. Re-run | `unchanged`: 0 writes, no write stage, stamp not rewritten | 9.2 / 9.6 s |
| 5. Drift | A Demo-only rental and a shared core account were edited and one pair was disassociated. Test reports exactly those three; Publish repairs exactly 3 writes; Test passes. | 9.2 + 16.2 + 9.6 s |
| 6. Demo → Minimal | The dry run's removals equal the Demo-only rows of each table (1,069) and 204 pairs, and 57 shared rows are reconciled. The process was stopped when the rental delete stage started, leaving the stamp `incomplete` for minimal and making Test fail. The re-run converged with 495 remaining writes. | 16.0 + 80.3 + 58.6 / 12.5 + 34.6 + 27.0 s |
| 7. Verify | Test passes. A live scan finds exactly the Minimal IDs and 23 pairs and no Demo-only fixture rows. The 880 unrelated records are unchanged. | 7.1 s |
| 8. Back to Demo | Verified, with the stamp `complete` for demo and unrelated data unchanged | 57.7 + 9.6 / 41.2 + 9.8 s |

Before the final runs, two attempts stopped at step 5 because of harness assertion bugs (PowerShell's `-match` on arrays and argument-mode casts). Each time the sandbox was returned to Minimal with a normal `Publish-EquipmentRentalData.ps1 -Dataset minimal`, which also exercised the Demo → Minimal transition with drift present.

The lifecycle runs and the first Demo benchmarks accidentally used a module without the `Prefer` header: an ad-hoc mutation check had not restored it. The safety conclusions are unaffected:
- Every grouped query fails closed on a full page without the annotation, and none did.
- The joined queries returned at most 127 rows, far below a page.

The benchmarks and the offline suite were repeated with the restored module and gave identical results; the tables above use the repeat.

### Performance (Demo)

Whole-process phases for the Minimal → Demo transition (step 8) and the Demo → Minimal transition:

| Phase | Minimal → Demo, default | Minimal → Demo, tuned | Demo → Minimal, default | Demo → Minimal, tuned |
| --- | ---: | ---: | ---: | ---: |
| Generate and check manifest | 0.6 s | 0.7 s | 0.4 s | 0.5 s |
| Connect, target, solution | 3.8 s | 3.9 s | 3.7 s | 4.1 s |
| Scan (11 requests) | 2.4 s | 2.4 s | 3.6 s | 3.7 s |
| Foreign-reference check | — | — | 6.9 s | 3.9 s |
| Apply | 43.6 s | 27.2 s | 107.7 s | 33.5 s |
| Verification scan | 3.7 s | 3.7 s | 2.3 s | 2.4 s |
| **Total** | **57.2 s** | **41.2 s** | **126.2 s** | **49.8 s** |

Per-stage throughput:

| Stage | Rows | Default (rows/s) | Tuned (rows/s) |
| --- | ---: | ---: | ---: |
| Upsert accounts | 35 | 6.0 | 14.6 (chunk 10, dop 8) |
| Upsert contacts | 92 | 5.9 | 30.6 (chunk 10, dop 8) |
| Upsert equipment | 138 | 81 | 62 |
| Deferred primary contacts | 35 | 17 | 17 |
| Associate equipment–tag (Batch 50) | 204 | 28 | 32 |
| Upsert rentals | 238 | 106 | 102 |
| Upsert rental lines | 606 | 158 | 162 |
| States, rentals (Batch 50) | 209 | 93 | 92 |
| Disassociate (Request) | 204 | 8.1 | 29.8 (dop 16) |
| Delete rental lines | 570 | 15.5 | 61.1 (dop 16) |
| Delete rentals | 225 | 15.7 | 60.9 (dop 16) |
| Delete equipment | 130 | 15.4 | 58.3 (dop 16) |
| Delete contacts | 92 | 7.9 | 27.3 (dop 16) |
| Delete accounts | 35 | 8.4 | 23.1 (dop 16) |

Workload-specific tuning findings, kept out of the built-in defaults:
- **Account and contact upserts** are limited by server-side work per row, such as auto-posts, addresses and duplicate detection, not by payload size. Smaller chunks with more parallelism (10 × 8) were 2.4–5× faster than chunks of 100 × 4.
- **Deletes and disassociations** stay individual requests, so a row that is already gone still counts as done. Concurrency 16 made them 3.5–4× faster. Account and contact deletes stay slower because Dataverse cascades their addresses, posts and feed entries.
- **Custom-table upserts** already reach 100–160 rows/s with `UpsertMultiple` 100 × 4; the tuned file leaves them alone.
- **Reference queries** gain about 30–45% with `Read.MaxDop` 16.

These numbers come from one sandbox under light load. Higher concurrency spends the service-protection budget faster (6,000 requests per 5 minutes per user), which is why they are an opt-in file rather than defaults.

### Updated Standard estimate

This is a linear extrapolation from the measured per-stage rates. Standard has 38,488 rows (500 accounts, 1,500 contacts, 1,500 equipment, 10,000 rentals, 24,913 rental lines) and 2,297 pairs.

| Operation | Default settings | `settings/transitions.json` | Notes |
| --- | ---: | ---: | --- |
| Demo → Standard (about 37,300 creates, 2,100 associations, 8,200 states) | 13–15 min | 10–12 min | Rentals and lines take about 4 min at 100–160 rows/s; states about 1.5 min |
| Standard → Demo or cleanup (about 37,300 deletes, 2,100 disassociations) | about 45 min | about 12 min, if not throttled | Individual deletes are about 60 requests per second when tuned |
| Foreign-reference check for Standard removals | about 220 queries, 10–20 s | similar, about 30% faster | It was about 13,100 queries (about 13 min) with the 4A design |
| Re-run with nothing to do | about 1 min | about 1 min | The scan grows with the full custom tables |

The reference-check estimate: 133 grouped queries plus a few cookie pages for `customeraddress` and `deleteditemreference`. Joined and direct queries grow to about 45, at 250 IDs per query over about 460 accounts and 1,400 contacts. Comment and like checks grow to about 16, and metadata takes 18 requests.

The main uncertainty is throttling. A tuned Standard cleanup would send about 37,000 delete requests at roughly three times the sustained service-protection rate. PSDataverse paces requests, but rejected or ambiguous writes end the run. It is safe to re-run, but it may need several runs. Standard should be measured before the delete defaults or the D8 `BulkDelete` decision for Large are revisited.

### Sandbox modifications in milestone 4B

- **Read-only probes:** relationship and entity metadata; `post`, `postrole`, `postregarding`, `customeraddress` and `deleteditemreference` rows referencing fixture rows; and URL-length, join-rejection and paging probes. None of them wrote anything.
- **Demo data provisioned:** 1,198 rows and 220 pairs, with a `complete` stamp. Minimal's 129 rows are a subset of them.
- **Fixture writes:**
  - Six Minimal → Demo transitions (lifecycle steps 2 and 8) and five Demo → Minimal transitions: two resets after harness failures, two in lifecycle steps 6, and one tuned run.
  - Two partial lifecycle runs.
  - Drift edits to fixture rows, each repaired.
  - One deliberately interrupted transition per lifecycle run, each recovered.
- **Recycle-bin entries** (`deleteditemreference`) for deleted fixture IDs accumulated with every Demo → Minimal transition: 1,069 per transition.
- **Untouched:** `XrmToolsIntegration`, other solutions, the 2 pre-existing contacts and all other non-fixture records. The 880-record snapshot was identical at steps 7 and 8 of both lifecycle runs. No schema, solution, environment setting or publish operation was changed or run.

### Limitations and open items

- **Allowance assumptions.** `postregarding` is the removed row's own feed index. Fixture-wall auto-posts are created by SYSTEM on behalf of the triggering user. Any edit of a fixture address by anyone else blocks cleanup, which may be strict for environments with address-sync plugins.
- **Scope filters are part of the safety argument.** Account and contact keys must keep the `ER-A` prefix and the `@equipmentrental.example` domain. A removal outside the scope fails the check, and an offline test checks every key of all four datasets.
- **Allocations** of the reference check scale with the number of classified referencing rows (about 370 MB for Demo removals).
- **Throttling at Standard volume** has not been measured; see the estimate above.
- **The harness requires Minimal at the start** of the Transitions scenario and is not resumable. After a failure, return to Minimal with `Publish-EquipmentRentalData.ps1 -Dataset minimal`.
- **Recycle-bin entries accumulate**; they are environment data the scripts do not remove.
- **Minimum PSDataverse version** is still deferred (D10).

## Decisions

All decisions were approved; amendments from the approval are in bold.

| # | Decision | Outcome |
| --- | --- | --- |
| D1 | Which solution holds the sample schema | A new unmanaged solution **`EquipmentRental`** (publisher `xrmt`). Keep `XrmToolsIntegration` for test-only components, such as future plugin registrations, or retire it. |
| D2 | Data model as proposed: 6 custom tables, 2 custom account columns, no image/file columns | Approved |
| D3 | Generator in the sample plus committed manifests; generated NDJSON not committed | Approved, **with a deterministic, streaming PowerShell generator instead of C#** |
| D4 | Dataset sizes and semantics (core shared, volume nested by identity, transitions for switching) | Approved, **with safe transitions defined in both directions** |
| D5 | Where Large lives | Provision Standard first, measure storage and throughput, then decide between this sandbox and a dedicated performance environment |
| D6 | A second, read-only application user for tests, with an `Equipment Rental Reader` role shipped in the solution | Approved (needs an app registration and a write to create the application user) |
| D7 | Environment identity in Git | Move the sandbox URL and organization ID out of `LiveSettings.cs` into required user-scope variables (`XRMTOOLS_TEST_URL`, `XRMTOOLS_TEST_ORGANIZATION_ID`). The sample commits `xrmtools.template.json`; the real `xrmtools.json` is git-ignored. |
| D8 | Large reset and Large → smaller transitions via a scoped asynchronous `BulkDelete` on sample-owned custom tables | Allowed only with an explicit `-AllowBulkDelete` switch and organization verification |
| D9 | Power Fx formula column | **On the [future coverage roadmap](#future-coverage-roadmap)** |
| D10 | Upstream PSDataverse improvements | **Streaming bulk operations and retry are being implemented in PSDataverse; the sample relies on them and does not duplicate them.** Scoped `Clear-DataverseTable` remains unused here. |
| — | Minimum PSDataverse version | **Deferred** until the upstream improvements are released |
| — | Ownership collisions | **Detected before any overwrite or delete**; see [Ownership and collision detection](#ownership-and-collision-detection) |
