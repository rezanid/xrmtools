# OData URL parser

The CLI parses the request target using the [OASIS OData 4.0 URL grammar](https://docs.oasis-open.org/odata/odata/v4.0/errata03/os/complete/abnf/odata-abnf-construction-rules.txt). The [4.01 grammar](https://docs.oasis-open.org/odata/odata/v4.01/os/abnf/odata-abnf-construction-rules.txt) describes additional syntax that the editor can accept, including `in`. Dataverse completion offers explicit dollar-prefixed option names.

1. A forward-only lexer reads the original request target as a span. Tokens and syntax nodes use UTF-16 offsets into that text. String literals, escaped URI characters, and Xrm Tools placeholders retain their original bounds.
2. The URL parser builds resource segments, argument lists, query options, projection lists, and nested option groups. A precedence parser builds common expressions inside filters, sorts, aliases, and operation arguments. At the top level, only literal query boundaries end an opaque value.
3. Missing nodes and bounded recovery let the parser return a tree during editing. A separate tree walk checks terminal path segments, lambda structure, and several system-option contexts. The corpus probe enables stricter URL checks and supplies the expected literal or identifier production for standalone cases. Parsing and syntax validation use no metadata or network requests.
4. The language server caches the tree and its diagnostics for each unchanged request target. Completion uses the tree and the existing Dataverse schema cache to resolve entity sets and navigation properties.
5. When the selected environment's CSDL is available, the binder walks the same tree and issues at most one schema warning per request. It reuses the completion metadata fetch. The server recomputes warnings when the environment or metadata snapshot changes and caches each request's binding result against that snapshot.

| Syntax | Editor representation |
| --- | --- |
| Relative and absolute paths, keys, casts, qualified names, and operation calls | Spanned resource segments and argument expressions |
| `$select` and `$expand`, including nested groups | Projection items with paths and child options |
| `$filter`, `$orderby`, `$compute`, `$search`, and aliases | Expression trees or expression lists |
| `$apply` transformations | Calls, paths, and transformation expressions |
| Other system and custom options | Spanned values retained for extensions |

The binder resolves resource names, common key literals, properties and navigation paths in projections, filters and sorts, type casts, and action and function routing. It uses CSDL import names, operation binding types and cardinality, and the argument names in function calls. It checks named key properties and common literal types. Expression type checking, lambda predicate validation, and Dataverse-specific capability diagnostics require further work.

Entity-set key completion offers primary key names from CSDL and alternate key names from [Dataverse table definitions](https://learn.microsoft.com/power-apps/developer/data-platform/define-alternate-keys-entity). Completion and diagnostics share one on-demand, cached request for the environment. The editor offers unused members of a key only when the names already entered belong to that same key.

Completed named key predicates on entity sets also use that cache for diagnostics. A warning identifies duplicate columns, suggests columns missing from a composite key, or reports that the combination matches no declared key. The language server publishes these warnings once it has complete key metadata for the table.

Operation completion uses the existing CSDL snapshot. It offers function imports for GET and action imports for POST at the service root. Later path segments offer qualified bound operations compatible with the resource type and its cardinality. The completion details display signatures, and function argument lists offer unused parameter names and their EDM types from matching overloads. Clients with snippet support place the caret inside the parentheses when inserting a function that takes parameters. For POST actions, JSON completion uses the parameter types for properties inside nested objects and collections and honors compatible `@odata.type` annotations. Both contexts offer Boolean and enum values in their respective URL or JSON forms. Operation and root completion lists ask the client to refresh as the prefix changes.

Completed calls and action bodies validate overloads, explicitly non-nullable required parameters, and supported literal types. JSON checks also cover collection elements and known nested properties. Inline `Core.OptionalParameter` annotations allow an argument to be omitted. Function aliases and editor placeholders defer value checks until execution.

Lambda completion in `$filter` resolves the collection type from the request path and the cached CSDL. It offers properties and navigation paths after an `any` or `all` alias, including within expanded collections. A nested lambda can reference an outer alias or reuse its name for the inner type. `$it` refers to the resource identified by the request path, including inside an expanded filter.

The [OASIS ABNF results](ParserConformance.md) record the current coverage and how to rerun the corpus.

The request document folds adjacent, indented GET query options into the request target. Start with `?` when the request line has no query, and begin subsequent options with `&`. Source spans for each physical line let completion edits and diagnostics map back to the original document. Headers and the blank line before a body retain their usual syntax.

In Visual Studio, the classifier recognizes JSON in request bodies and reuses the native JSON property classification when available. It keeps editor substitutions visually distinct. The same URL lexer drives highlighting for request targets and continuation lines. Action payload completion can suggest the `@odata.type` property and compatible concrete Dataverse entity names for its value. The selected type then supplies the object's properties.

Ordinary `$filter` expressions offer columns, navigation properties, common string functions, comparison and logical operators, and Boolean or enum values where the left operand supplies a known type. Collection navigation paths offer `any` and `all`.
