# Equipment Rental reference application

Equipment Rental is a small, realistic Dataverse application used by Xrm Tools for deterministic integration and
performance testing, documentation, tutorials and demonstrations. A rental company lends equipment from
several locations to business (Account) and private (Contact) customers. Each rental has one or more lines, and
equipment is grouped into a category hierarchy and labelled with tags.

The sample has two independent halves:

- The **offline data generator** is pure PowerShell. It needs no Dataverse connection, credentials, .NET SDK or extra
  modules.
- The **Dataverse solution** `EquipmentRental` (publisher `XrmTools`, prefix `xrmt`) is source-controlled under
  `solution/` and builds offline. Scripts create, export, deploy and verify it in an environment.
- **Provisioning** writes a generated dataset into an environment with PSDataverse, verifies it against the committed
  manifest and removes it again, touching nothing outside the fixture.

The live test integration follows in a later milestone; see
[`docs/cli-v3/phase-2b-2c-design.md`](../../docs/cli-v3/phase-2b-2c-design.md).

## Requirements

- PowerShell 7.5 or later.
- Pester 5 to run the tests: `Install-PSResource Pester -Scope CurrentUser`.
- For the solution only:
  - .NET SDK, to build `solution/EquipmentRental.cdsproj`.
  - PAC CLI (`dotnet tool install --global Microsoft.PowerApps.CLI.Tool`), used offline by the sync script to unpack exports.
  - PSDataverse 2.0 or later, for the scripts that talk to Dataverse.
- For provisioning: a PSDataverse build selected explicitly with `-PSDataverseModulePath` (or
  `-UseInstalledPSDataverse`). The default settings use its streaming `Invoke-DataverseUpsertMultiple`; see
  [Provisioning data](#provisioning-data).

## Layout

```text
samples/EquipmentRental/
  data/
    datasets.json          Seed, as-of instant and per-table totals for each dataset
    core/*.json            Hand-written records with intentional edge cases (part of every dataset)
    manifests/*.json       Committed verification manifests: row counts, SHA-256 per file and aggregates
  scripts/
    EquipmentRental.Data.psm1    Generator, transition planner and ownership classifier
    New-EquipmentRentalData.ps1  Command-line entry point
    EquipmentRental.Target.psm1  Fail-closed target verification and Web API helper
    New-EquipmentRentalSchema.ps1       Idempotent schema bootstrap (metadata Web API)
    Sync-EquipmentRentalSolution.ps1    Export from an environment and unpack into solution/src
    Deploy-EquipmentRentalSolution.ps1  Build and import into an environment
    EquipmentRental.Provisioning.psm1   Provisioning engine: scan, plan, stages, verification, stamp
    Publish-EquipmentRentalData.ps1     Provision a dataset (dry run with -WhatIf)
    Test-EquipmentRentalData.ps1        Read-only verification of a provisioned dataset
    Remove-EquipmentRentalData.ps1      Remove the fixture (dry run with -WhatIf)
  solution/
    EquipmentRental.cdsproj   Builds the unmanaged and managed solution packages
    src/                      Unpacked solution: the reviewed source of truth for the schema
  tests/
    EquipmentRental.Data.Tests.ps1    Pester tests for the generator
    EquipmentRental.Provisioning.Tests.ps1  Offline Pester tests for provisioning
    Measure-EquipmentRentalData.ps1   Time and memory measurements
    Test-EquipmentRentalSchema.ps1    Read-only check of live metadata against the generator
    Invoke-EquipmentRentalSpike.ps1   Checks provisioning assumptions with temporary rows
    Invoke-EquipmentRentalLifecycle.ps1  Live Minimal lifecycle: provision, verify, re-run, interrupt, clean up
  artifacts/               Generated output and solution exports (git-ignored)
```

## Generating data

```powershell
# Demo dataset into samples/EquipmentRental/artifacts/data/demo
pwsh ./samples/EquipmentRental/scripts/New-EquipmentRentalData.ps1 -Dataset demo

# Every dataset, failing if any output differs from its committed manifest
pwsh ./samples/EquipmentRental/scripts/New-EquipmentRentalData.ps1 -Dataset all -Check

# After an intentional change to core data, word lists or generation rules
pwsh ./samples/EquipmentRental/scripts/New-EquipmentRentalData.ps1 -Dataset all -UpdateManifest
```

Each dataset directory contains one NDJSON file per table and a `manifest.json`:

| File | Content |
| --- | --- |
| `xrmt_equipmentcategory.ndjson` | Category hierarchy (self-referencing parent) |
| `xrmt_location.ndjson` | Pickup and return locations |
| `xrmt_tag.ndjson` | Tags |
| `account.ndjson` | Business customers |
| `contact.ndjson` | Private customers and account contacts |
| `xrmt_equipment.ndjson` | Equipment with category and home location |
| `xrmt_equipment_tag.ndjson` | Equipment–tag associations (N:N) |
| `xrmt_rental.ndjson` | Rentals with an Account or Contact customer |
| `xrmt_rentalline.ndjson` | Rental lines |

Rows use Web API column names: lookups appear as `_<column>_value` (customer lookups also carry
`@Microsoft.Dynamics.CRM.lookuplogicalname`), choices are option values, money values use two decimal places and
date-times are UTC. Every column is present, with explicit nulls. Calculated and rollup columns are not emitted;
Dataverse computes them. The stored `xrmt_totalamount` on a rental equals the sum of its line totals.

## Datasets

| Dataset | Rentals | Rental lines | Equipment | Accounts | Contacts | All rows | Typical generation |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `minimal` | 25 | 53 | 20 | 5 | 8 | 152 | 0.4 s |
| `demo` | 250 | 623 | 150 | 40 | 100 | 1,418 | 0.6 s |
| `standard` | 10,000 | 24,913 | 1,500 | 500 | 1,500 | 40,785 | 6 s |
| `large` | 100,000 | 249,778 | 8,000 | 4,000 | 12,000 | 386,006 | 45 s |

Every dataset contains all core records, so edge cases are always present. Generated rows are nested by
identity: `R-000001` has the same ID, dates, status and line count in every dataset that contains it. Values
drawn from reference pools (customer, locations, equipment, rates and therefore totals) differ between datasets
because the pools differ in size. Switching datasets is therefore an upsert of the target followed by removal of
rows the target does not contain.

## Determinism

- **IDs** are UUIDv5 values over the sample namespace `50f1ba4f-830b-5a99-bb7a-185f516b0558` and the name
  `<table>:<natural key>`, for example `xrmt_rental:R-000001`. Any tool can recompute them, so provisioning is
  idempotent and fixture rows are recognisable.
- **Random values** come from SHA-256 over the seed, a per-record stream name and a counter. There is no
  `System.Random`, no clock and no culture dependence. Output is byte-identical on every machine.
- **Dates** are fixed relative to the as-of instant `2026-01-01T00:00:00Z`, so rentals are not reclassified as
  time passes. A generated due time is the pickup time plus whole days, so day counts are the same in every time
  zone.
- **Files** are UTF-8 without BOM with LF line endings.

## Edge cases in the core data

- A three-level category hierarchy and two categories that share the name "Drills".
- Locations with Japanese and Arabic names and a negative longitude, plus a location nothing references.
- Tags with non-ASCII and wildcard-like characters (`Café ☕`, `50%_off`).
- An inactive, unreferenced account; a contact whose parent is another contact; an unreferenced contact.
- Equipment with a 200-character name, leading and trailing spaces, an apostrophe in the asset tag, SQL keyword
  names (`EQ-SELECT`, `EQ-ORDER`), retired and in-maintenance items, and equipment that was never rented.
- Rentals crossing the European and US daylight-saving changes, the year boundary and the 2024 leap day; a draft
  rental without lines; cancelled, reserved and on-rent rentals; a same-day rental with a zero total; and notes
  containing SQL-like text.

## Tests

```powershell
Invoke-Pester -Path ./samples/EquipmentRental/tests
```

The tests cover deterministic IDs (including an RFC 9562 test vector), byte-identical regeneration under a
different culture, the committed manifests, referential integrity, key uniqueness, calculations, status and date
invariants, dataset transitions, ownership classification and validation of invalid core data. The provisioning
tests cover settings, explicit PSDataverse selection, write payloads, plans, stage order, Demo ↔ Minimal
transitions, failure accounting with mocked PSDataverse commands, the fixture stamp and manifest verification,
using environments simulated from generated rows. Together they take about 50 seconds. Large is verified
separately because it takes about 45 seconds:

```powershell
pwsh ./samples/EquipmentRental/tests/Measure-EquipmentRentalData.ps1
```

The measurement script runs each dataset in a fresh process, checks the output against its manifest and reports
median time, throughput, peak working set and allocations.

## Dataverse solution

The solution builds offline, with no credentials:

```powershell
dotnet build ./samples/EquipmentRental/solution/EquipmentRental.cdsproj -c Release
# -> solution/bin/Release/EquipmentRental.zip and EquipmentRental_managed.zip
```

### Targeting an environment

Every script that talks to Dataverse needs the environment URL and the expected organization ID. It stops before
doing anything when either does not match the environment it reaches. Supply them as parameters
(`-EnvironmentUrl`, `-OrganizationId`) or as the user-scope variables `XRMTOOLS_TEST_URL` and
`XRMTOOLS_TEST_ORGANIZATION_ID`. Nothing environment-specific is stored in the repository.

The scripts authenticate as an application user from `XRMTOOLS_TEST_CLIENT_ID`, `XRMTOOLS_TEST_TENANT_ID` and
`XRMTOOLS_TEST_CLIENT_SECRET`, read from the process or user environment. They use a private PSDataverse connection
and never print, persist or pass the secret on a command line. Scripts that write to Dataverse support `-WhatIf`
and ask for confirmation unless `-Confirm:$false` is given. The publisher `XrmTools` (prefix `xrmt`, choice value
prefix 12881) must already exist in the environment.

```powershell
$target = @{ EnvironmentUrl = 'https://<org>.crm.dynamics.com/'; OrganizationId = '<organization id>' }

# Import the source-controlled solution (builds first), publish its tables and wait for alternate keys
./samples/EquipmentRental/scripts/Deploy-EquipmentRentalSolution.ps1 @target

# Read-only: compare live metadata with the generator and the design (exit code 1 on any difference)
./samples/EquipmentRental/tests/Test-EquipmentRentalSchema.ps1 @target
```

### Changing the schema

The schema is edited in a development environment and brought back into source control:

```powershell
# Create or update the schema through the metadata Web API. Idempotent; -WhatIf lists what would change.
./samples/EquipmentRental/scripts/New-EquipmentRentalSchema.ps1 @target

# Export the solution and unpack it into solution/src for review
./samples/EquipmentRental/scripts/Sync-EquipmentRentalSolution.ps1 @target

# Or unpack elsewhere, to compare an environment with source control
./samples/EquipmentRental/scripts/Sync-EquipmentRentalSolution.ps1 @target -OutputFolder $env:TEMP/er-check
```

Changes may also be made in the maker portal, inside the `EquipmentRental` solution, and then synced. When the
schema changes, update `scripts/EquipmentRental.Data.psm1` to match and run `Test-EquipmentRentalSchema.ps1`.

`tests/Invoke-EquipmentRentalSpike.ps1` checks the assumptions that data provisioning relies on, such as upserts
with deterministic IDs, `overriddencreatedon`, state changes, calculated columns and cascades. It writes only
temporary rows whose keys contain `SPIKE` and deletes them again.

## Provisioning data

Provisioning writes a generated dataset into an environment that has the `EquipmentRental` solution, and only
ever touches **fixture rows**: rows whose ID is the deterministic ID of their natural key. Every other row, including
existing accounts and contacts, is left alone.

```powershell
$target = @{ EnvironmentUrl = 'https://<org>.crm.dynamics.com/'; OrganizationId = '<organization id>'; PSDataverseModulePath = '<path to PSDataverse.psd1 or its folder>' }

# Dry run: generate, verify the target, scan and print the plan and stages. Sends GET requests only.
./samples/EquipmentRental/scripts/Publish-EquipmentRentalData.ps1 @target -Dataset minimal -WhatIf

# Provision and verify. Re-running converges and writes nothing when the environment already matches.
./samples/EquipmentRental/scripts/Publish-EquipmentRentalData.ps1 @target -Dataset minimal -Confirm:$false -ReportPath ./run.json

# Read-only verification: rows, lookups, states, pairs, createdon, manifest aggregates and the stamp.
./samples/EquipmentRental/scripts/Test-EquipmentRentalData.ps1 @target -Dataset minimal

# Remove every fixture row and pair, and the stamp (dry run with -WhatIf).
./samples/EquipmentRental/scripts/Remove-EquipmentRentalData.ps1 @target -Confirm:$false
```

What a run does:

1. **Generate** the dataset offline and refuse to continue unless it matches the committed manifest.
2. **Select PSDataverse explicitly.** `-PSDataverseModulePath` loads that build; `-UseInstalledPSDataverse` uses the
   installed module. There is no fallback. The run reports the version and checks, from command metadata, that the
   build has the capabilities the settings need (for example a pipeline-bound `Invoke-DataverseUpsertMultiple`).
   Use a new PowerShell process to switch builds.
3. **Verify the target**: organization ID and URL, the `XrmTools` publisher, the `EquipmentRental` solution and the
   `xrmt_FixtureStamp` environment variable definition. Navigation properties are read from live metadata.
4. **Guard** (read-only). Scan the sample tables and classify every candidate row as Fixture, Conflict or Foreign.
   A conflict (a row using a fixture key or ID that is not a fixture row) stops the run. If rows would be removed,
   every 1:N and N:N relationship of those tables is queried (about 340 relationships for accounts and contacts).
   A row outside the fixture that references one of them stops the run, and so does a query that fails or a result
   that does not fit in one page. Nothing is skipped. The only exceptions are rows Dataverse creates and maintains
   itself, each checked by value:
   - Fixed addresses 1–3 (`customeraddress`) created by the provisioning identity.
   - Activity feed auto-posts (`post` with source Auto Post) on a removed row's wall. Comments and likes on those
     posts still block.
   - Recycle-bin entries (`deleteditemreference`) created by the provisioning identity.
   - The feed index of a removed row (`postregarding`), and post roles (`postrole`) whose post is an auto-post on a
     removed row's wall.

   `postregarding`, `postrole` and `subscriptionmanuallytrackedobject` refuse direct queries, so they are checked
   with a FetchXML join from the account or contact. Any Outlook tracking row
   (`subscriptionmanuallytrackedobject`), mention, manual post, extra address, activity, note or other user's
   recycle-bin entry blocks the delete.
5. **Write in dependency order**, streaming rows from the dataset files:
   - Categories (parents first), locations, tags, accounts, contacts (parents first) and equipment.
   - Account primary contacts, then equipment–tag associations (only missing pairs).
   - Rentals, then rental lines.
   - Lookups that must become empty (`DELETE …/$ref`), then inactive states.
   - Removed pairs and rows, children first.

   Dataverse rejects inactive states and null `@odata.bind` values in upserts, so neither is ever sent there.
   `overriddencreatedon` is sent on create only, and calculated columns are never written.
6. **Verify, then stamp.** Re-scan, and compare with the dataset and the manifest. The `xrmt_FixtureStamp` value
   is marked `incomplete` before the first write and `complete` only after verification passes.

**Recovery.** A failed stage stops the run, and so does an interruption. Rerunning the same command then
re-reads the target and finishes the remaining work: every write is an ID-addressed upsert, a diffed association
or a fixture-owned delete. Items whose outcome is unknown (timeouts, cancellation) are reported as ambiguous and
resolved by that re-read. They are never blindly re-sent. The stamp stays `incomplete` until a run verifies.

**Cleanup** is fixture-scoped. It sets the stamp to `removing`, deletes fixture rows children first, counts rows
that are already gone as removed, verifies that none remain and then deletes the stamp value. It never uses
`Clear-DataverseTable` or `BulkDelete`.

### Settings

Transport, chunk size and concurrency can be set per table and operation in a JSON file passed with
`-SettingsPath`. Table settings override `defaults`, which override the built-in values below:

```json
{
  "defaults": { "Upsert": { "ChunkSize": 200 } },
  "tables": {
    "xrmt_rentalline": { "Upsert": { "Transport": "Batch", "ChunkSize": 50, "MaxDop": 2 } },
    "xrmt_equipment_tag": { "Associate": { "ChunkSize": 25 } }
  }
}
```

| Operation | Default | Transports | Used for |
| --- | --- | --- | --- |
| `Upsert` | `UpsertMultiple`, 100, 4 | `UpsertMultiple`, `Batch`, `Request` | Creating and updating rows |
| `Update` | `Batch`, 50, 4 | `UpdateMultiple`, `Batch`, `Request` | Primary contacts and inactive states |
| `ClearLookup` | `Batch`, 50, 4 | `Batch`, `Request` | `DELETE …/$ref` |
| `Associate` | `Batch`, 50, 4 | `Batch`, `Request` | Equipment–tag pairs |
| `Disassociate` | `Request`, 1, 4 | `Batch`, `Request` | Removed pairs |
| `Delete` | `Request`, 1, 4 | `Batch`, `Request` | Removed rows |
| `Read` | `Request`, 50, 8 | `Request` | IDs per query in the scan and the foreign-reference check |

`UpsertMultiple` and `UpdateMultiple` stream rows into PSDataverse's bulk commands. `Batch` sends `$batch` change
sets of `ChunkSize` operations through `Invoke-DataverseRequest`, and `Request` sends individual requests.
Deletes default to individual requests, because inside a change set one row that is already gone would roll back
the whole set. Chunking, concurrency and throttling are PSDataverse's; the scripts add no retry loop of their own.

### Lifecycle check

`tests/Invoke-EquipmentRentalLifecycle.ps1` exercises the whole lifecycle against an empty fixture:

1. Dry run.
2. Provision.
3. Verify.
4. Idempotent re-run, plus a repaired drifted row.
5. An interrupted run (the process is stopped mid-provisioning) and its recovery.
6. Cleanup.
7. Reprovisioning.

It also checks that non-fixture accounts and contacts, foreign custom-table rows and solutions are unchanged.
Each step runs in its own process and writes a log and a JSON report under `artifacts/lifecycle/<timestamp>`. The
harness stops at the first failed phase and must start from an empty fixture; if Minimal is already provisioned,
run `Remove-EquipmentRentalData.ps1` first. It leaves Minimal provisioned.

```powershell
./samples/EquipmentRental/tests/Invoke-EquipmentRentalLifecycle.ps1 -EnvironmentUrl '<url>' -OrganizationId '<id>' -PSDataverseModulePath '<path>'
```

Typical Minimal timings in the development sandbox are about 27 s to provision (178 writes, of which about 15 s
is writing), 7 s to verify or re-run with nothing to do, and 45–50 s to clean up (21 s of which is the
foreign-reference check).
