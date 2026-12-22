# Start Xrm Tools CLI independence

Implement Phase 0 and one small behavior-preserving refactor in this checkout. Read docs/cli-v3/roadmap.md and both repository Copilot instruction files under .github and src/.github. The roadmap is context for later work. Command examples are proposals.

## Prepare the branch

Run `git status -sb` and `git branch --show-current`. If already on feature/cli-v3, continue. If on main and the only pending files are the roadmap and this prompt (or the tree is clean), create the branch with `git switch -c feature/cli-v3` if absent. If it already exists, switch only if safe. Confirm the branch before editing. Stop on conflicts or an unexpected branch. Preserve local changes. Never reset, stash, commit to main or push.

## Implement

1. Inspect src/XrmTools.Cli/Cli, especially CliApplication.cs, CliComposition.cs, EnvironmentCommands.cs, BackendServer.cs, Sql/SqlCommands.cs and FetchXml/FetchXmlRunCommand.cs. Trace actual VSIX callers and linked source ownership. Run the existing CLI tests before changes.
2. Write docs/cli-v3/contract-baseline.md with the current command and option matrix, required and repeatable arguments, defaults, output streams, exit behavior, private protocol operations and consumer dependencies. Distinguish observed behavior from proposed changes. Record open syntax decisions with concrete alternatives.
3. Add offline characterization tests in src/XrmTools.Cli/Tests. Cover help, unknown commands, missing option values, duplicate options, repeated parameters, environment selection and the differences between SQL and FetchXML. Check all three LSP launch definitions without hanging a server. Verify help and version need no credentials. Capture stdout, stderr and exit status as appropriate.
4. Consolidate the existing repeatable parameter option declaration used by SQL and FetchXML in the current CLI project. Reuse existing command descriptors. Preserve spelling, help order, required flags, validation, parameter ordering and handler semantics. Keep protocol streams clean. Avoid new dependencies, assemblies, public commands, aliases or parser replacements in this task.
5. Build and run the complete CLI suite again. Use the xUnit executable via `dotnet run --project src/XrmTools.Cli/Tests/XrmTools.Cli.Tests.csproj -c Release` or the repository's equivalent. Smoke-test the built CLI directly for version, help and invalid input. Measure repeated fresh process launches before and after using the same Release build settings, excluding compilation. Report sample count and median. Record blocked checks honestly.

Keep changes focused and testable. Do not contact live Dataverse, modify profiles, change VSIX behavior, migrate generation or registration, or implement MCP in this task. If a baseline bug surfaces, document it separately.

Finish with changed files, test totals and any baseline failures, timing results, unresolved syntax choices and a recommended first shared operation for Phase 1. Include a Conventional Commit suggestion. Leave the changes available for review.
