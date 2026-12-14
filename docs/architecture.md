# Architecture

## Entry points

`TelegramMediaRecovery.Core` has no UI dependencies. Its two public workflows share the same key,
container, index and media readers:

| Front end | Core interface | Workflow |
|---|---|---|
| Desktop (WPF, MVVM) | `Browsing.RecoverySession` | choose source, scan, browse and preview, export checked items |
| CLI | `Extraction.ExtractionEngine` | discover and extract in one run, with command-line options |

The desktop does not run a full extraction to populate its browser. A scan reads and validates cache
values, identifies formats and retains only `RecoveryItem` metadata and source references. It creates
neither an output directory nor a decrypted media library. The browser currently uses indexed entries;
the CLI's orphan scan is a separate capability.

`ExtractionEngine.Run` accepts a local key for the default profile or explicitly selected accounts
from one profile. `LocalKeyLoader.LoadProfile` loads a key for a named profile. `RunWithPasscode`
handles mixed profiles by binding each discovered account to its own key and reports skipped profiles.
Legacy map directories that match a profile's on-disk name belong to that profile. Account folder names
and modern key filenames establish that association even when their databases or wrapped keys are unreadable.
A standalone backup with a single unassigned legacy map directory can use that directory as a fallback.

## Shared readers

| Module | Responsibility |
|---|---|
| `Crypto.LocalKeyLoader` | local passcode and `key_datas` / legacy key loading |
| `Containers.TdfContainer`, `TdefFile` | bookkeeping and encrypted cache containers |
| `Cache.CacheDatabaseLocator`, `CacheVersionStore` | account, database and generation discovery |
| `Cache.CacheBinlogReader` | sequential record replay; compact and wide-entry layout detection |
| `Cache.CacheIndexReader` | shared generation merge, warnings and current-index precedence |
| `Extraction.CacheValueReader`, `CacheValueLease` | version fallback, pooled decryption and XXH32 verification |
| `Media.MediaSniffer`, `MediaInspection` | identify formats and derive minimum lengths from verified headers |
| `Media.EbmlMediaProbe` | identify WebM and Matroska and track verified document and Segment boundaries |
| `Media.StreamHeaderProbe`, `AdtsFrameChain` | follow verified headers across slices and track consecutive AAC frames |
| `Media.SliceLayoutReader` | decode slice framing and resolve candidate layouts |
| `Media.StreamedFilePlanner`, `StreamExtentMap` | group slices and combine their verified output ranges |
| `Media.StreamedFileWriter` | assemble known parts without allocating the entire output file |
| `Extraction.RecoveryOutput`, `StagedFile` | validate and open the destination, then stage and publish individual files |
| `ContentDigest` | compute the SHA-256 of published bytes for preview comparisons, extraction and resume |
| `Reporting.RecoveryReportWriter` | shared CSV / JSON manifests, skipped entries and local HTML gallery |
| `Reporting.CsvManifestReader` | read complete CSV records for history lookup and digest lists |

Cache checksum verification proves the cached bytes match their index entry. It does not identify a
source message, establish that saving was restricted, or prove that an entire original stream is cached.
The desktop presents those limits explicitly. Cache dates are estimates of cache access, not message dates.

Each database scan selects its generation directories once. Index replay, checksum lookup and the
CLI orphan scan share that selection. A directory with no index can still supply verified bytes.
An open desktop catalog checks its scanned locations first, then tries the last verified relocation for
that entry. It retains the location across failed reads until a new relocation verifies.
A miss lets the preview or export refresh the current indexes once per database, including
generations that reuse a scanned directory name.
The refresh collects locations that match the selected key, size and checksum before ordering the copies.
The refresh also tries a remembered place across the new generation list, even if the latest index
no longer references it. The reader verifies each value's bytes before use. When all copies fail,
the report pairs the selected error with the place that produced it.
Within a generation, a complete `binlog-ready` defines the live keys. A readable `binlog` can still
identify matching physical copies and places to exclude from orphan recovery. A partial replay
keeps its diagnostic offset and any validated entries. If a write
ends inside an encrypted block, index replay uses the preceding complete blocks and reports the cut.
For a repeated key, the first index in recovery order supplies the metadata. Matching logical lengths and
checksums allow alternate physical locations. The index retains the actual directory for each location,
so two backup folders with the same numeric version remain distinct. The reader tries the indexed
locations first, including case variants of the same place, and then looks for copies moved by rotation.
Both the reported place and generation come from the verified copy. A directory retired during the orphan
scan produces a database warning and the scan continues.
An existing marked directory comes first, and `--live-version-only` selects it even if its index is
unavailable. The reader estimates the order of other generations from filesystem timestamps and uses
generation numbers to resolve ties. Without a usable marker, live-only selection picks the first
indexed directory in the estimated order, or the first physical directory when all indexes are absent.
The orphan scan excludes every location still referenced by a selected generation, including locations
superseded by a newer record for the same key. A companion prefix can supply matching copies for keys
already selected by the primary indexes. If both indexes are interrupted, historical recovery can also
take additional keys from the companion. In either case its indexed locations are excluded from the
orphan scan. The scan recognizes and reads each candidate on one file handle. It counts each unindexed
place ID once and tries older copies after read or filter failures.
A recovered copy clears earlier failures. If every copy fails, the skipped report gives priority to a write failure,
then keeps the first failure in generation order.

`Media.CacheUsageClassifier` derives a separate role from recognized Telegram key namespaces and sticker
tags. `RecoveryItem.Usage` distinguishes profile pictures, thumbnails/covers, stickers and media bodies
without decoding image contents or retaining extra media buffers. Unknown keys remain unknown. The UI
can exclude profile pictures and thumbnails while preserving unknown media; CSV and JSON manifests keep
the role for exported files. This is independent of the file's container, completeness and saving restrictions.

## Recovery session

`RecoverySession` owns the source key, the current scan identity and temporary preview leases.
The caller disposes the session when changing source or closing the browser. Items from a previous
scan or another session cannot be previewed or exported through it. Each catalog shares one
`ScanIdentity`, so the session can validate selections without retaining a second collection of items.
Manual selection and desktop discovery use the same key-container framing checks. A recognized
key layout at the selected path takes precedence over its `tdata` child. The probe reads the container
header and array lengths. The selected key is checked and unlocked when the session opens.

- `CatalogScanner` merges indexed entries from discovered generations and verifies their available
  values. It returns candidates, unreadable/unrecognized counts and index warnings. Up to four workers
  identify files. The caller collects results in source order and reports progress between batches.
  Only a successful scan can replace the current catalog. If a newer scan has already published its
  catalog, the older call throws `InvalidOperationException`. Failed and cancelled scans leave the
  current catalog usable.
- `ReadPreviewBytes` reads a selected bitmap or sticker into memory, limited to 64 MiB. For scaled
  PNG and BMP previews the desktop requests the target dimensions from Windows Imaging Component.
  SkiaSharp handles other supported bitmaps and provides a fallback for older BMP encodings.
  Skottie renders TGS animations.
- `CreatePreview` assembles just the requested video or audio into a disposable temporary file.
  WPF's `MediaElement` plays formats supported by the installed Windows codecs. The user can also
  open the temporary file in an external player. A video with a readable cached cover is assembled
  on the first playback or external-open request. Matching cover candidates are tried in descending
  order of size. Explicitly opening the selected row can retry a failed preview. A materialized media
  preview is tied to the source state from which its bytes were read. `RecoveryPreview` checks the
  temporary file's length before reuse and external handoff. If the read identifies audio
  inside a provisional video container, the active request keeps the verified file and clears the cover.
- `Revalidate` refreshes an unavailable or partial document on explicit preview without copying the
  complete file into a preview buffer. It shares the selection, cancellation and revision checks of
  `ReadPreviewBytes`.
- `Export` processes the checked candidate identities only. It creates a unique run directory outside
  the source, stages each file before moving it into place, and never overwrites an existing output.
  Export does not deduplicate away separately selected identities. It rechecks source values because
  a live Telegram client can evict them after scanning. Size, coverage, fragment count, recognized format
  and the published path use the actual export result. A previously verified trailing extent is retained when its
  source slice disappears, so tail eviction also produces a visible gap. Both previews and exports
  send changes in verified coverage to the active catalog. A subsequent successful read can restore
  a file to its previous filter and export eligibility. An unreadable file stays checked for retry.

Cancellation is checked during database discovery, between records and groups, and during stream writing.
Cancelling export preserves completed files and produces reports for them. The exporter removes failed
or cancelled staging files. The application releases inline-only temporary previews when the preview
changes or the session closes. Before passing a path to the shell, it records a one-minute deadline
for the external player to open that file. Session cleanup respects the deadline and retries while a
player holds the file. On launch, the app checks previous preview directories for registered files to
clean up. A live session holds its ownership journal open, and cleanup only deletes files registered
in the journal. Recovery keeps the source read-only. `CacheSource` enumerates the source directory roots
and aliases across the unfiltered cache layout, including linked legacy map directories. Place files and
linked bucket directories use the same bucket name rule. The export opener checks and writes to the same
resolved destination, preserving the Windows path spelling needed to access it. Windows compares final
directory paths from open handles. Linux compares the device and inode identities of existing target
ancestors with the source directories. Incomplete source discovery or an unverifiable destination stops
export before directory creation. The desktop distinguishes source verification failures from folders
the user can replace.
Media and reports share exclusive temporary-file creation, publication, and cleanup. Each completed report
is published independently. Standalone report writers preserve any previous file until the replacement
has been written and closed. JSON rows are projected during serialization. The HTML writer counts every
file but holds at most 400 previews per account, database and media kind and writes directly to the stream.
The result records media write failures and report write
failures alongside the files already saved. The CLI uses exit code 1 for a write failure, even when another
profile is locked, and exit code 130 for cancellation. The desktop records cancellation through report
publication and sends the final progress notification after recording the result.

## Streaming identity and assembly

`StorageFileLocation::bigFileBaseCacheKey()` reserves the bottom nine bits of `key.low` for slice
numbers, and `Reader::CacheHelper::key(n)` adds the slice number. The complete group key is
`(key.high, key.low & ~0x1FF)`. Grouping by `high` alone merges unrelated documents. Inferring a header
from the lowest surviving entry shifts a stream when its actual header was evicted.

For each file, slice 0 contains header data; body slice `n` starts at `(n - 1) * 8 MiB`. A value is
either contiguous bytes or an explicit part map. Header map offsets are file-absolute; body map offsets
are relative to their slice. A good header can also contain the first body's map.

The resulting plan keeps source entries, byte offsets and a small format prefix. An extent map
normalizes overlaps while fragments arrive. An earlier part offset wins, with the longer part winning
at an equal offset. The writer consumes newly winning ranges before their
source lease is released. Ordinary signatures use the contiguous verified prefix. The bounded ISO box walk
can follow a declared offset into another verified range. A fully verified extension atom can lead to a
QuickTime movie atom or further length evidence. A known atom's extended-size marker establishes that its
header needs at least 16 bytes, even when the length field is missing. During a scan, the planner follows
the box chain while the current value is still leased and retains small header samples. It keeps at most one mapped header lease so later body
slices can make previously verified distant bytes reachable. Later winning ranges update the affected
bytes in each sample. If the box limit leaves a plausible cached header unexamined, strict recovery
skips the file with an incomplete inspection reason.
Export and preview assembly can read the written ranges back from the staging file or preview buffer.
Export hashes the completed output, including zero-filled gaps. The plan retains source locations and offsets.

`CacheValueReader.Open` lends checksum-verified memory and identifies the physical generation that supplied it.
The scan retains the complete indexed group so a later export can recover a fragment that reappears.
The catalog counts verified fragments, and exports report the count and latest cache access from the actual read.
The actual read can refresh the row's media type and cache date, its filters, and the current preview.
A published file matching the open preview allows playback to continue at its previous position.
The manifest identifies a stream by its base key and records the place, physical generation and
stored size of the fragment supplying the earliest recovered byte.

The lease owns the memory until disposal. Its dedicated pool
keeps at most two returned arrays per size bucket, up to 16 MiB per array, and clears returned buffers.
Gzip identification skips optional member fields and samples up to 64 KiB of compressed data.
The sticker JSON probe starts at 1 KiB and doubles its buffer as needed, up to 16 MiB.
AES counter blocks are encrypted in bounded batches; existing NIST vectors and independent counter
encryption tests verify the result. `AllParts()` / `SliceFragment.Map` remain explicit materialization
accessors for library callers; production scan and export use metadata ranges and short-lived leases.
The public `StreamedFilePlanner.BuildPlan` adapter verifies the indexed size and XXH32 every time
it calls the supplied reader. `StreamedFileWriter.Write` rejects a plan with no verified ranges.
It reopens the winning fragments and stages the output beside the destination. Each fragment
must still verify before publication. Cancellation, a changed fragment or a competing publication
discards the staged file and leaves any existing destination untouched.

The writer sizes the output to the extent of observed data. Missing interior ranges read as zeros.
The planner separately tracks `MinimumExpectedSize` using the latest indexed slice and size fields in
verified container headers. ISO format identification and extent evidence share the same atom walk. WebM
and Matroska use the verified end of the EBML header and the declared size of a finite Segment,
including a Segment at the inspection limit. A partial next document identifier at a known boundary
marks inspection as incomplete. A later read can
revise a provisional tail layout while preserving lengths
proved by the index, verified bytes or a recognized container header. `Coverage` divides recovered bytes by that lower bound. A declared
but unobserved tail affects filtering and reports without extending or hashing the output to that size.

## Desktop state and threading

`MainViewModel` coordinates the active catalog, the source draft, and scan and export operations on the WPF dispatcher.
The desktop, CLI and HTML report share the embedded catalogs in `Core/Localization`. Desktop
language changes refresh labels and message formatting in place. Filter keys and sort values
identify the same choices in both languages. Each HTML report uses the language selected at export.
The browser and report writers use the same optional cache date. Date ranges require a usable
timestamp, and both date sort orders put unknown dates last.
The source inputs are a draft. A scan opens a separate session and replaces the active catalog,
checks, and preview only after that scan succeeds. On a same-source rescan, the view model resolves the
previous preview by cache identity against the filtered replacement list. Otherwise, narrow windows
return from Preview to Files when the current preview cannot be restored. Exports use the active source
shown above the list.
An unreadable source fails the scan if it provides no readable index. A readable index can produce
an empty catalog.
The active catalog owns its session and the lifetime of its preview and thumbnail requests.
Restoring the path entered for the last successful scan clears the pending path change.
Passcode edits remain pending until a successful scan.
`MediaList` owns the collection view, sort order, check membership, byte totals and checked review.
`MediaFilter` evaluates typed criteria and cached row search text. Media type, cache usage, cache status
and sort bind by enum value, so relabeling the controls preserves each choice. The WPF view filters a
list that `MediaList` orders when the catalog or sort changes. Explicit filter changes refresh the view
once using that order. Source observations update affected rows and their selection totals. They refresh
the view when membership, sort order or filter choices change.
Scan and export run in background tasks. The dispatcher samples the latest progress at 100 ms
intervals and uses the operation result for the final count. `DesktopOperationRunner` owns the active
operation's timer, completion task, cancellation source and shutdown waiting for both commands and direct
calls. `MainViewModel` maps progress and results to display state. Source changes and new operations are
disabled during scans, exports and cancellation cleanup. Closing prevents new work through the final close event and awaits the
current operation, preview rendering and thumbnail work before disposing the session.
The final close is queued on the dispatcher: cleanup may complete synchronously, so calling `Close()`
inside the initial `Closing` event would re-enter WPF's window lifecycle. Scan progress uses the total
group count across all database indexes; the dispatcher discards stale or out-of-order progress updates.

`ExportFolderWorkflow` owns choosing, validating and remembering the export folder. It asks for a replacement
if the current preference cannot be opened for export and records the choice after the export returns.
The export captures its selection before opening a folder picker. Both the initial and replacement
pickers share the operation's cancellation token. Dismissing either restores the prior status and progress.

The media grid virtualizes rows and scrolls by pixel so a short viewport can reveal each row.
`ThumbnailLoader` uses two workers, a visible-first queue limited to 64 pending requests and a 180-image LRU.
Recycled or unloaded rows release their requests, and displaced
waiters complete. Hiding Files cancels pending requests and keeps the LRU warm. Closing the app or replacing
the catalog clears it. Rows hold weak thumbnail references, and decoded output is capped to the requested
thumbnail dimensions even when a codec cannot downsample directly. Observations carry a content
revision so the catalog refreshes rendered images when the available bytes change. A known digest can
keep an image or paused sticker frame valid across changes in its source ranges. The video cover records
the versions of the thumbnails consulted by the decoder. Changes invalidate dependent list entries and
refresh the selected cover independently of any open video file. A single background cover refresh can
run beside the active preview request. Playback preparation records whether it started automatically or
on demand so a cover that arrives during preparation cannot change how the player opens the file.
Retrying a video with missing data checks its availability even when the cover is readable.
The controller still defers creating the playback file until the user requests it.

`PreviewController` owns cancellation, temporary media leases and animation lifetime, with one active
preview worker so rapid selection cannot start unbounded native decodes. Images transfer
raw premultiplied pixels into frozen WPF sources. TGS runs on a background renderer that reuses its Skia
bitmap/canvas and copies into one `WriteableBitmap`; it performs no per-frame PNG encoding or decoding.
The dispatcher checks the content revision before publishing a thumbnail, bitmap, sticker poster, or
failure from an image read. Animated stickers
wait after rendering a still frame and advance when the user starts playback. The controller keeps the
play or pause choice across content refreshes and suspends frame rendering while the window is minimized.
The narrow workspace shows one pane at a time and releases
preview work when the inspector is hidden. Player controls stay above the preview scroller, and the media
surface sizes itself to the remaining viewport. The narrow filter pane shows the filtered count beside the
action to open the files. Filter changes preserve checked items. Checked review displays
them in the same catalog view, including items outside the current filters. Diagnostics opens in a popup
anchored to its trigger. Short windows use the status line for source edits and a header button for scan
error details, preserving room for the file list.

The CLI retains its parallel per-database extraction path, `OutputNamer` and optional content-hash
deduplication. It reserves an empty output directory for the run or creates a new subdirectory
when the destination already contains files or is in use. It stages files before publishing them
and records a content digest once the final file exists. Its extraction options do not silently
alter the desktop's checked-item export.
Plain entries and grouped streams share a per-database batch loop that observes the remaining file
limit. When requested, progress is reported every 64 indexed candidates and at database completion.
The orphan scan has no known total and checks cancellation separately.
The CLI writes a stream's ranges from the same verified reads that determine eligibility and reported
coverage. When the index already rules out a required header, the planner samples the available slice
headers before releasing their source values and uses those samples for the skip report. Size, header,
coverage and type checks are evaluated together before publication and hashing. If a required indexed
header cannot be read but body slices survive, the skipped row records the header's failure and place.
The CLI and selected export use the same slice reader to retain the source failure when none of a
stream's slices can be recovered. A selected stream whose place files are all gone is reported as
`MissingFragments`. The manifest summary records the participating databases. Batch recovery reports
`BinlogEntries`, and selected exports report `SelectedItems`.

Core callers can enable `ExtractionOptions.Resume` to reuse published outputs from the destination
and its previous recovery runs. CSV and JSON manifests both contribute candidates, so either can
fill in missing records. The CSV reader handles escaped quotes and embedded line breaks. Records with
misplaced quotes or a mismatched field count cannot supply candidates. Both readers validate coverage,
minimum length and recovery flags when present. When a damaged record identifies an output, another
record for that path must provide sufficient coverage evidence before a recovery can be skipped.
This matters when zero-filled gaps have the same digest as genuine silent audio.
Rows with the same path and digest share a byte verification candidate.
Within a batch and across runs, a matching digest can suppress a recovery when the published result's
verified ranges and inspection state cover the new evidence. A later recovery can publish stronger
evidence and keep the earlier file available. Legacy rows with only byte metadata still use the digest
lookup. In the absence of a partial flag, both `name.ext.partial` and `name.partial.ext` identify partial
results. A legacy partial row without ranges cannot establish coverage of a specific interval. Candidates
without a digest are grouped by size and directory. The first search in a small group opens recorded paths
directly. Later searches check live metadata in a bounded directory listing and fall back to exact metadata
lookups in larger directories. A dense group starts with a streaming search. After an early match, the next
search can save the remaining candidates for that size in that directory. When those candidates run out,
the engine checks live metadata for restored or edited files, including in-place edits. Unchanged metadata
can rule out a known digest mismatch. The engine still checks surviving bytes before reporting
`AlreadyExtracted`. Temporarily unreadable files remain candidates for a later lookup.
A deleted or changed output can be recovered again. The option also works when the caller omits hashes
from the new manifest.
Both paths report whether the original stream length is unknown. `IsPartial` records known gaps,
and coverage measures the known minimum original size. The desktop and HTML report show percentages
for gaps and describe a continuous stream with an unconfirmed end in words. The report writer supplies
the CSV availability to the HTML renderer so navigation follows the selected report options.

## Validation and extension

Core tests use hand-built synthetic containers and binlogs, without user data. They cover crypto,
both record layouts, index replay, part maps, streaming identity, scan/export behavior, cancellation,
source protection and preview cleanup. Regression cases cover middle/tail eviction after scan,
overlap precedence during single-pass export, bounded retained planning memory and safe cancellation
cleanup. Desktop tests use an STA dispatcher to exercise filtering, selection, image/sticker preview,
rapid switching, bounded scrolling queues, export and rendered WPF bindings. The documentation screenshot also
uses generated media rather than private cache contents.

To add a format, add its signature and category to `MediaSniffer` and a synthetic-header test. If it
needs a new preview decoder, keep that dependency in the desktop project. To add an index layout,
record its upstream struct and byte offsets in [binary-formats.md](binary-formats.md), then construct
byte-exact records in `BinlogBuilder` and test the parser's framing and stop conditions.
