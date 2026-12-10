# PB → WSM freeze repair and background indexing

User reports a hang switching PB to WSM after searching l4400; background indexing request remains active.
Read-only evidence: process PID22376 ~5.6GB working set / 5.5GB private memory; legacy v2
JSON index 1,711,097,836 bytes; Windows Application Hang event1002 at14:27:18.
The source loads the entire JSON index into RAM and lays out every document section on the UI thread.

## Approved repair direction
- Preserve existing index files, original documents, Everything/PdfPig and current folder settings.
- Add SQLite/FTS5 on disk, streaming legacy JSON import on the throttled background worker.
  Metadata only in memory; document sections loaded only for matching candidates.
- Do not render complete PDF manuals in one WPF TextBlock. Compute matches off-thread, render
  one page/window at a time, retain full counts/locations, cancel and serialize preview extraction.
- Stop rebuilding custom folder trees on unrelated settings changes; budget all filename scans
  as background work too. Keep pause/resume independent of Cek isi and persist preferences.
- Regression tests: bounded reload allocations; lazy section rendering; actual PB/WSM switches;
  exact L4400 phrase counts/locations, persistence, cancellation, pause and malformed inputs.
- Publish/deploy only verified build, then measure memory and responsiveness with real documents.

Background priority/pacing, pause synchronization and persistence retry changes already exist in
source, not yet deployed when the hang was reported. Do not lose them during this repair.
