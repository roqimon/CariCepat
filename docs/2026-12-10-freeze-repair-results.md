# PB–WSM hang repair and background indexing — 10 December 2026

This report supersedes the JSON-index storage description in the earlier search/frontend reports. The repaired Release build is deployed at `D:\Apps\Search\CariCepat.exe` and running as PID 13240 at verification time.

## Evidence and changes

- The earlier process used approximately 5.6 GB working set; Windows recorded Application Hang event 1002. The v2 JSON index exceeded 1.7 GB. Its complete in-memory object graph and whole-manual WPF text layout were concrete memory/UI blocking problems.
- Content now resides in `content_index.v3.sqlite`, with FTS5 trigram candidate lookup and exact phrase verification. Only document fingerprints remain resident between searches. Existing JSON indexes and source documents are retained. Legacy import streams and commits one document at a time on the background worker; interrupted import resumes.
- Text preview extracts and calculates matches off the UI thread, serializes extraction, cancels superseded selections, and checks that the selected file is still current. WPF lays out one page or bounded excerpt. Match counts remain exact; locations use sparse checkpoints rather than one object per occurrence. Page and match navigation remain available.
- Content indexing uses a dedicated worker with Windows background CPU/I/O mode, pacing and incremental rescans. Filename scans also use background priority. Pause/resume is available under Indeks and in the tray, and is independent of Cek isi. Closing the search window leaves the tray worker active; Keluar ends the app and indexing.
- Selected preview is retained when periodic result refresh returns the same file. Unrelated settings changes no longer rebuild the custom folder tree.

## Verification

- Full regression run: **39 passed, 0 failed, 0 skipped**, 46.426 seconds, with real Everything checks enabled outside the sandbox. Result: `.verify-publish/freeze-test-results/freeze-regression-final.trx`.
- Real PB L4400 and WSM L4400 were extracted, alternated twice, and measured/arranged as WPF previews. PB renders: 203/49 ms, 6,301 visible characters, 135 exact `l4400` matches. WSM renders: 8/5 ms, 67 visible characters on the selected page, 358 exact matches. This measures prepared UI layout; initial PDF extraction has additional time.
- Actual WSM crankshaft phrase/count/page regressions pass, as do streaming legacy import, bounded cache reload allocation, dense match allocation, Unicode/source-offset parity, cancellation, pause persistence and transaction failure/retry tests.
- Published and deployed application/provider DLL SHA256 values match. SQLite managed dependencies and win-x64 native library are deployed. Existing running Everything.exe was unchanged; its copy was skipped because it was in use.
- Live app launched successfully. During legacy migration, observed working set ranged approximately **420–718 MB** and `Responding=True`; the new database grew from 189 MB to 388 MB, confirming ongoing disk work. These are observations, not a fixed RAM limit. WebView2 uses additional processes; subsequent files/searches may change memory use.
- Live accessibility inspection confirmed responsive search, result navigation and an original PDF preview while migration ran. Automatic desktop input for PB→WSM was stopped because user input was detected repeatedly. The specific PB↔WSM check above is the automated WPF integration test, not a claimed completed live click sequence.

## Preserved state and remaining work

- User folder `D:\`, extension exclusion `.json`, theme System, StartMinimized=true and RunOnStartup=false preserved. BackgroundIndexingEnabled=true explicitly enabled. The temporary visible-start test preference was restored.
- Runtime/settings backup: `.background-backups/freeze-runtime-20261210`.
- First migration and whole-drive indexing are still in progress. Content results become available incrementally; filename search remains available. Index size on disk can grow, and indexing consumes CPU/I/O despite its lower priority. This repair addresses the demonstrated hang mechanisms; it does not establish that every possible crash has been eliminated.
