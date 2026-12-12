# FetchXML editor UI validation

The FetchXML options control preview visibility, initial location, and manual/on-save/on-change execution. The preview opens on the right by default. Right-click the results pane and choose **Move to bottom** or **Move to right** to move it in the current editor tab.

A single **Execute query** link appears above the document's fetch element. It executes the current document text, including edits made just before clicking. During execution both the inline link and the preview button offer **Cancel**. Explicit execution reveals a disabled preview for that document session.

With the editor focused, press **Ctrl+Shift+E** to execute the active FetchXML document. The shortcut is configurable under **Tools > Options > Environment > Keyboard** as `XrmTools.ExecuteFetchXmlQuery`.

When a query contains parameters, explicit execution opens a dialog with their defaults. For example, use `value="{{city:Brussels}}"` for an attribute value or `<param name="extraFilter" />` for an optional XML fragment. Overrides apply to that run. Automatic execution uses the defaults in the document.

The preview shows Ready, Running, Success, Error, or Canceled. Success includes the returned record count and Web API request duration; more-records information is preserved. Errors appear as selectable text. Previous rows remain available during execution and after failure/cancellation, with an explicit previous-results label.

The results toolbar uses a play icon to execute and a stop icon to cancel. The main **Copy** and **Save** buttons export the rows in the grid as CSV. Use the chevrons to choose JSON or Markdown. CSV and Markdown use the grid's display values, while JSON preserves raw values and types.

Use **Previous page** and **Next page** below the grid. The editor uses 500 rows per page by default, configurable in FetchXML Options. A query's explicit `count` takes precedence, and queries with `top` run without paging. Navigation uses the last successful run's query, parameters, and environment.

Choose **Save all results** from the **Save** chevron to export from page one. The export runs separately from the grid and can be canceled from its progress bar. When it finishes, the file replaces the destination. If it fails or is canceled, the destination is left as it was.

## Manual checks in the experimental VS instance

1. Open two FetchXML documents. Confirm each has one action above the fetch root (also with an XML declaration and comments), and independently execute different queries.
2. Move the results pane back and forth from the right-click menu. Verify that rows and selection survive the move and that the divider resizes the pane in the correct direction. Reopen the document to confirm it uses the location set in Options and remembers the size for each location.
3. Execute immediately after editing the entity or filter. Verify the latest query is used.
4. Verify success with rows and with zero rows, then cause a server or parsing error. Confirm error details are selectable and old rows are clearly identified.
5. Cancel a slow request; rapidly edit in on-change mode; close a view during execution. Confirm no stale response replaces newer results and no work starts after closing.
6. Verify manual, on-save, on-change, and run-on-open options. With preview disabled, automatic on-change/on-save execution should not run; explicitly executing reveals the preview.
7. Verify inline links track edits, scroll and zoom; check keyboard navigation and light/dark/high-contrast themes.
8. Sort rows and reorder columns, then copy and save as CSV, JSON, and Markdown. Check that the exported results follow the grid order, preserve Unicode, and keep quoted or multiline values in the correct column. Check the play/stop and split buttons by mouse and keyboard.
9. Run a query with `count="2"` against a table with more than two rows. Navigate forward and back, then edit the query without executing and verify that the pager still uses the original run. From a later page, save the current page and save all results in each format. Cancel a full export over an existing destination and verify that its contents remain intact.

## FetchXML language server

Open a `.fetch` or `.fetchxml` file in the experimental instance.

1. Open a `.fetch` file containing `<fetch><entity /></fetch>`. Check that the missing entity name appears as a FetchXML error in the editor and Error List.
2. Change `<entity />` to `<entity name="account" />` without saving. Check that the error clears. Break a closing tag and verify an XML error appears.
3. Open a second FetchXML file with an error. Fix or close the first file and check that diagnostics for the second file remain. Reopen the first file and confirm its diagnostics reflect the saved text.
4. Open an existing `.fetchxml` file with legacy schema attributes and verify that completion, execution, and saving work. In a project with an existing `Fetch1.fetch` in a subfolder, use **Add > New FetchXML file…** to create `Fetch2.fetch` in that subfolder. Create another query via **Add New Item** and check its FetchXML custom tool. Verify that both new files have no schema reference.
5. Check that element names, attributes, strings, and XML comments are colored. Collapse a multiline element and a multiline comment from the outlining margin.
6. Type `<` inside `fetch` and check for `entity`. Type a space after `filter` and check for `type`. Type the opening quote of a `condition`'s `operator` to see the operator list. Check manual completion with **Ctrl+J** as well.
7. Type `>` at the end of `<filter` and check for `<filter>|</filter>` with the caret at `|`. Undo once to remove the typed character and the inserted closing tag. Check that typing `>` inside a quoted value or a comment inserts only the typed character.
8. Select a signed-in Xrm Tools environment. Complete `account` in `entity/@name`, then complete `name` in `attribute/@name`. Open a `contact` link under `account` and check that `from` suggests contact columns and `to` suggests account columns. Check that relationship columns are listed first.
9. Try `operator="today"` on the account `name` column, and verify a metadata warning appears. Clear the selected environment and confirm the warning clears while XML and FetchXML diagnostics still work.
10. With a signed-in environment, execute `<fetch top="5"><entity name="account"><attribute name="name" /></entity></fetch>`. Check for one inline action and returned rows in the configured results pane. Save and reopen the file to check that no schema header is injected.
11. Add an attribute value parameter and an optional XML fragment. Verify the dialog opens with the defaults and can be canceled without rerunning the query. Execute with overrides and confirm the results reflect them while the editor text stays as entered.
12. Press **Ctrl+Shift+E** with a FetchXML editor focused and verify it runs the active document, including its parameter dialog if needed. Switch to OData and verify the same shortcut still executes the request at the caret. Check that the FetchXML command is listed in Visual Studio's keyboard settings.
13. In a project with a custom FetchXML template that reads `settings.return_mode`, add `<!-- fx.return_mode: single -->` before `<fetch>` and run the FetchXML custom tool. Check that the template receives the setting and that the generated query omits the comment and any legacy schema attributes.
14. Type `</` inside a nested element and accept the suggested closing tag with **Tab**. Check that it closes the innermost open element and adds exactly one `>`. Verify that typing `</` in a comment or attribute value does not offer a closing tag.
15. Select a Dataverse environment and complete a choice, state, or status value inside a condition's `value` attribute. Check that the list shows labels and inserts numbers. For a multi-select choice, try a `<value>` element under `contain-values`, including on a linked table referenced through `entityname`.

## Dataverse Explorer

1. Right-click a table and choose **Generate FetchXML query**. Verify that an unsaved `.fetch` document opens with `top="10"`, the table's logical name, and its primary name column or primary ID when available. Run it with **Ctrl+Shift+E**.
2. Drag a table into a blank FetchXML document for the same starter. Try dropping it inside the quotes of an `entity` name to replace that name.
3. Drag a column onto its table's `entity` or `link-entity` to add an `attribute`. Drag it onto a `filter` for that table to add an equality condition and put the caret inside the value quotes. Undo each drop with one **Ctrl+Z**.
4. Drag a one-to-many or many-to-one relationship onto its source `entity` or `link-entity`. Verify that the joined table and the `from` and `to` columns match the relationship direction. Drop a column onto an unrelated table and verify that no edit is made.
5. Switch to OData and verify that table, column, relationship, and key drops still behave as before.
