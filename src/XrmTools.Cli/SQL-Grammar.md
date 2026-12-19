# Dataverse SQL grammar

Xrm Tools accepts one read-only query per `.xsql` file or editor selection. The Visual Studio editor, `xrmtools sql`, and the SQL plugin generator share this dialect. Execution translates the query to FetchXML and sends it to Dataverse.

## Syntax

In the grammar below, `[ … ]` marks optional syntax, `{ … }` marks repetition, and quoted punctuation is literal.

```text
query      = SELECT [ DISTINCT ] [ TOP (n | "(" n ")") ] projection { "," projection }
             FROM source { join } [ WHERE filter ]
             [ GROUP BY column { "," column } ]
             [ HAVING having-filter ]
             [ ORDER BY sort { "," sort } ] [ ";" ]
projection = column [ AS name ] | COUNT "(" ("*" | [ DISTINCT ] column) ")" AS name
           | (SUM | AVG | MIN | MAX) "(" column ")" AS name
source     = [ dbo "." ] name [ AS name ]
join       = (JOIN | INNER JOIN | LEFT [ OUTER ] JOIN) source
             ON qualified-column "=" qualified-column
column     = [ name "." ] name
qualified-column = name "." name
sort       = column [ ASC | DESC ]
filter     = and-group { OR and-group }
and-group  = term { AND term }
term       = "(" filter ")" | [ NOT ] EXISTS "(" existence-query ")" | column predicate | relative-date
predicate  = ("=" | "<>" | "!=" | ">" | ">=" | "<" | "<=") (operand | column)
           | IS [ NOT ] NULL
           | [ NOT ] BETWEEN operand AND operand
           | [ NOT ] IN "(" operand { "," operand } ")"
           | [ NOT ] LIKE (string | parameter)
operand    = string | number | parameter
existence-query = SELECT 1 FROM source AS alias
                  WHERE qualified-column "=" qualified-column [ AND inner-filter ]
inner-filter = inner-and-group { OR inner-and-group }
inner-and-group = inner-term { AND inner-term }
inner-term = "(" inner-filter ")" | column predicate | relative-date
relative-date = (TODAY | YESTERDAY) "(" column ")"
              | (LAST_X_DAYS | NEXT_X_DAYS) "(" column "," (integer | parameter) ")"
aggregate-reference = alias | selected-aggregate-expression
having-filter = having-and-group { OR having-and-group }
having-and-group = having-term { AND having-term }
having-term = "(" having-filter ")" | aggregate-reference aggregate-test
aggregate-test = ("=" | "<>" | "!=" | ">" | ">=" | "<" | "<=") (number | parameter)
               | IS [ NOT ] NULL
```

- **Names and literals.** Keywords and names are case-insensitive. Use Dataverse logical names and write aliases with `AS`. Names start with an ASCII letter or underscore, followed by ASCII letters, digits, or underscores. Brackets and double quotes can quote names, as in `[name]` and `"name"`. Strings use single quotes with doubled apostrophes, as in `'O''Brien'`. The `N'…'` spelling also works. Numbers support an optional minus sign and an optional decimal fraction. Comments use `--` or `/* … */`, including nested block comments.
- **Source prefix.** `dbo.` is optional on tables in `FROM` and `JOIN`, and `dbo` is the only accepted schema prefix. The translator uses the Dataverse logical table name in FetchXML. For columns, use the table name or its alias as the qualifier, as in `account.name` or `a.name`.
- **Predicates.** `AND` binds before `OR`. Parenthesized filters can nest up to 64 levels. `LIKE` and `NOT LIKE` take a complete FetchXML pattern, such as `'Test%'`. A list must contain at least one operand. Null comparisons use `IS NULL` or `IS NOT NULL`. The translator adds a null check inside each negated comparison so an unmatched `LEFT JOIN` row can still qualify through a separate `OR` branch. [FetchXML operators][operators]
- **Column comparisons.** The six ordinary comparison operators can compare two same-type columns on the same `FROM` row, for example `c.createdon <= c.modifiedon`. They translate to FetchXML `valueof` and execute in Dataverse. Memo and unsupported types, cross-table comparisons, and comparisons on joined or EXISTS child tables are not supported. Use `IS NULL` or `IS NOT NULL` for explicit null checks; Dataverse's behavior for null operands in `valueof` comparisons requires live verification. [FetchXML column comparisons][valueof]
- **Relative dates.** `TODAY`, `YESTERDAY`, `LAST_X_DAYS`, and `NEXT_X_DAYS` accept a DateTime column, including joined columns and child columns in supported existence predicates. The latter two also take a signed 64-bit integer literal or parameter. They emit native FetchXML operators; Dataverse evaluates the date boundaries, including for Date Only columns, at execution time. Dataverse's accepted count range and boundary behavior require live verification. [FetchXML operators][operators]
- **Existence predicates.** `EXISTS` and `NOT EXISTS` accept one explicitly aliased child table and one direct lookup correlation to the outer `FROM` table. Write the correlation as an equality in either column order, followed by optional child-only predicates joined with `AND`; child predicates may use normal `AND`/`OR` groups. The translator and generated plugin helpers use FetchXML `any`/`not any` link types, which filter parent rows without multiplying them for duplicate children. Inner aliases must differ from outer aliases. Nested existence queries, child joins, other subquery projections or clauses, correlations in `OR` branches, and correlations to outer joined tables are unsupported. Aggregate queries do not support existence predicates yet.
- **Ranges.** `BETWEEN` includes both endpoints on numeric and date/time columns. `NOT BETWEEN` matches values strictly below the lower endpoint or strictly above the upper endpoint. Use `OR column IS NULL` to also keep nulls.
- **Parameters.** Use `@name` wherever the grammar accepts a parameter. Each parameter binds one typed value, including when used inside a list. A name can recur where the inferred types agree. Supply CLI values with repeatable flags such as `--param state=1 --param "pattern=Test Account%"`. Omit the `@` in the flag. Visual Studio prompts for values on **Execute**, **Explain**, and **View FetchXML**. Validation can check a template before values are supplied, and without an environment it checks syntax and qualifier scope.

## Metadata and result rules

| Area | Behavior |
| --- | --- |
| Types | Projection supports String, Memo, GUID, Integer, BigInt, Decimal, Money, Double, Boolean, DateTime, and single-valued Choice, State, and Status. Filter text with string operands, GUIDs with quoted GUIDs or parameters in equality or list predicates, and choices with numeric values. Boolean filters take `0` or `1` with `=`, `<>`, or `!=`. Boolean parameters also accept `true` and `false`. The binder checks types, and Dataverse evaluates the resulting conditions. |
| Joins | Up to 15 joins over direct Dataverse lookup relationships. Each `ON` connects the new table to the `FROM` table or an earlier `INNER JOIN` source. Give each source a unique name or alias, qualify every column reference, and project at least one `FROM` column. Result column names must be unique. For a `LEFT JOIN`, `WHERE` filters the joined result. To find unmatched rows, use `WHERE alias.primarykey IS NULL` with the actual logical key name. Missing values appear as `<NULL>` in the grid and `null` in CLI JSON. |
| DISTINCT | `SELECT DISTINCT` removes duplicate projected tuples, including across joins. It cannot be combined with aggregation or grouping. Memo columns and String columns whose maximum length is unknown or exceeds 2,000 characters are rejected because FetchXML may truncate text. Explicit ordering must reference selected source columns. For queries without `TOP`, remaining projected columns are added to the order to make paging deterministic; primary keys are not added unless selected. FetchXML does not automatically return primary keys for distinct results, so select them explicitly if needed. |
| Grouping and aggregates | Aggregation supports a single table. `COUNT(*)` counts rows and needs primary-key metadata. `COUNT(column)` counts non-null values. `SUM` and `AVG` accept numeric columns. `MIN` and `MAX` accept numeric and DateTime columns. Each function requires an `AS` alias. With `GROUP BY`, project every grouped column and group every ordinary projection. Memo and DateTime cannot be grouped. Aggregate ordering accepts a grouped column or a `SELECT` alias. Dataverse caps aggregation at 50,000 input rows. A selective `WHERE` can reduce the input. [FetchXML aggregation][aggregation] |
| Ordering and paging | `ASC` is the default. For regular queries, sort by source columns, qualifying them when joins are present. Memo cannot be sorted. Choice values sort by their stored numbers. `TOP` accepts a literal whole number from 1 to 5,000 on nonaggregate queries. Omitting `TOP` enables paging, and joined queries add key tie-breakers. A single one-to-many inner join can page from the many side when the requested sort permits it. Generated plugin helpers keep the `FROM` table as the SDK entity root. Without a paging cookie, execution reports when it reaches Dataverse's 50,000-row simple paging limit. [FetchXML ordering][ordering] · [FetchXML paging][paging] |

**Date and time.** Use quoted ISO 8601 literals or parameters in comparisons and ranges. Xrm Tools uses the column's Dataverse [date and time behavior][date-behavior] to interpret the operand.

| Column behavior | Value example | Generated C# parameter |
| --- | --- | --- |
| User Local | `2026-03-01T01:00:00+01:00` or `2026-03-01T00:00:00Z`. Xrm Tools sends the UTC instant. | `DateTimeOffset` |
| Date Only | `2026-03-01` | `DateTime` at midnight with `Kind.Unspecified` |
| Time Zone Independent | `2026-03-01T08:30:00` | `DateTime` with `Kind.Unspecified` |

For a half-open date/time window, write `createdon >= @start AND createdon < @end`. For an inclusive date range, use `birthdate BETWEEN '2000-01-01' AND '2000-12-31'` on a Date Only column.

**Aggregate results.** Dataverse aggregates non-null inputs. `COUNT(DISTINCT column)` counts unique non-null values in each group and takes one column. The SQL editor and CLI preserve the values Dataverse returns, including integer averages and a zero sum when a group has only null values. Missing aggregate values appear as `<NULL>` in the grid and `null` in CLI JSON. [FetchXML aggregation][aggregation]

**Filtering aggregate results.** `HAVING` tests aggregates already in `SELECT`. Use an alias or repeat the aggregate expression. Compare numeric aggregates with numbers or typed parameters, or use `IS NULL` and `IS NOT NULL` on any aggregate. Combine conditions with `AND` and `OR`. `AND` binds first, and parentheses allow up to 64 nested groups. Filtering happens locally after Dataverse aggregates. An editor page can have zero matches while more pages are available. **View FetchXML** shows the Dataverse request with a comment about the local filter. **Explain** shows the full plan. For CLI queries with `HAVING`, use `sql explain` in place of `sql translate --to fetchxml`.

**Completing joins.** After typing `JOIN`, completion ranks tables directly related to the root or an earlier inner-joined table first. For a table with one relationship, selecting it fills in the alias and `ON` clause. For a table with several relationships, choose the entry with the lookup columns you want. The clause already typed determines whether the join is inner or left outer.

Common unsupported SQL includes wildcard projections (`*` is allowed inside `COUNT(*)`), scalar expressions, other aggregates, general `NOT`, unsupported subquery shapes, set operations, `OFFSET/FETCH`, batches, and writes.

```sql
SELECT TOP (25) c.fullname, c.createdon
FROM contact AS c
WHERE LAST_X_DAYS(c.createdon, @days) AND c.statecode = 0
ORDER BY c.createdon DESC, c.contactid;
```

```sql
SELECT TOP (25) c.fullname, c.createdon, c.modifiedon
FROM contact AS c
WHERE c.createdon <= c.modifiedon AND c.statecode = 0
ORDER BY c.createdon;
```

```sql
SELECT DISTINCT a.name, c.fullname AS contact_name
FROM account AS a
JOIN contact AS c ON c.parentcustomerid = a.accountid
ORDER BY a.name, c.fullname;
```

```sql
SELECT c.contactid, c.fullname
FROM contact AS c
WHERE NOT EXISTS (
    SELECT 1
    FROM task AS t
    WHERE t.regardingobjectid = c.contactid
      AND t.statecode = 0
)
ORDER BY c.fullname, c.contactid;
```

```sql
SELECT TOP (10) a.name, c.fullname AS contact_name
FROM dbo.account AS a
LEFT JOIN contact AS c ON c.parentcustomerid = a.accountid
WHERE a.statecode NOT IN (@state)
  AND (c.fullname NOT LIKE @pattern OR c.contactid IS NULL)
ORDER BY a.name, a.accountid, c.contactid;
```

```sql
SELECT statecode AS state, COUNT(*) AS accounts, COUNT(DISTINCT address1_city) AS cities, SUM(revenue) AS total_revenue,
       AVG(revenue) AS average_revenue, MIN(createdon) AS earliest, MAX(createdon) AS latest
FROM account
GROUP BY statecode
ORDER BY total_revenue DESC, state ASC;
```

```sql
SELECT address1_city AS city, COUNT(*) AS contacts, COUNT(DISTINCT lastname) AS surnames
FROM contact
WHERE address1_city IS NOT NULL
GROUP BY address1_city
HAVING contacts >= 2 AND (surnames >= 2 OR contacts >= 10)
ORDER BY contacts DESC;
```

Update this page in the same change as any syntax or behavior change to the [parser][parser] or [metadata binder and planner][planner]. The [compiler tests][tests] and [integration tests][integration] cover the supported forms.

[operators]: https://learn.microsoft.com/power-apps/developer/data-platform/fetchxml/reference/operators
[valueof]: https://learn.microsoft.com/power-apps/developer/data-platform/fetchxml/filter-rows#filter-on-column-values-in-the-same-row
[date-behavior]: https://learn.microsoft.com/power-apps/developer/data-platform/behavior-format-date-time-attribute
[aggregation]: https://learn.microsoft.com/power-apps/developer/data-platform/fetchxml/aggregate-data
[ordering]: https://learn.microsoft.com/power-apps/developer/data-platform/fetchxml/order-rows
[paging]: https://learn.microsoft.com/power-apps/developer/data-platform/fetchxml/page-results
[parser]: ../XrmTools.Core/Sql/DataverseSqlCompiler.cs
[planner]: Cli/Sql/SqlQueryService.cs
[tests]: Tests/DataverseSqlCompilerTests.cs
[integration]: Tests/DataverseSqlIntegrationTests.cs
