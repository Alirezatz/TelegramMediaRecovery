## Changelog

All notable changes to this project are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses
[semantic versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [1.4.0] - 2026-12-29

### Added

- Choose **More options → Compact file list** to see more rows. The desktop app remembers row density and pane widths.
- Expand image, animation and video previews and press **Esc** to restore the layout.
- See active filters above the results and estimated cache dates in wide lists.

### Changed

- Hover over the saved export folder beside **Export checked** to see its full path, or click it to change the destination.
- The desktop start screen explains that scanning leaves the source folder unchanged.

### Fixed

- Keep the count of checked files hidden by browsing filters visible on narrow screens, even when the estimated export size wraps.

## [1.3.0] - 2026-12-14

### Added

- Use a two-piece play icon for the desktop executable and window, with separate artwork for small sizes.
- Switch between English and Simplified Chinese in the desktop app, CLI, and HTML reports.
- Review checked files in one view, including files hidden by the current filters.
- Check files from the preview, control animated sticker playback, and open the skipped report from the export summary.
- Open previews directly from row thumbnails and record unknown stream lengths in CSV and JSON.

### Changed

- Use a consistent desktop palette, typography, and keyboard focus treatment. Narrow windows switch between files, filters, and preview.
- Keep the list visible after narrow-window exports by moving scan diagnostics and the activity log to a popup.
- Use typed filters and sorting in a media list module that also owns checked-file totals.
- Reuse the current media order when search and filter criteria change.
- Give the initial desktop workspace source actions, show live counts in narrow filters, and keep playback controls above the scrolling preview.
- Lead HTML reports with export outcomes and show named media links, with report links when CSV is available.
- Suspend sticker playback while minimized and cancel thumbnail requests when the files pane is hidden.
- Stream JSON and HTML reports to disk and limit gallery buffering to the previews shown.

### Fixed

- Honor `--max-size` for orphan files using the full cache payload size.
- Record the read failure for each plain cache entry in the CLI's `skipped.csv`.
- Retry cleanup of released preview files held open by an external player.
- Count written files, bytes and duplicate skips accurately during parallel CLI extraction.
- Keep the current desktop catalog and checks while editing the source or after a failed or cancelled scan.
- Keep CLI output outside the source and preserve earlier files and reports when reusing a destination.
- Register content digests only after publishing files, skip oversized orphans in full, and export recognized documents such as PDF.
- Preserve the desktop catalog when all indexes are unreadable and retain the source input after rediscovery.
- Keep dragged pane widths on window resize, accept fractional size filters, and keep new operations disabled throughout window closing.
- Show the date filter placeholder in the selected language and reveal the Files pane after scanning a new source.
- Show the original-length warning in HTML reports even for contiguous streams.
- Keep the file list usable in short windows while editing the source or after a scan fails.
- Preserve unknown cache dates in exports and exclude them from desktop date ranges.
- Restore a visible preview by cache identity after rescanning the same source.
- Keep near-full coverage below 100% in display labels and preserve its numeric value in manifests.
- Recover matching copies across companion indexes and generation changes, and report the actual failing place.
- Reject malformed bundled stores and all-zero cache keys while preserving the readable index prefix.
- Resolve folded 64Gram tails using the native part layout and verify every public stream reader callback.
- Respect truncated RIFF, ISO file type boxes and later ADTS frames in strict exports.
- Preserve confirmed AAC after frame eviction and complete the first playback or open request after an audio reclassification.
- Refresh unavailable documents on retry and let users reopen a selected preview after cancellation.
- Recognize both partial filename conventions when resuming old manifests and include GIF files in the CLI `gif` alias.
- Prevent incomplete CSV records and invalid CSV or JSON coverage evidence from suppressing a new recovery.
- Reject empty stream plans and publish the destination only after verifying the winning fragments.
- Preserve WebM and Matroska length evidence at the inspection limit and flag truncated document identifiers.
- Honor cancellation during export folder selection and update missing video data on preview retry even with a cached cover.
- Apply fractional size thresholds to whole bytes and report saved and skipped items with `TMR_VERBOSE=1`.
- Keep existing reports intact when a standalone CSV, JSON or HTML write fails.
- Preserve ISO length evidence and verified WebM types after slice eviction. Ignore fully covered slices when comparing preview content.
- Report progress during plain cache extraction and record the failing header place and reason with `--require-header`.
- Reject stale scan results and mixed selections, and ignore delayed row events from a previous desktop catalog.
- Apply keyboard actions to the focused row and recreate missing or truncated media previews when reopened.

## [1.2.0] - 2026-11-25

### Fixed

- Recover orphan place files from cache buckets without exporting indexed values a second time.
- Count successfully recovered streamed files and orphans toward the per-database limit. Rejected streams leave room for later files.

## [1.1.0] - 2026-11-15

### Added

- Cache-usage filters for media bodies, profile pictures/icons, thumbnails/covers, stickers and unknown roles.
- Per-item classification explanations and cache-usage fields in CSV/JSON export manifests; unknown roles remain visible when excluding avatars and thumbnails.
- Desktop workflow: choose source, scan without exporting, filter and preview media, then export checked items.
- Virtualized media list, bounded thumbnail cache, local WebP decoding and animated Lottie sticker previews.
- On-demand audio/video preview, cancellation, export progress and separate output directories for each run.
- English desktop labels, resizable filter/preview panes, smaller-screen layout and search/cancel shortcuts.
- A reusable `RecoverySession` with scan, preview and selected-export interfaces, plus core and WPF regression tests.

### Changed

- Retain stream source ranges instead of decrypted buffers; write verified fragments in one pass with bounded value leases.
- Share index replay and report output between desktop and CLI; use four scan workers, a bounded value pool and batched AES-CTR.
- Split preview scheduling, thumbnail loading and typed filtering from the main view model; reuse raw animation surfaces, bound the visible-first thumbnail queue and avoid redundant sorting.

### Fixed

- Recalculate export coverage, fragment counts and partial filenames after cache eviction, retaining previously verified tail extents.
- Record selected-export failures in skipped reports and wait for preview work when closing.
- Defer the final window close until the current Closing event returns, including idle and repeated-close paths.
- Reset playback when switching previews, lock checked items during export, and update empty-result messages.
- Report scan progress across all databases and ignore stale progress callbacks.
- Support official Telegram 32/48-byte Store records alongside the original 64/80-byte variant.
- Stop index replay at an invalid bundled Store part, preserving earlier valid entries.
- Group streamed fragments by both halves of the base file key and retain their offsets when metadata slice zero is absent.
- Count overlapping parts once, retain longer overlapping data, and use 64-bit output offsets.
- Compare streamed content hashes for de-duplication instead of comparing only fragment layouts.
- Align CSV row fields with the header, and correct the synthetic local-key writer's logical length.

## [1.0.0] - 2026-10-03

First release.

### Added

- Local key derivation for both the modern (`key_datas`) and the legacy
  (`<hash>/maps`) layouts, with 256-byte and 64-byte keys.
- TDEF container reader that validates the per-file SHA-256 header, including
  the byte-range lock a running client takes on the first four bytes.
- Binlog reader for `Store`, `StoreWithTime`, `MultiStore`, `MultiRemove` and
  `MultiAccess`, including the 24-byte `EntrySize` field that a naive parser
  misreads as 3 bytes.
- Cache version discovery: the live `version` folder plus older generations,
  resolved by checksum so a stale folder can never inject the wrong bytes.
- Reconstruction of streamed media from `media_cache`: contiguous slices,
  complex part maps, and good headers with the first slice folded in.
- Assembly straight to disk, so a multi-gigabyte video never has to fit in
  memory.
- Content sniffing for 30+ container formats, including telling a gzipped
  Lottie `.tgs` sticker apart from a real gzip archive.
- Recovery of TDEF files that no live binlog entry references.
- SHA-256 de-duplication across accounts and databases.
- CSV and JSON manifests, a skipped-values report, and a self-contained
  offline HTML gallery.
- WPF desktop app and a headless CLI front end.
