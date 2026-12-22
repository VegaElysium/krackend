# Orchestration domain and owner selection

The orchestration form owns its domain/owner autocomplete implementation in
Krackend Control Plane WebUI; these fields do not use a shared Zoorce combobox.
The correction stays in that reusable Krackend UI package and is inherited by
hosts using that package, including Hydra. It does not change KnOwl's separate
forms or claim a shared Zoorce component change.

Both fields identify themselves as comboboxes, show search placeholders and a
dropdown indicator, and expose listbox options. Arrow keys navigate, Enter selects,
Escape closes, and typing over or clearing a selection invalidates its hidden
identifier. Selecting an option clears the corresponding stale required error.
Out-of-order network responses and responses arriving after blur/close are ignored.
Suggestion text is inserted as text, not HTML.
When the popup is expanded, Escape is consumed without bubbling into the parent
dialog. A subsequent Escape with the popup closed remains available to dismiss
the dialog. Empty/error feedback uses a separate live status element outside
the closed listbox; the combobox never reports an open list with no options.

An exact active key returned in suggestions immediately resolves its identifier.
Submitting a typed exact key also resolves it on the server before required-ID
validation, so the exact match need not be within the first 20 suggestions.
Only the resolved identifier error is cleared; unrelated form errors remain.
Unresolved keys and unsupported providers show a selection instruction instead of
inventing an identifier. Keys use the stored spelling after trimming; partial
keys, inactive entries and unrelated matches cannot be resolved automatically.
An existing provider implementing only the older application interfaces can
still select suggestions; exact lookup has an explicit unsupported fallback.

Validation commands:

```powershell
dotnet restore tests/Krackend.Sagas.Orchestrations.Tests
node --test tests/client/orchestration-catalog-lookup.test.mjs tests/client/orchestration-catalog-lookup-dialog.test.mjs
dotnet test tests/Krackend.Sagas.Orchestrations.Tests --filter 'FullyQualifiedName~ActiveCatalogKeyLookupTests|FullyQualifiedName~ControlPlaneOrchestrationsPageModelTests|FullyQualifiedName~OrchestrationCatalogLookupHttpTests'
```

The Node behavior tests use an isolated DOM port with EventTarget dispatch.
The dialog integration tests load the actual resolved Foundation JavaScript from
the NuGet assets of Control Plane WebUI and run its real parent handler with a
bubble-capable DOM port. Restoring the .NET project first supplies that dependency.
They check selection, keyboard state, stale errors, replacement, closing and races.
The HTTP tests exercise compiled Razor rendering, antiforgery and actual form
binding for typed-key success and unresolved selection. These are not a claim of
browser visual QA. QA should verify both comboboxes in the deployed host, pointer
and keyboard selection, editing/replacement, clearing, empty/network-error states,
exact keys absent from the first suggestion page, and screen-reader feedback.

No schema migration is required. Deploy the matching Control Plane Application
and WebUI packages together through normal candidate gates. Rollback restores the
prior matched package/image candidate; no catalog data migration is performed.
