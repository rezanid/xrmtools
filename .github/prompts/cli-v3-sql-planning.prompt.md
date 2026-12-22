# Phase 1A — Share SQL planning and measure the cost

Work in the current local checkout on feature/cli-v3. Verify with git status -sb. Preserve all pending Phase 0 changes. Do not switch branches, create worktrees, commit or push. Read both Copilot instruction files, docs/cli-v3/roadmap.md and docs/cli-v3/contract-baseline.md. Implement this milestone only.

## Measure before editing production code

Run the Release CLI suite with `dotnet run --project src/XrmTools.Cli/Tests/XrmTools.Cli.Tests.csproj -c Release`. Inspect the existing Benchmarks project, especially DataverseSqlBenchmarks and SqlEditorPathBenchmarks. Confirm which paths actually exercise the adapters being changed. Add an offline planning benchmark if needed and run it against the original implementation first. Use synthetic metadata and no live Dataverse.

Record commit, pending changes, SDK, machine, commands and workload. Repeat the Phase 0 fresh-process help measurement with 3 warm-ups and 25 measured launches of the built executable. Separately measure warm planning, planning through first page, allocations per operation and metadata request counts. Include a simple query and a parameterized join. Record median and p95 where meaningful. Use identical inputs and settings after extraction.

## Implement a narrow runtime boundary

1. Trace SqlCommands.RunAsync, BackendServer's sql.plan, SqlQueryService and their test, benchmark and VSIX consumers. Identify the smallest coherent dependency set for XrmTools.Runtime under src/XrmTools.Cli. Move actual planning logic there. Keep dependencies directed from host to Runtime and optionally from Runtime to Connections. Avoid duplicate compiled types, reverse references and new per-feature projects. Check packaging and test visibility.
2. Share parsing, qualifier validation, metadata access for types, date behaviors and string lengths, and preparation. Allow staged validation and preparation so each request parses once and syntax errors surface before authentication. Reuse existing compiler and service logic. Preserve lazy initialization, cancellation, diagnostic offsets and error ordering. Keep console, wire DTOs and VS types outside Runtime.
3. Keep CLI file reading, option binding and presentation in the adapter. Preserve offline validation without an environment, parameter handling and rejection of standalone HAVING translation. Preserve backend code generation, formatted preview with HAVING warning and selective multi-select label loading. Avoid extra metadata requests on paths that do not need them.
4. Public syntax has no legacy compatibility obligation. Leave naming decisions for the contract review. Private protocol changes are allowed if justified. Update both ends, bundled files and tests together if changed. Avoid compatibility shims, speculative redesign, new network round trips and extra serialization.

## Verify and report

Use shared offline fixtures to compare CLI and backend plan semantics, translation, projected columns and diagnostics. Test invalid qualifiers, missing parameters, offline validation, cancellation, HAVING, code generation and choice labels. Count metadata requests. Check invalid syntax performs no remote work.

Run the full Release suite again, smoke-test the packaged CLI and backend, verify VSIX payload inclusion of Runtime and repeat the measurements. Investigate repeatable slowdowns, extra allocations or duplicate requests before proceeding. Distinguish noise from regressions. Document results and any unavailable checks in docs/cli-v3/phase-1a.md. Report changed files, tradeoffs, test totals, performance deltas and a Conventional Commit suggestion. Stop after this extraction.
