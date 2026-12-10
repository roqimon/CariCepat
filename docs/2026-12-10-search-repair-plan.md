# QuickFind search accuracy repair

User approved continuing the audit recommendations through repair on 2026-12-10.
The audited code paths and Phase F repair proposal are the design baseline.

## Intent and constraints
Preserve C#/WPF, Everything and PdfPig. Repair actual PDF phrase matching, use identical
phrase semantics in cache/live/Finder, preserve locations, avoid truncating indexed text,
and search configured folders without the arbitrary 1,500 candidate ceiling. No fabricated
results. Keep the existing production index; build and validate with separate test caches.
SQLite/FTS5 remains an evaluated future performance migration, not a prerequisite for accuracy.
No Git repository exists; .repair-backups holds the original source and deployment artifacts.

## Execution plan
- [x] Add failing regression tests: L4400 page 50, false phrase matches, content beyond 100k.
- [x] Introduce document sections, exact normalized matching and original offset mapping.
- [x] Reconstruct PDF text using existing PdfPig; retain page/glyph references. Parse Office
      runs, workbook relationships/shared-string cells and presentation slide order semantically.
- [x] Route live search, versioned cache and Finder through the same extraction/matching code.
- [x] Serialize index runs, retain complete sections, report per-file errors, and refresh changed
      documents incrementally. Preserve legacy cache until a successful per-file update.
- [x] Replace capped live candidate sampling with cancellable enumeration of configured content
      folders plus indexed filename hits; expose coverage and errors in existing status text.
- [x] Diagnose Everything connection with actual SDK errors/version/instance evidence and fix
      the confirmed compatibility or instance issue without replacing the integration.
- [x] Run regression suite, real L4400 integration checks and publish to an isolated output.
- [x] Review changes, preserve rollback, deploy verified binaries and test process/WPF controls.
- [ ] Capture visual UI smoke test; helper could not target the floating window. See results.

## Validation and risks
Tests must cover two phrases on page 50, ten crankshaft-sleeve matches, locations, repeated
matches, Unicode whitespace, no cross-section false phrases, Office rich text and shared
strings, cancellation, persistence/reload and stale extractor versions. Multi-column PDFs
remain corpus-dependent; do not promise OCR or original-PDF overlays without implementing them.
Record actual outcomes below; no production cache rebuild or deletion is part of deployment.

## Execution record
- Baseline backup created under .repair-backups before source changes.
- Independent audit found Everything.exe 1.5.0.1423b at root, but packaged lib/everything
  contains 1.4.1.1009 while the integration uses SDK3 (for Everything 1.5).
- Connection failure inside the sandbox was AccessDenied; the same SDK connects outside it.
  Existing private Everything index remains empty; real native fallback filename search passes.
- Independent review's three P2 findings were corrected: PPTX explicit breaks, plain-text
  Finder routing/query consistency, and readable files lost on child traversal errors.
- Final verification: 31/31 tests passed outside sandbox; deployed binary hashes match Release;
  three real L4400 manuals indexed with zero errors; legacy cache hash unchanged.
- Full evidence and remaining verification boundaries: 2026-12-10-search-repair-results.md.
