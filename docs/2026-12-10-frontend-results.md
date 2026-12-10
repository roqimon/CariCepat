# QuickFind frontend update

Reference: `Dark.png` and `light.png` in this directory.

## Installed changes

- Retained the existing C#/WPF application and search engine.
- Compact floating search: 520 × 420; expanded reading window: up to 1280 × 760,
  bounded by the current display work area. The expanded window remains open on deactivation.
- Expanded sidebar: Pencarian, Indeks, Pengaturan. Narrow results list and dominant preview.
- Consistent native typography, compact file rows with actual file icons/path/match counts,
  refined blue light palette and violet/slate dark palette, keyboard focus and hover states.
- Actual source filters: Semua, Nama file, Isi dokumen. The content-only filter resets when
  content searching is disabled, avoiding a persistent empty-result state.
- Real index status, cached-document/error counts, folder list, add/remove additional folders,
  start/stop indexing, and per-document failure details. Unknown total work uses an indeterminate
  progress indicator; no mock percentages or fabricated results are displayed.
- Native PDF preview, paper-style text Finder, existing image/folder/table/native Office preview
  paths. Finder's original-view toolbar remains available for empty keywords/extraction errors.
- The same discoverable HWND/taskbar entry is kept across modes to prevent native window
  recreation from hiding the compact launcher during a mode transition.

## Verification

- Existing WPF mode test failed on the prior compact layout, then passed after the redesign.
- Finder toolbar empty-keyword regression failed before correction, then passed.
- Full search/frontend suite: 32 tests passed outside the pipe-restricted sandbox; no skipped tests.
  Result file: `.verify-publish/frontend-test-results/frontend-regression.trx`.
- Release publish passed without warnings. Deployed CariCepat.dll matches the published package.
- Actual desktop visual checks: expanded dark and light themes, filename query WSM L4400,
  real 381-page PDF preview, compact launcher, compact-to-expanded switching, and index panel.
- Index panel displayed actual snapshot: 103 cached documents, 0 errors, 3 default folders.
- Original system-theme and startup-minimized preferences were restored after visual testing;
  current user folder choices were preserved.

## Boundaries and rollback

The reference boards include renderer-specific document thumbnails and graphical overlays.
The implementation uses the existing native PDF viewer/Office handlers and accurate text Finder;
it does not fabricate document thumbnails or add original-PDF coordinate overlays. Folder defaults
remain Documents/Desktop/Downloads; only additional folders can be removed in the new panel.

Original frontend sources and the previous runtime/settings backup are under:
`.frontend-backups/20261210-140033/` (runtime files in its `runtime` subdirectory).
Close CariCepat before restoring its previous runtime DLL/PDB files. Search indexes need not
be deleted or rebuilt to roll back the frontend.
