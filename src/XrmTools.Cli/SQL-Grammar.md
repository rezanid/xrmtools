# Dataverse SQL grammar

Xrm Tools accepts one read-only query per `.xsql` file or editor selection. The Visual Studio editor, `xrmtools sql`, and the SQL plugin generator share this dialect. Execution translates the query to FetchXML and sends it to Dataverse.

## Syntax

In the grammar below, `[ … ]` marks optional syntax, `{ … }` marks repetition, and quoted punctuation is literal.

```text
query      = SELECT [ DISTINCT ] [ TOP (n | "(" n ")") ] projection { "," projection }
             FROM source { join } [ WHERE filter ]
             [ GROUP BY column { "," column } ]
             [ HAVING having-filter ]
             [ ORDER BY sort { "," sort } [ OFFSET integer (ROW | ROWS)
               FETCH NEXT integer (ROW | ROWS) ONLY ] ] [ ";" ]
projection = column [ AS name ] | "*" | name "." "*" | COUNT "(" ("*" | [ DISTINCT ] column) ")" AS name
           | (SUM | AVG | MIN | MAX) "(" column ")" AS name
table      = [ dbo "." ] name
source     = table [ AS name ]
join       = (JOIN | INNER JOIN | LEFT [ OUTER ] JOIN) source
             ON qualified-column "=" qualified-column
column     = [ name "." ] name
qualified-column = name "." name
sort       = (column | alias) [ ASC | DESC ]
filter     = and-group { OR and-group }
and-group  = term { AND term }
term       = { NOT } ("(" filter ")" | EXISTS "(" existence-query ")" | column predicate | relative-date | fiscal-period | current-user | hierarchy | multi-choice)
predicate  = ("=" | "<>" | "!=" | ">" | ">=" | "<" | "<=") (operand | column)
           | IS [ NOT ] NULL
           | [ NOT ] BETWEEN operand AND operand
           | [ NOT ] IN "(" operand { "," operand } ")"
           | [ NOT ] LIKE (string | parameter)
operand    = string | number | parameter
existence-query = SELECT 1 FROM table AS name WHERE inner-filter
inner-filter = inner-and-group { OR inner-and-group }
inner-and-group = inner-term { AND inner-term }
inner-term = { NOT } ("(" inner-filter ")" | column predicate | relative-date | fiscal-period | current-user | multi-choice)
relative-date = (IS_TODAY | IS_YESTERDAY) "(" column ")"
              | (IN_LAST_DAYS | IN_NEXT_DAYS | IN_LAST_HOURS | IN_NEXT_HOURS) "(" column "," (integer | parameter) ")"
current-user = (IS_CURRENT_USER | IS_CURRENT_USER_OR_TEAM) "(" column ")"
hierarchy = (IS_DESCENDANT_OF | IS_SELF_OR_DESCENDANT_OF) "(" column "," (string | parameter) ")"
multi-choice = (CONTAINS_CHOICES | NOT_CONTAINS_CHOICES) "(" column "," (integer | parameter) { "," (integer | parameter) } ")"
fiscal-period = (IS_THIS_FISCAL_YEAR | IS_THIS_FISCAL_PERIOD) "(" column ")"
              | IN_FISCAL_PERIOD_AND_YEAR "(" column "," (integer | parameter) "," (integer | parameter) ")"
aggregate-reference = alias | selected-aggregate-expression
having-filter = having-and-group { OR having-and-group }
having-and-group = having-term { AND having-term }
having-term = "(" having-filter ")" | aggregate-reference aggregate-test
aggregate-test = ("=" | "<>" | "!=" | ">" | ">=" | "<" | "<=") (number | parameter)
               | IS [ NOT ] NULL
```

- **Names and literals.** Keywords and names are case-insensitive; output aliases retain their written case. Use Dataverse logical names and write aliases with `AS`. Names start with an ASCII letter or underscore, followed by ASCII letters, digits, or underscores. Brackets and double quotes can quote names, as in `[name]` and `"name"`. Strings use single quotes with doubled apostrophes, as in `'O''Brien'`. The `N'…'` spelling also works. Numbers support an optional minus sign and an optional decimal fraction. Comments use `--` or `/* … */`, including nested block comments.
- **Source prefix.** `dbo.` is optional on tables in `FROM` and `JOIN`, and `dbo` is the only accepted schema prefix. The translator uses the Dataverse logical table name in FetchXML. For columns, use the table name or its alias as the qualifier, as in `account.name` or `a.name`.
- **Wildcards.** In ordinary single-table queries, `*`, `table.*`, and `alias.*` expand in ascending logical-name order using Dataverse column metadata. The `FROM` table name remains valid as a wildcard qualifier even when an alias is present. In supported joins, qualify each wildcard with the source alias (or table name when there is no alias); bare `*` is not supported. Each expanded result is named `qualifier.logicalname` in the grid and exports, while explicit projections retain their normal names and aliases. Each wildcard expands in place, and duplicate output names are rejected. Expansion includes columns marked valid for read with supported ordinary projection types, including Lookup, Customer, Owner, and multi-select Choice. It excludes unreadable columns, columns whose readability or type is unavailable, derived `AttributeOf` columns, invalid or missing logical names, and unsupported types such as File and Image. Explain lists selected columns and exclusions with reasons per source; View FetchXML shows explicit attributes. Wildcards are not supported with `DISTINCT`, grouping, or aggregate projections.
- **Predicates.** Unary `NOT` binds before `AND`, which binds before `OR`. Parenthesized filters and `NOT` operators can nest up to 64 levels. `LIKE` and `NOT LIKE` take a complete FetchXML pattern, such as `'Test%'`. A list must contain at least one operand. Null comparisons use `IS NULL` or `IS NOT NULL`: a comparison involving null remains unknown even under `NOT`. Null guards stay inside the affected Boolean branch, so an unmatched `LEFT JOIN` row can still qualify through a separate `OR` branch. Negating Dataverse-specific functions is not supported. [FetchXML operators][operators]
- **Column comparisons.** The six ordinary comparison operators can compare two same-type columns on the same `FROM` row, for example `c.createdon <= c.modifiedon`. They translate to FetchXML `valueof` and execute in Dataverse. Memo and unsupported types, cross-table comparisons, and comparisons on joined or EXISTS child tables are not supported. Use `IS NULL` or `IS NOT NULL` for explicit null checks; Dataverse's behavior for null operands in `valueof` comparisons requires live verification. [FetchXML column comparisons][valueof]
- **Relative dates.** `IS_TODAY`, `IS_YESTERDAY`, `IN_LAST_DAYS`, and `IN_NEXT_DAYS` accept a DateTime column, including joined columns and child columns in supported existence predicates. The latter two also take a signed 64-bit integer literal or parameter. They emit native FetchXML operators; Dataverse evaluates the date boundaries, including for Date Only columns, at execution time. Dataverse's accepted count range and boundary behavior require live verification. [FetchXML operators][operators]
- **Relative hours.** `IN_LAST_HOURS` and `IN_NEXT_HOURS` use the same integer argument rules. Use a date and time column such as `createdon` or `scheduledend`. Date Only columns are unsupported by the hour operators. [FetchXML operators][operators]
- **Record hierarchies.** Pass the primary ID column of the `FROM` table and a quoted GUID or parameter identifying the root row. The table must have a hierarchical relationship configured in Dataverse. `IS_DESCENDANT_OF` finds rows below the root. `IS_SELF_OR_DESCENDANT_OF` also includes the root itself. Dataverse evaluates the hierarchy. Child filters inside `EXISTS` and columns from joined tables are outside this slice. [Dataverse hierarchy queries][hierarchy]
- **Fiscal periods.** The three fiscal predicates accept DateTime columns in those same scopes. `IN_FISCAL_PERIOD_AND_YEAR` takes period first and year second, each a signed 64-bit integer literal or parameter; Dataverse validates values against the organization's fiscal configuration. The native operators use that configuration, not an assumed calendar-year start or number of periods. Fiscal boundaries and accepted values require live verification. [FetchXML operators][operators]
- **Current user and teams.** `IS_CURRENT_USER(column)` accepts a Uniqueidentifier, Lookup, or Owner column and compares its ID to the calling user. `IS_CURRENT_USER_OR_TEAM(column)` accepts only an Owner column and matches that user or a team the user belongs to. Both emit value-free FetchXML conditions evaluated by Dataverse, including on joined columns or child columns in supported existence predicates. Lookup target types are not checked; Customer lookups are outside this SQL slice. Results can differ between Visual Studio, the CLI, and generated plugin helpers when they use different Dataverse identities. Generated helpers use the service supplied by their caller. [FetchXML operators][operators] · [FetchXML filters][filters]
- **Multi-select choices.** Ordinary `SELECT` projections support multi-select Choice columns, including qualified names and aliases. The Visual Studio grid displays option labels separated by `; `, falling back to an option's numeric ID if its label is unavailable; an unset column displays `<NULL>`. CLI JSON and JSON exports return arrays of numeric option IDs, or `null` when unset. Multi-select columns cannot be used with `DISTINCT`, `GROUP BY`, aggregate arguments, or `ORDER BY`.
  `CONTAINS_CHOICES` and `NOT_CONTAINS_CHOICES` require a multi-select Choice column and one or more signed 32-bit integer option values or parameters. They send `contain-values` and `not-contain-values` conditions to Dataverse with one `<value>` per option. In the user's SAND-US live test with two requested options, `CONTAINS_CHOICES` matched records with either one or both options, while `NOT_CONTAINS_CHOICES` matched records with an unrelated option or an unset column. The operators depend on full-text indexing, which may lag after writes. [Dataverse choices](https://learn.microsoft.com/en-us/power-apps/developer/data-platform/multi-select-picklist)
- **Lookups.** Ordinary projections support Lookup, Customer, and Owner columns, including qualified and aliased columns from supported joins. The grid displays the referenced name, or the GUID if the name is unavailable; an unset value or missing joined row displays `<NULL>`. CLI and Visual Studio JSON exports represent each lookup as `{"id":"00000000-0000-0000-0000-000000000001","logicalName":"account"}`. If Dataverse does not return the target table name, `logicalName` is `null` and the GUID remains available. Unset lookups are `null`. Filter these columns with `IS NULL`, `IS NOT NULL`, GUID equality or `IN` using quoted GUIDs and/or parameters. Negated equality and lists retain SQL null semantics; use a separate `OR column IS NULL` to include unset values. Filters compare record IDs without assuming a target table, including for polymorphic Customer and Owner columns. These columns cannot be used with `DISTINCT`, `GROUP BY`, aggregate arguments, or `ORDER BY`. Generated helpers take GUID parameters and return SDK `EntityReference` values through their existing SDK result path.
- **Existence predicates.** `EXISTS` and `NOT EXISTS` accept one explicitly aliased child table and one direct lookup correlation to the outer `FROM` table. The correlation must be a top-level `AND` term that compares two qualified columns with `=`. Either column can come first. Other terms can filter the child table, including with parenthesized `AND`/`OR` groups. The translator and generated plugin helpers use FetchXML `any`/`not any` links, so multiple matching children still produce one parent row. Inner aliases must differ from outer aliases. Nested existence queries, child joins, correlations to outer joined tables, and existence predicates in aggregate queries are outside the supported subset.
- **Ranges.** `BETWEEN` includes both endpoints on numeric and date/time columns. `NOT BETWEEN` matches values strictly below the lower endpoint or strictly above the upper endpoint. Use `OR column IS NULL` to also keep nulls.
- **Parameters.** Use `@name` wherever the grammar accepts a parameter. Each parameter binds one typed value, including when used inside a list. A name can recur where the inferred types agree. Supply CLI values with repeatable flags such as `--param state=1 --param "pattern=Test Account%"`. Omit the `@` in the flag. Visual Studio prompts for values on **Execute**, **Explain**, and **View FetchXML**. Validation can check a template before values are supplied, and without an environment it checks syntax and qualifier scope.
- **Ordering aliases.** In ordinary queries, an unqualified `ORDER BY` name matches an explicit SELECT alias first, case-insensitively; otherwise it resolves as a source column. A qualified reference always means the source column. The alias resolves to its projected source before the usual sort-type and DISTINCT restrictions and paging tie-breakers are applied. FetchXML orders by the source column, while the result retains the written alias.
- **OFFSET/FETCH.** In ordinary single-table queries, `ORDER BY` can be followed by `OFFSET n ROWS FETCH NEXT m ROWS ONLY`; `ROW` is also accepted. Offset is a nonnegative 32-bit integer literal and fetch is a positive 32-bit integer literal. The primary key is appended to the ordering when absent, making ties deterministic. TOP, joins, DISTINCT, grouping, and aggregates cannot be combined with this window. Dataverse applies filters and ordering; Xrm Tools skips rows client-side while following paging cookies and stops once the window is full. Deep offsets require reading and discarding preceding rows and may be slow or hit the 50,000-row simple-paging limit without cookies. Explain shows the effective order and window; View FetchXML shows the request template with a warning that XML alone does not apply the window. Results may change if records are modified between requests.

| SQL predicate | FetchXML operator | Example |
| --- | --- | --- |
| `IS_CURRENT_USER(column)` | `eq-userid` | `IS_CURRENT_USER(c.createdby)` finds rows you created. |
| `IS_CURRENT_USER_OR_TEAM(column)` | `eq-useroruserteams` | `IS_CURRENT_USER_OR_TEAM(c.ownerid)` finds rows owned by you or a team you belong to. |
| `IS_TODAY(column)` | `today` | `IS_TODAY(c.createdon)` finds rows created today. |
| `IS_YESTERDAY(column)` | `yesterday` | `IS_YESTERDAY(c.createdon)` finds rows created yesterday. |
| `IN_LAST_DAYS(column, count)` | `last-x-days` | `IN_LAST_DAYS(c.createdon, 7)` finds rows created in the last seven days. |
| `IN_NEXT_DAYS(column, count)` | `next-x-days` | `IN_NEXT_DAYS(t.scheduledend, 7)` finds tasks due in the next seven days. |
| `IN_LAST_HOURS(column, count)` | `last-x-hours` | `IN_LAST_HOURS(c.createdon, 3)` finds contacts created in the last three hours. |
| `IN_NEXT_HOURS(column, count)` | `next-x-hours` | `IN_NEXT_HOURS(t.scheduledend, 3)` finds tasks due in the next three hours. |
| `IS_DESCENDANT_OF(column, root)` | `under` | `IS_DESCENDANT_OF(a.accountid, @root)` finds accounts below the root. |
| `IS_SELF_OR_DESCENDANT_OF(column, root)` | `eq-or-under` | `IS_SELF_OR_DESCENDANT_OF(a.accountid, @root)` also includes the root account. |
| `IS_THIS_FISCAL_YEAR(column)` | `this-fiscal-year` | `IS_THIS_FISCAL_YEAR(o.estimatedclosedate)` finds opportunities due to close this fiscal year. |
| `IS_THIS_FISCAL_PERIOD(column)` | `this-fiscal-period` | `IS_THIS_FISCAL_PERIOD(o.estimatedclosedate)` finds opportunities due to close this fiscal period. |
| `IN_FISCAL_PERIOD_AND_YEAR(column, period, year)` | `in-fiscal-period-and-year` | `IN_FISCAL_PERIOD_AND_YEAR(o.estimatedclosedate, @period, @year)` finds opportunities due to close in a specific fiscal period and year. |
| `CONTAINS_CHOICES(column, value [, ...])` | `contain-values` | `CONTAINS_CHOICES(c.new_interests, @interest, 100000002)` |
| `NOT_CONTAINS_CHOICES(column, value [, ...])` | `not-contain-values` | `NOT_CONTAINS_CHOICES(c.new_interests, @interest)` |

## Metadata and result rules

| Area | Behavior |
| --- | --- |
| Types | Projection supports String, Memo, GUID, Integer, BigInt, Decimal, Money, Double, Boolean, DateTime, single-valued Choice, State, Status, multi-select Choice, Lookup, Customer, and Owner. Filter text with string operands, GUIDs with quoted GUIDs or parameters in equality or list predicates, and choices with numeric values. Boolean filters take `0` or `1` with `=`, `<>`, or `!=`. Boolean parameters also accept `true` and `false`. The binder checks types, and Dataverse evaluates the resulting conditions. |
| Joins | Up to 15 joins over direct Dataverse lookup relationships. Each `ON` connects the new table to the `FROM` table or an earlier `INNER JOIN` source. Give each source a unique name or alias, qualify every column reference, and project at least one `FROM` column. Result column names must be unique. For a `LEFT JOIN`, `WHERE` filters the joined result. To find unmatched rows, use `WHERE alias.primarykey IS NULL` with the actual logical key name. Missing values appear as `<NULL>` in the grid and `null` in CLI JSON. |
| DISTINCT | `SELECT DISTINCT` removes duplicate projected tuples, including across joins. It cannot be combined with aggregation or grouping. Memo columns and String columns whose maximum length is unknown or exceeds 2,000 characters are rejected because FetchXML may truncate text. Explicit ordering must reference selected source columns. For queries without `TOP`, remaining projected columns are added to the order to make paging deterministic; primary keys are not added unless selected. FetchXML does not automatically return primary keys for distinct results, so select them explicitly if needed. |
| Grouping and aggregates | Aggregation supports a single table. `COUNT(*)` counts rows and needs primary-key metadata. `COUNT(column)` counts non-null values. `SUM` and `AVG` accept numeric columns. `MIN` and `MAX` accept numeric and DateTime columns. Each function requires an `AS` alias. With `GROUP BY`, project every grouped column and group every ordinary projection. Memo and DateTime cannot be grouped. Aggregate ordering accepts a grouped column or a `SELECT` alias. Dataverse caps aggregation at 50,000 input rows. A selective `WHERE` can reduce the input. [FetchXML aggregation][aggregation] |
| Ordering and paging | `ASC` is the default. For regular queries, sort by source columns, qualifying them when joins are present. Memo cannot be sorted. Choice values sort by their stored numbers. `TOP` accepts a literal whole number from 1 to 5,000 on nonaggregate queries. Omitting `TOP` enables paging, and joined queries add key tie-breakers. A single one-to-many inner join can page from the many side when the requested sort permits it. Generated plugin helpers keep the `FROM` table as the SDK entity root. Without a paging cookie, execution reports when it reaches Dataverse's 50,000-row simple paging limit. [FetchXML ordering][ordering] · [FetchXML paging][paging] |

**Lookup filter example.** Supply the referenced record ID as a GUID, irrespective of whether the customer is an account or a contact:

```sql
SELECT TOP (10) c.contactid, c.fullname, c.parentcustomerid AS customer
FROM contact AS c
WHERE c.parentcustomerid = @customerId
ORDER BY c.contactid;
```

For example, the CLI accepts `--param customerId=00000000-0000-0000-0000-000000000001`. Dataverse evaluates the corresponding FetchXML `eq` condition on `parentcustomerid`; projected target types are taken from its response.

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

Common unsupported SQL includes bare wildcards across joins, wildcards with DISTINCT or grouping/aggregation, scalar expressions, other aggregates, negated Dataverse-specific functions, unsupported subquery shapes, set operations, batches, and writes.

## Worked examples

Fetch the second contact in a stable ordering:

```sql
SELECT c.contactid, c.fullname AS contact_name
FROM contact AS c
ORDER BY contact_name, c.contactid
OFFSET 1 ROWS FETCH NEXT 1 ROW ONLY;
```

Negate a group without including null comparisons:

```sql
SELECT c.contactid, c.fullname
FROM contact AS c
WHERE NOT (c.statecode = 0 OR c.firstname LIKE 'Test%')
ORDER BY c.contactid;
```

This is equivalent to `c.statecode <> 0 AND c.firstname NOT LIKE 'Test%'`. A null `firstname` is unknown in both forms and is not selected.

Expand readable contact columns in a stable order:

```sql
SELECT TOP (10) c.*
FROM contact AS c
ORDER BY c.contactid;
```

`SELECT c.*, c.fullname AS display_name FROM contact AS c` adds an alias after the expansion. Selecting `c.fullname` without an alias instead is a duplicate if the wildcard includes it. `COUNT(*)` retains its existing aggregate meaning.

Expand the contact source while joining an account:

```sql
SELECT TOP (10) c.*, a.name AS account_name
FROM contact AS c
LEFT JOIN account AS a ON c.parentcustomerid = a.accountid
ORDER BY c.contactid;
```

The expanded contact ID is named `c.contactid`, and the explicit alias is `account_name`. `SELECT c.*, a.*` expands both sources; a missing account produces null for every `a.*` result.

Project contact customer and owner lookups:

```sql
SELECT TOP (20) c.fullname,
       c.parentcustomerid AS customer,
       c.ownerid AS owner
FROM contact AS c
ORDER BY c.fullname, c.contactid;
```

For example, one CLI or Visual Studio JSON result could be
`{"fullname":"Example","customer":{"id":"00000000-0000-0000-0000-000000000001","logicalName":"account"},"owner":{"id":"00000000-0000-0000-0000-000000000002","logicalName":"systemuser"}}`.
The IDs are examples, not real records. See `src\Testbed\SqlLookupSmoke.xsql` and `src\Testbed\SqlLookupJoinSmoke.xsql` for read-only queries.

Select and filter a multi-select Choice column. Replace `new_interests` and the option IDs with values from the target environment.

```sql
SELECT c.fullname, c.new_interests AS interests
FROM contact AS c
WHERE CONTAINS_CHOICES(c.new_interests, @interest, 100000002)
ORDER BY c.fullname, c.contactid;
```

For example, `--param interest=100000001` returns `"interests": [100000001, 100000002]` in CLI JSON for a row with both options. The grid displays their labels, such as `Art; Music`. `src\Testbed\SqlMultiChoice.odata` provides a sandbox setup and cleanup walkthrough.

Use the [sandbox OData scenario][hierarchy-fixture] to create a root account, its child and grandchild, and an unrelated account. Pass the root record's `accountid` as `@root`. To return only the child and grandchild, switch to `IS_DESCENDANT_OF`. The optional tasks let you test the future-hour window without relying on existing data. The scenario includes cleanup requests keyed by the IDs returned during setup.

```sql
SELECT a.accountid, a.name
FROM account AS a
WHERE IS_SELF_OR_DESCENDANT_OF(a.accountid, @root)
ORDER BY a.accountid;
```

Check `IN_LAST_HOURS(a.createdon, 3)` on the newly created accounts. For the future window, set `futureDueUtc` in the fixture to one or two hours from now before creating the optional tasks. This query should return the inside-window task and exclude the outside-window task.

```sql
SELECT t.activityid, t.subject, t.scheduledend
FROM task AS t
WHERE IN_NEXT_HOURS(t.scheduledend, 3)
ORDER BY t.scheduledend, t.activityid;
```

Save this as `fiscal-opportunities.xsql` to find opportunities expected to close in a specific fiscal period.

```sql
SELECT TOP (25) o.opportunityid, o.name, o.estimatedclosedate
FROM opportunity AS o
WHERE IN_FISCAL_PERIOD_AND_YEAR(o.estimatedclosedate, @period, @year)
ORDER BY o.estimatedclosedate, o.opportunityid;
```

Visual Studio prompts for `period` and `year`. In the terminal, pass both parameters and use values valid for the selected organization.

```powershell
xrmtools sql execute fiscal-opportunities.xsql --env dev --param period=3 --param year=2026
```

In **View FetchXML**, the condition shows the period first and the year second.

```xml
<condition attribute="estimatedclosedate" operator="in-fiscal-period-and-year">
  <value>3</value>
  <value>2026</value>
</condition>
```

To use the organization's current fiscal period or year, replace the `WHERE` predicate with `IS_THIS_FISCAL_PERIOD(o.estimatedclosedate)` or `IS_THIS_FISCAL_YEAR(o.estimatedclosedate)`. These forms take only the date column.

Find active contacts you own or that are owned by a team you belong to. To see only contacts you own, use `IS_CURRENT_USER(c.ownerid)` in the same query.

```sql
SELECT TOP (25) c.contactid, c.fullname
FROM contact AS c
WHERE IS_CURRENT_USER_OR_TEAM(c.ownerid) AND c.statecode = 0
ORDER BY c.fullname, c.contactid;
```

Save this as `recent-contacts.xsql` to find recently created active contacts. Visual Studio prompts for `days` when you execute the query.

```sql
SELECT TOP (25) c.fullname, c.createdon
FROM contact AS c
WHERE IN_LAST_DAYS(c.createdon, @days) AND c.statecode = 0
ORDER BY c.createdon DESC, c.contactid;
```

In the terminal, pass the day count using the existing parameter flag.

```powershell
xrmtools sql execute recent-contacts.xsql --env dev --param days=7
```

Compare two date/time columns on the same contact. This uses a column comparison alongside a filter on a literal value.

```sql
SELECT TOP (25) c.fullname, c.createdon, c.modifiedon
FROM contact AS c
WHERE c.createdon <= c.modifiedon AND c.statecode = 0
ORDER BY c.createdon;
```

List distinct account and contact name pairs. The projected names define what counts as a duplicate.

```sql
SELECT DISTINCT a.name, c.fullname AS contact_name
FROM account AS a
JOIN contact AS c ON c.parentcustomerid = a.accountid
ORDER BY a.name, c.fullname;
```

Find contacts with no open tasks. The lookup comparison ties each task to its contact, and the task's state filter applies inside the subquery.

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

List accounts and their contacts, keeping accounts with no matching contact. Supply `state` and `pattern` when executing the query.

```sql
SELECT TOP (10) a.name, c.fullname AS contact_name
FROM dbo.account AS a
LEFT JOIN contact AS c ON c.parentcustomerid = a.accountid
WHERE a.statecode NOT IN (@state)
  AND (c.fullname NOT LIKE @pattern OR c.contactid IS NULL)
ORDER BY a.name, a.accountid, c.contactid;
```

Group accounts by state and calculate aggregates, then sort by the revenue alias.

```sql
SELECT statecode AS state, COUNT(*) AS accounts, COUNT(DISTINCT address1_city) AS cities, SUM(revenue) AS total_revenue,
       AVG(revenue) AS average_revenue, MIN(createdon) AS earliest, MAX(createdon) AS latest
FROM account
GROUP BY statecode
ORDER BY total_revenue DESC, state ASC;
```

Group contacts by city and filter the resulting groups by contact and surname counts.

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
[hierarchy]: https://learn.microsoft.com/power-apps/developer/data-platform/query-hierarchical-data
[hierarchy-fixture]: ../Testbed/SqlHierarchyAndHours.odata
[filters]: https://learn.microsoft.com/power-apps/developer/data-platform/fetchxml/filter-rows
[valueof]: https://learn.microsoft.com/power-apps/developer/data-platform/fetchxml/filter-rows#filter-on-column-values-in-the-same-row
[date-behavior]: https://learn.microsoft.com/power-apps/developer/data-platform/behavior-format-date-time-attribute
[aggregation]: https://learn.microsoft.com/power-apps/developer/data-platform/fetchxml/aggregate-data
[ordering]: https://learn.microsoft.com/power-apps/developer/data-platform/fetchxml/order-rows
[paging]: https://learn.microsoft.com/power-apps/developer/data-platform/fetchxml/page-results
[parser]: ../XrmTools.Core/Sql/DataverseSqlCompiler.cs
[planner]: Cli/Sql/SqlQueryService.cs
[tests]: Tests/DataverseSqlCompilerTests.cs
[integration]: Tests/DataverseSqlIntegrationTests.cs
