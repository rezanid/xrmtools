# Equipment Rental reference application

Equipment Rental is a small, realistic Dataverse application used by Xrm Tools for deterministic integration and
performance testing, documentation, tutorials and demonstrations. A rental company lends equipment from
several locations to business (Account) and private (Contact) customers. Each rental has one or more lines, and
equipment is grouped into a category hierarchy and labelled with tags.

This milestone contains the **offline data generator** only. The Dataverse solution, provisioning with
PSDataverse and the live test integration follow in later milestones; see
[`docs/cli-v3/phase-2b-2c-design.md`](../../docs/cli-v3/phase-2b-2c-design.md).

Generation is pure PowerShell. It needs no Dataverse connection, credentials, .NET SDK or extra modules.

## Requirements

- PowerShell 7.5 or later.
- Pester 5 to run the tests: `Install-PSResource Pester -Scope CurrentUser`.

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
  tests/
    EquipmentRental.Data.Tests.ps1    Pester tests
    Measure-EquipmentRentalData.ps1   Time and memory measurements
  artifacts/               Generated output (git-ignored)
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
