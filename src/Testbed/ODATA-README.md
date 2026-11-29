# Dataverse request editor

Open `DataverseRequests.odata` in the experimental Visual Studio instance after building Xrm Tools. Select an environment using the existing Xrm Tools toolbar. Opening a `.odata` file is the opt-in; there is no separate enable setting. The editor shows a Send Request link above each request and a resizable response pane with Body, Headers and Raw tabs. The response pane starts hidden and appears on the first Send Request attempt, including when validation fails. It remains visible for the rest of that document session. Send at caret is also available once the pane is visible. While a request runs, its inline action becomes Cancel Request and other request actions are disabled. The action returns to Send Request when execution finishes.

The environment name and URL are shown above the response. Refresh environment rereads the selection without signing in. Sending obtains a valid token using the existing authentication service. If the displayed environment no longer matches the current selection before dispatch, the request is rejected; refresh and send again. A request already dispatched stays bound to its captured environment. Cancel stops waiting; it cannot undo server-side work.

## Run Document

Choose **Run Document** beside the first request, even before the response pane is open, or use the response toolbar. Review the target environment and the listed write methods in the confirmation before proceeding. The document's requests, environment, and effective variables are snapshotted for the run; edits and environment-file changes apply on the next run. Requests run sequentially in document order, without retries. A cleanup request runs normally if execution reaches it. The first non-2xx response, failed assertion, or execution error stops the run and remaining requests are marked Skipped. Changing the toolbar environment stops further scheduling. **Cancel Run** stops waiting and prevents further scheduling; work already dispatched may still complete on the server.

Every run starts with an empty, isolated set of named captures. Later requests can reference successful earlier responses from that run, but cannot use manual captures or captures from earlier runs. Run captures do not replace manual captures. Manual sends retain their existing chaining behavior. Only one send or run may execute per document buffer, including across split views.

The environment line shows the run's progress counts and any stop reason; if the selected environment changes, it also identifies the run target. The response pane shows one selectable table row per request, including method, heading/name or target, status, and elapsed time. Success and failure use Visual Studio status icons as well as text. It follows progress until you select a row; your selection then remains fixed as the run continues. Selecting a row also navigates to its request in the current document view; edits are tracked, and a deleted request line cannot be navigated to. Drag the divider below the table to resize it. Body, Headers, and Raw show the selected result without resending it. When assertions were evaluated, the response summary shows their pass count and the Assertions tab lists each result, including expected and actual previews for failures. Completed and failing responses remain inspectable subject to a bounded retention budget: evicted data is explicitly marked unavailable. Results and temporary body files are released when replaced or when the document session closes.

The response pane defaults to "Below the document". Right-click empty space in the response pane and choose **Move response to side** or **Move response below document** to switch the current view immediately, without resending or interrupting a run. Each split view can be arranged independently. Tools > Options > Xrm Tools > General > OData Editor > Preview location sets the default for newly opened views; existing views retain their current layout. Drag the divider to resize the pane in either layout.

## Format

- `### Optional heading` separates requests. `#` and `//` comments are supported outside bodies.
- GET, POST, PUT, PATCH, DELETE, HEAD and OPTIONS are supported. HTTP/1.1 is optional on the request line.
- Relative paths, including `/WhoAmI`, resolve under `/api/data/v9.2/`. Absolute URLs must remain under that same environment's Web API root.
- Headers follow the request line. A blank line starts the body. JSON bodies default to `application/json; charset=utf-8`.
- Define document variables with `@name = value` outside requests and reference them with `{{name}}`. Names are case-sensitive; values are expanded literally, so encode URL values and escape JSON values yourself.
- For a saved `.odata` file, `odata-client.env.json` is searched for in its directory and each parent directory up to the filesystem root. The nearest file supplies variables from a profile whose name matches the selected Xrm Tools toolbar environment (case-insensitive, but otherwise exact). That one file is used for the whole document; a nearer file takes precedence rather than merging with its parents. Profile values are literal strings; document declarations override profile values. Missing files and unmatched profiles contribute no variables. If a file exists without a matching profile, an editor warning identifies the selected environment and offers to open the file; add or rename a profile to match it.

For example, put this JSON in the nearest `odata-client.env.json`:

```json
{
  "Development": { "account1": "11111111-1111-1111-1111-111111111111" },
  "Test": { "account1": "22222222-2222-2222-2222-222222222222" }
}
```

With **Development** selected, `GET /accounts({{account1}})` uses its ID and switches to the **Test** ID when that toolbar environment is selected. `@account1 = ...` in the `.odata` document overrides either profile. Changes to any candidate sidecar and toolbar selection refresh the editor context; malformed or ambiguous configuration is diagnosed without showing values. In that case, a warning bar at the top of the `.odata` document explains why environment variables are unavailable. Use **Open environment file** in that bar to open the nearest `odata-client.env.json`. The bar closes after the file is fixed and saved. If you dismiss it, it stays hidden until the error changes. File I/O is performed in the background, not while typing.
- Use `{{$guid}}` to generate a fresh GUID for each occurrence when sending a request. This also works through document variables. In JSON, put the placeholder in quotes, for example `"accountid": "{{$guid}}"`.
- Name a request with `# @name createAccount` (or `// @name createAccount`) before its request line. A name directive followed by a commented-out request line does not name another request. Send it manually before using `{{createAccount.response.body.$.accountid}}`, `{{createAccount.response.body.$['@odata.etag']}}`, or `{{createAccount.response.headers.OData-EntityId}}`. Body selectors support properties and individual nonnegative indexes, such as `$.value[0].accountid`; header names are case-insensitive. Names must be unique and case-sensitive.
- Guard the next request in the same section with `# @if` or `// @if` followed by a comparison using `==` or `!=`. Multiple guards are evaluated in order; the first false comparison skips the request. Skipped requests send nothing, and Run Document continues. A malformed comparison, missing reference, invalid selector, or non-scalar value fails execution and stops a document run. All guard syntax is checked even if an earlier guard is false. A skipped named request does not retain a previous capture.
- Guard operands are JSON scalars, complete `{{...}}` references, or JSON-quoted strings containing references. Bare response references retain their JSON scalar types; document and environment values are strings. Strings compare ordinally and case-sensitively, numbers by numeric value, and other scalars by type and value. Missing values are errors, not JSON `null`; arrays and objects cannot be compared. Guard operands and response numbers are limited to 65,536 characters, and normalized numeric exponents must fit a signed 64-bit integer.
- Add `# @assert` or `// @assert` in the preamble to check the current response. The left operand is `status` or a JSON selector beginning with `body.$`; the right uses the same scalar and reference rules as `@if`. Assertions run in source order on every response, including non-2xx responses; a skipped request has none. Malformed assertion syntax prevents dispatch. Missing values and non-scalar selections produce assertion errors, distinct from JSON `null`. A failed or unevaluable assertion fails the step and stops Run Document. The HTTP response remains inspectable, and assertion details show bounded expected and actual previews. A named response is captured only when both the HTTP status and all assertions succeed. Assertion references use the same snapshot, capture isolation, identity, and freshness checks as the request.
- Response values in JSON strings are escaped; an unquoted whole-value placeholder retains the selected JSON type. Headers and other URL positions require scalars, but an array of scalars can fill an entire query alias value, for example `&@ids={{listContacts.response.body.$.value[*].contactid}}`. The editor URL-encodes that array as JSON. Other URL values and OData string literals still need appropriate encoding/escaping. Document variables retain their literal behavior.
- Use one `[*]` in a response body selector to project values from an array, for example `{"ids": {{listContacts.response.body.$.value[*].contactid}}}`. Leave the placeholder unquoted. The result is an array in source order, even with zero or one element. A missing property or wrong type in any selected item fails the request.
- Captures are in memory for the document session and shared by views of the same buffer. Starting a named rerun clears its previous result; only a completed 2xx response whose assertions pass replaces it. Editing its executable text, guards, assertions, or referenced document variables, renaming or deleting it, switching connection/environment, or closing the last view clears the affected capture. Moving it or changing its heading does not. Captures of other completed requests remain available. Chaining requires the same verifiable authenticated identity; resolving references never sends a request.
- Authentication is supplied in memory. Do not put bearer tokens in these files. Authorization, Host and transport framing headers cannot be overridden. Credential and cookie headers cannot be referenced from responses.
- No automatic retries or redirects. Downloads support gzip and deflate and stop at 100 MiB of decoded body bytes. The HTTP timeout is two minutes, separately from authentication. Bodies above 256 KiB are stored temporarily and shown as a truncated preview. Use **Save full body** to save the decoded payload. A save failure displays an error dialog and leaves the response available for another attempt.
- Named captures have a combined 200 MiB retention budget per capture store, including bodies and header metadata. The oldest capture is evicted first; an individual capture exceeding the budget is not retained. Chaining scans the full captured body and limits expanded URLs to 32 Ki characters and other substituted values to 4 Mi characters.

For example, set `runOptionalStep` to the string `"true"` in an environment profile, then guard an optional request:

```http
### Optional request
# @if "{{runOptionalStep}}" == "true"
GET /WhoAmI
```

A later request can guard on a captured JSON scalar. Send the named requests first when running manually; a document run uses only captures from that run:

```http
### Verify owner
# @if {{verifyContact.response.body.$._ownerid_value}} != null
# @if {{verifyContact.response.body.$._ownerid_value}} == "{{account2OwnerId}}"
GET /contacts({{createContact.response.body.$.contactid}})?$select=_ownerid_value
```

Assert the returned status and owner before publishing the named capture:

```http
### Verify the contact owner
# @name verifyContact
# @assert status == 200
# @assert body.$._ownerid_value == "{{account2OwnerId}}"
GET /contacts({{createContact.response.body.$.contactid}})?$select=_ownerid_value
```

Custom API example (replace the API and parameter names with yours):

```http
### Invoke API
POST /new_MyCustomApi
Content-Type: application/json

{
  "Input": "example"
}
```

This is a separate content type, not Visual Studio's HTTP editor. XPath, dynamic variables other than `$guid`, `$shared`, `.user` overrides, `$processEnv`, secret providers, scripts, file includes, HTTP/2 and HTTP/3 are not supported. Embedded JSON/OData expression coloring and a language server are future work. It never exports tokens into process variables.

Inside `{{…}}`, IntelliSense suggests document variables, environment variables, built-ins such as `$guid`, and named requests. Environment variables have their own completion category; a document declaration that overrides one appears once as a document variable. After a named request, type a dot to continue with `response`, then `body` or `headers`. Completion also offers the JSON root `$` after `body.`. After sending a named request, try completion after `response.headers.`, `response.body.$.`, or `response.body.$.value[`. Keys requiring bracket notation are inserted with quotes. Projection suggestions sample up to eight items. You can invoke completion with Ctrl+Space.

## Editing and navigation

- Syntax highlighting uses the native HTTP editor's standard Visual Studio classifications: methods use Markup Node, targets use Text, HTTP versions use Type, header names use Keyword, header values use Literal, declarations use Symbol Definition, and placeholders use Markup Attribute. Headings retain Preprocessor Keyword coloring and `@name`, `@if`, and `@assert` use Keyword coloring. Body text remains plain except for placeholders. Colors follow Visual Studio's theme and Fonts and Colors settings. Use the outlining controls in the editor gutter to collapse multi-line request sections.
- Quick Info uses the native classified-text rendering path: a bold Identifier source label, String value previews, and Natural Language explanations/errors. Dynamic dependency explanations appear separately beneath the unevaluated preview. Font, size, popup styling, and zoom remain controlled by Visual Studio; no custom fonts or colors are applied.
- Editor diagnostics flag malformed guard and assertion comparisons, duplicate request names, unknown document or environment variables or named requests, malformed response selectors, and invalid sidecar configuration.
- Hover over a `{{...}}` reference for read-only Quick Info. Document variables show their effective value and identify overrides of environment variables; environment variables identify the selected profile. Named response references show a body selector or header from the current capture. Missing captures explain how to obtain a completed 2xx response; missing selectors or headers are reported separately. Sensitive response headers stay redacted. `$guid` and document variables that depend on it explain send-time evaluation without generating a value or resolving their response dependencies.
- Hover never sends, authenticates, or refreshes environment files or external providers. Response inspection runs asynchronously with cancellation and discards results after relevant edits, reruns, environment changes, eviction, or closing the buffer. Value preview content is limited to 2,048 UTF-16 characters and 20 lines, with a separate truncation notice when needed. Line breaks and tabs are preserved, arrays and objects use indented JSON, and truncation never splits a surrogate pair. Previews do not validate uninspected response data. Response scans read at most 64 Ki characters of decoded text and stop after an early selection, so a large token or a later selector can report that its preview is unavailable within that limit rather than loading the full body. Recursive document expansion is limited to 4 Ki characters for inspection.
- Use **Go To Definition** on a variable or named-request reference to jump to its document declaration. Environment variables have no document definition.
- Use **Rename** on a document variable or named request, from its declaration or a reference. Environment variables are not renameable. The popup starts with the current name selected. Enter applies the new name throughout the document, Esc discards the draft, and Undo reverts a committed rename in one step.
- On a literal declaration such as `@account1 = 11111111-1111-1111-1111-111111111111`, choose **Move to Environment Variables** to add it to the selected toolbar environment's profile in the nearest sidecar, or create a sibling sidecar when none exists. The declaration is removed only after the sidecar update succeeds. Other profiles are preserved and must receive their own values; an existing different value is reported as a conflict and is not overwritten. Declarations containing placeholders such as `{{$guid}}` are not offered. Undo restores the declaration in the editor; it does not undo the sidecar update.

JSON responses use a read-only Visual Studio JSON view when available. Use Ctrl+A and Ctrl+C, or the right-click **Select All** and **Copy** commands, to copy text from that view. Other response formats use a plain-text preview. Body, Headers, and Raw use the same VS-themed context-menu controls as Dataverse Explorer. Headers retain cell selection and include column headers when copying.

## Manual validation

1. Open the sample in each layout and confirm the response pane initially occupies no space. Choose Send Request and confirm it appears and stays visible after success, failure or cancellation. Reopen the document and confirm it starts hidden again. Also verify Send Request actions stay attached to their requests after edits, scrolling and zooming.
2. Execute WhoAmI and accounts; inspect body, response headers and the resolved request URL.
3. Switch environments and confirm the target label and `account1` resolution update from the selected profile. Create, edit, and delete a nearer `odata-client.env.json` while open and confirm it takes precedence; delete it and verify the parent profile is restored. Confirm completion and diagnostics refresh. Change environment during authentication and verify no request is dispatched to the new target.
4. Run a malformed request or unknown variable; confirm an actionable error without a network request. Try malformed JSON and duplicate profile names; verify diagnostics do not reveal variable values. Confirm that the document warning bar appears once, even in a split window. Confirm that **Open environment file** opens the nearest sidecar, and that the bar closes after you save a fix.
5. Start a request using either its link or Send at caret. Verify only that request shows Cancel Request and other links are disabled. Insert lines above the running request and cancel using its moved link. Check that all links reset after success, failure and cancellation. Also close during execution and reopen; verify the editor remains usable.
6. Check basic request syntax and placeholder coloring in dark and light themes, including incomplete requests, a long document, scrolling and edits that add or remove the header/body separator. Confirm body text with colons is not colored as headers. Check resizing the response pane in both layouts. Change the layout option with a document open: its current response should remain intact; close and reopen it to apply the new layout. Verify Send Request and Send at caret both target the visible pane.
7. On a saved copy of the sample, move a literal declaration into an ancestor sidecar and into a newly created sibling sidecar. Verify other profiles and entries remain intact, an identical value is reused, and a conflicting value is reported without being overwritten. Try a declaration containing `{{$guid}}` and confirm no action is offered. Undo the move and verify the declaration returns while the sidecar value remains. Also test a failed sidecar write and confirm the declaration remains.
8. In a designated test environment only, send the sample create request, then the retrieve request using its returned `accountid`. Confirm the retrieved account, then send the cleanup DELETE and verify removal. Test unresolved references before creating anything; cancel or fail a rerun and confirm the old capture cannot be used.
9. Hover over document overrides, profile-only variables, `$guid`, and a recursive document variable containing `$guid` in light/dark themes and split views. Confirm their source and evaluation explanations, and that hover causes no authentication, request, GUID generation, or sidecar refresh. Hover a named response before sending, after a successful send, and after rerun/edit/environment invalidation; distinguish a missing capture from a missing body property or header. Test bracket selectors, projections, redacted headers, large strings/arrays/objects, an early selector in a large stored body, and the scan-limit notice for a later selector. Move away or edit/switch environments while a hover is pending and confirm no stale tooltip appears.
10. Before sending anything, choose **Run Document** and review the environment and write methods. In a designated test environment, run a create, retrieve-by-capture, and cleanup sequence. Select earlier rows during the run and verify the selection and Body, Headers, and Raw remain available without another send. Test failure and cancellation: completed and failing results remain, and unstarted requests show Skipped. Confirm a manually captured value cannot satisfy a run reference and that run captures do not replace manual captures.
11. In split views, attempt overlapping sends and runs. Edit the document and sidecar while a run is active and verify the current run keeps its original snapshot, then switch toolbar environments and verify no later request is dispatched. Check large-body saving, eviction notices, result replacement, and closing the last view in both pane layouts.
12. Send a request with passing, failing, and unevaluable assertions, including one on a non-2xx response. Verify all results and the HTTP response remain visible, failed assertions prevent named capture publication, and a document run stops after a failed assertion. Verify an `@if`-skipped request has no assertion results and malformed assertion syntax prevents sending.

For styling comparison in Experimental Visual Studio, open equivalent `.http` and `.odata` samples under the same theme, Fonts and Colors settings, editor zoom, and DPI. Check the bold source label, value and explanation colors, description spacing, long-preview wrapping, and high-contrast readability. Test a 2,048-character value, a value exceeding 20 lines, and a supplementary Unicode character at the truncation boundary; confirm preserved line breaks, indented response JSON, and a separate readable truncation notice. Compare method, URL, version, header name/value, declaration, and placeholder colors; headings and `@name` intentionally remain distinct. Hover within a header value and edit its placeholder or header/body separator to verify classification boundaries refresh correctly.

Check result context menus in Body (JSON and plain text), Headers, and Raw under light, dark, and high-contrast themes, including switching themes while the document is open. Confirm menu backgrounds, text, hover/disabled states, and keyboard invocation match Dataverse Explorer; Copy and Select All must still work where supported by the control.

The old HTTP probe document is retained for investigation history; its timer and environment-file writer have been removed.

The response summary shows HTTP status, elapsed send/download time (excluding authentication), and response body size in bytes before decoding or formatting. Raw shows the managed request and response, including unformatted bodies; Authorization, Proxy-Authorization, Cookie and Set-Cookie headers are redacted. It is not a byte-for-byte wire capture; other application data is displayed as received.
