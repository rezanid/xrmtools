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

Provisioning datasets with PSDataverse and the live test integration follow in later milestones; see
[`docs/cli-v3/phase-2b-2c-design.md`](../../docs/cli-v3/phase-2b-2c-design.md).

## Requirements

- PowerShell 7.5 or later.
- Pester 5 to run the tests: `Install-PSResource Pester -Scope CurrentUser`.
- For the solution only:
  - .NET SDK, to build `solution/EquipmentRental.cdsproj`.
  - PAC CLI (`dotnet tool install --global Microsoft.PowerApps.CLI.Tool`), used offline by the sync script to unpack exports.
  - PSDataverse 2.0 or later, for the scripts that talk to Dataverse.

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
  solution/
    EquipmentRental.cdsproj   Builds the unmanaged and managed solution packages
    src/                      Unpacked solution: the reviewed source of truth for the schema
  tests/
    EquipmentRental.Data.Tests.ps1    Pester tests
    Measure-EquipmentRentalData.ps1   Time and memory measurements
    Test-EquipmentRentalSchema.ps1    Read-only check of live metadata against the generator
    Invoke-EquipmentRentalSpike.ps1   Checks provisioning assumptions with temporary rows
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
invariants, dataset transitions, ownership classification and validation of invalid core data. They take about
30 seconds. Large is verified separately because it takes about 45 seconds:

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
