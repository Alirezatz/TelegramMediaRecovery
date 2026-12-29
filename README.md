# Telegram Media Recovery

Recover media cached by **Telegram Desktop** and **[64Gram](https://github.com/TDesktop-x64/tdesktop)** from a
`tdata` folder — after reinstalling Windows, after clearing the cache, or because the app no longer shows
something you know you once received.

The tool only ever *reads* `tdata`. Nothing inside it is created, renamed or deleted. There is no network
access anywhere in the code.

```
  tdata/user_data/cache         -> 82 484 images, 1 230 animations, 66 audio files
  tdata/user_data/media_cache   -> 934 streamed videos (9.15 GB), reassembled slice by slice
```

---

## Contents

- [Why the cache is worth reading](#why-the-cache-is-worth-reading)
- [Screenshots](#screenshots)
- [Getting started](#getting-started)
  - [Desktop app](#desktop-app)
  - [Command line](#command-line)
- [Output layout](#output-layout)
- [What it understands](#what-it-understands)
- [Options](#options)
- [How it works](#how-it-works)
- [Project layout](#project-layout)
- [Building and testing](#building-and-testing)
- [Troubleshooting](#troubleshooting)
- [Legal](#legal)

---

## Why the cache is worth reading

Telegram Desktop does not keep a permanent download folder. It keeps a **cache database** next to the app
data and evicts it under a size limit, and it prunes by age. When you clear the cache, uninstall, or reinstall
Windows, everything you ever viewed goes away — even though the bytes were on your disk the whole time.

`tdata` keeps that cache in two places per account:

| Folder | Contents |
|---|---|
| `tdata/user_data#N/cache` | Self-contained values: photos, GIFs, Lottie stickers, small videos, thumbnails |
| `tdata/user_data#N/media_cache` | Streamed video and audio, split into 8 MiB slices across many entries |

Both are encrypted and indexed by a small append-only log. This project reads that format, verifies every
value cryptographically, and writes the media out.

---

## Screenshots

The desktop browser uses synthetic media in the screenshot below. No real account data is included.

![Desktop media browser](docs/images/desktop-browser.png)

The optional `index.html` report remains available after export as a self-contained offline gallery.

---

## Getting started

Requirements: **Windows 10/11** and the **.NET 10 SDK** to build from source. The desktop app is WPF;
the command line tool and the library run anywhere .NET 10 runs.

### Desktop app

```powershell
git clone https://github.com/Alirezatz/TelegramMediaRecovery.git
cd TelegramMediaRecovery
dotnet run --project src/TelegramMediaRecovery.Desktop
```

The app follows the Windows display language by default. Chinese display languages use Simplified Chinese,
and other display languages use English. Open **More options** in the top right to choose **Follow system**,
**English**, or **简体中文**. The app remembers the selection and uses the displayed language for new HTML reports.

1. The app checks common local installations at startup and fills in the folder when it finds one source. Choose from the list if it finds several. If it finds none, use **Choose folder** or enter the path to a `tdata` directory, cache snapshot, or Telegram Desktop directory.
2. Click **Scan media**. If unlocking fails, the source setup reveals the passcode field. You can also open **Local passcode** directly. A successful scan closes source setup and shows the source name. Hover over the name to see the full path. Use **Change source** to prepare another scan. The current list and its checked files stay available until a scan succeeds. Rescanning the same source restores the preview when its item is still visible.
3. Use the filters alongside the results to check one or more media categories. Leave all categories unchecked to browse every type. Click a thumbnail or file icon to open its preview. You can also filter by detected format, usage, cache status, size, or estimated date. Choose **Auxiliary files only** under cache usage to find avatars and covers. Voice messages, round videos, and Telegram animations appear as extra choices when supported cache tags identify them.
4. Check files in the list or preview. The checkbox in the file header checks or unchecks the visible rows. The footer counts checked files hidden by browsing filters. **Review checked** shows them alongside the other files selected for export.
5. Click **Export checked** and choose a folder on first use. Each export creates a new subfolder. Hover over the saved folder name next to the export button to see its full path, or click the name to change it.

Under **Filters → Cache status**, **Skip files with gaps** keeps files whose completeness is unknown. **Verified cache only** also excludes those files. Both options apply while browsing, reviewing checks, and exporting. The footer shows the number of checked files skipped by the active option. Clear the status filter to bring those checks back into scope.

JPEG, PNG, WebP and other images are decoded locally. A `.tgs` sticker opens on a still frame with play and pause controls.
Videos with a readable Telegram document thumbnail show it in the list and selected preview. The app
assembles the video file when you press **Play** or open it in an external player.
Without a matching cached image, selecting a video shows an early paused frame when the Windows decoder can open it.
Use **Play** to start playback.
Audio and video use the Windows media decoder. If the preview fails, try the external-player button or export the file.
Only visible image thumbnails are loaded, with a bounded cache. Audio and video previews use temporary files. The same file stays available for one minute after an external-open request, even when you change selections or close the app. The app retries deletion while the file is in use and resumes pending cleanup on the next launch.
Rapid scrolling prioritizes the latest visible thumbnails. Leaving **Files** in a narrow window cancels queued thumbnail work while retaining decoded thumbnails for the return trip. Animated stickers pause while the app is minimized and resume if they were playing. Closing the app drains pending preview and recovery work.

Drag the dividers to resize the filters and preview. Select **More options → Compact file list** to see more rows. The app remembers these choices. Wide lists include the estimated cache date, and active filters appear above the list.
In a narrow window, switch between **Files** and **Preview** alongside the filters. Use **Expand preview** for a larger image, animation or video and press **Esc** to restore the layout. Playback controls stay above the scrolling preview.
**Ctrl+F** focuses search, **Space** toggles the check on a focused result row, and **Enter** opens its preview in a narrow window.
Open **Diagnostics** from **More options** or from the scan error indicator to see scan details and the activity log. **Escape** dismisses the popup or cancels an active scan or export.

For streamed files, preview shows a coverage bar when there is evidence of missing data. Some media
headers declare data beyond the last cached byte. **Skip files with gaps** excludes those files too.
When cached bytes are continuous and the original end is unconfirmed, the preview shows the byte count.
Dates are cache estimates. Saving restrictions remain unknown.
Export checks the current cache again. With **Skip files with gaps**, files that lost slices after the scan
are listed in the skipped report. When partial export is allowed, recovered files with gaps are marked
partial, including streams whose previously known trailing slices disappeared.
If a previously checked file becomes unreadable, clear the cache-status filter to retry it.
Previewing or exporting it again updates its status when the bytes become available.
Reopening a video with a cached cover can recheck missing data without creating a temporary playback file.
If a temporary audio or video file is removed or truncated, reopen the row to rebuild the preview.
For a document without an embedded preview, opening the row again checks the cached bytes
without creating a temporary document.
Export failures are also listed in `skipped.csv` alongside the manifests and HTML report.

The browser catalog contains indexed, checksum-verified media. The CLI retains its existing orphan-scan options.

The **Media categories** checkboxes use the recovered format and Telegram's cache markers. **Images**
includes GIF files and recognized images whose cache role is unknown. **Stickers & emoji** includes tagged
images and videos along with TGS animations. Recognized auxiliary items are hidden by default.
To browse thumbnails as separate files, choose **Thumbnails / covers** under **Cache usage**.
The original cache role appears in file details and in `cache_usage` / `CacheUsage` in CSV and JSON exports.

### Command line

```powershell
dotnet run --project src/TelegramMediaRecovery.Cli -- --tdata "D:\Telegram Desktop\tdata" --out "D:\recovered" --min-coverage 1 --json --html
```

Or publish a single self-contained executable:

```powershell
dotnet publish src/TelegramMediaRecovery.Cli -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

```
tmr --tdata <path> [options]

  --lang <en|zh-CN>     display language (default: en)
  --tdata <path>        tdata folder (tries ./tdata first, then near the executable)
  --passcode <text>     local passcode (default: empty)
  --out <dir>           output folder (default: ./recovered)
  --account <name>      only this account; repeatable (user_data, user_data#2, ...)
  --db <name>           cache | media_cache; repeatable
  --kind <list>         image,animation,video,audio,document
  --min-size <size>     skip smaller values, e.g. 4KB, 512K, 1MB
  --max-size <size>     skip larger values
  --min-coverage <0..1> minimum coverage of the known stream span (default 0.05)
  --require-header      only write streamed files whose header slice survived
  --keep-unknown        also write unrecognised content as .bin
  --no-orphans          skip the unreferenced-file scan
  --no-hash             do not compute SHA-256 (faster, no de-duplication)
  --no-partial-suffix   omit .partial for outputs with known gaps
  --dated-names         prefix file names with the estimated date when known
  --live-version-only   ignore older cache version folders
  --limit <n>           stop after n files per database
  --threads <n>         worker threads (default: CPU count, capped at 4)
  --json                also write manifest.json
  --html                also write index.html
  --list                print an inventory and exit
  -h, --help            usage
```

`--kind` filters whole categories. GIF files belong to `image`, and the alias `--kind gif` selects
the entire image category. Use `animation` for recognized TGS stickers.

Size limits include both endpoints. The CLI and desktop round fractional minimums up and fractional
maximums down to whole bytes. For example, `1.1KB` as a minimum requires at least 1127 bytes.
The CLI treats `--max-size 0` as unlimited and rejects positive maximums smaller than one byte.

The passcode can also come from the `TMR_PASSCODE` environment variable, which is the convenient option for
scripts and CI. Set `TMR_VERBOSE=1` to write each saved path and size or skipped item and reason
to standard error when the extraction report is ready.
Use `--option=value` for a literal value that starts with `--` or has the form of a short option.

Run `tmr --lang zh-CN --help` for Simplified Chinese help. The switch also applies to console progress,
the recovery summary, and HTML reports created with `--html`.

Media and report write failures produce exit code `1`. Cancellation through report publication produces
exit code `130`. Completed files and the available reports are preserved in both cases.

---

## Output layout

Choose an output directory outside the source `tdata`. The CLI writes directly to a new or empty
`--out` directory. If the directory already contains files or folders, or another recovery run is using it,
the CLI creates a new `recovery-*` subdirectory for the files and reports. The summary prints the
directory used for the run.

```
recovered/
├─ manifest.csv                 one row per recovered file, with the exact cache key it came from
├─ manifest.json                recovered files and per-item skip reasons in one document
├─ skipped.csv                  every value that was considered but not written, with the reason
├─ index.html                   offline gallery (with --html / in the app)
└─ <account>/<database>/<kind>/
   ├─ user_data/cache/images/000001.jpg
   ├─ user_data/cache/animations/000001.tgs
   └─ user_data/media_cache/videos/000001.mp4
```

Streams with known gaps carry a `.partial` marker. The CLI writes `000001.mp4.partial` by default.
The desktop writes `000001.partial.mp4` so the exported file keeps its media extension.
Missing ranges inside the written file read as zeros. A known gap can extend beyond the last byte written.

`manifest.csv` columns:

```
account, database, source, key_high, key_low, place, version, stored_size,
size, coverage, kind, extension, mime, sha256, fragments, partial, date, output,
cache_usage, original_length_unknown, minimum_expected_size, tail_layout_uncertain,
inspection_limited, cached_ranges, missing_ranges, unverified_ranges
```

`source` is `binlog` for files found through regular index entries, `binlog-fallback` when recovery
uses a supplemental entry for the file or any of its fragments, and `orphan` for files found by the
unreferenced-file scan. The key identifies the file. For a stream, `place`, `version` and `stored_size`
describe the verified fragment that supplied the earliest recovered byte. The date is the latest
estimated access among the fragments that verified. The fragment count, date and source label
include verified fragments whose ranges overlap completely. For orphans, the date comes from the source
place file's last modification time. Their exported bytes can include up to 15 bytes of storage padding.
The manifest marks the original length as unknown and reports a coverage lower bound that excludes possible
padding. A supported header can establish the stream's minimum expected size. When the requested coverage is
only possible by counting bytes that may be padding, the stream is skipped with an unverified coverage reason.
The partial-file suffix still marks known missing spans.
For streamed media, `size` is the exported file length. `minimum_expected_size` includes evidence
from indexed slices and supported media headers. `coverage` is the number of cached bytes divided
by this lower bound. `partial` marks known gaps, including missing tails. An original file can have
more data after a completely cached span, as indicated by `original_length_unknown`. The report records an
unresolved choice of slice layout in `tail_layout_uncertain`.

The byte ranges use zero-based offsets and lengths in the selected file layout.

- `cached_ranges` lists bytes backed by the cache. Adjacent parts are merged, and overlapping parts count once.
- `missing_ranges` lists holes in the known minimum span, including any known missing tail beyond the file size.
- `unverified_ranges` records readable bytes that may be storage padding in an orphan. These ranges can extend beyond the known minimum span.
- `inspection_limited` marks when the container inspection could only check part of the available structure. When `tail_layout_uncertain` is set, the reported offsets use the selected slice interpretation.

Each CSV range uses `offset:length`, with `|` between ranges. JSON uses arrays of objects with `Offset`
and `Length`. Both formats use `[]` for a known empty range list. When byte coverage could not be
evaluated, the CSV coverage evidence cells are blank and JSON omits the evidence fields.
`skipped.csv` and the JSON `Skipped` array include each skip reason and the coverage evidence available
at the time of the decision. JSON records an unknown skipped size as `null` and keeps the aggregate skip
counts under `Summary`. Coverage describes byte availability in the known span. Playback depends on
whether the media can be decoded.

The HTML report opens with counts for saved and skipped entries and files with gaps. Media links show
the exported file names. When CSV is enabled, the report links to the manifest and any skipped entries.
The gallery previews up to 400 files per account, database and media category. The totals and
manifests include all saved files. Database details are available for exports that provide index statistics.

Unknown cache dates appear as **Unknown date** in the desktop preview and HTML report, a blank `date`
in CSV, and `null` in JSON `Date`. The desktop excludes these entries from date ranges and places
them last in both date sort orders.

---

## What it understands

| | |
|---|---|
| **Layouts** | Modern multi-account key files (`key_datas`), including Argon2id and scrypt passcode wraps, and legacy pre-multi-account key files (`<hash>/maps`) |
| **Local key sizes** | 256-byte and 64-byte (`EncryptionKey::kSize` and `kSize_v2`) |
| **Databases** | `cache` and `media_cache` for default `user_data[#N]` accounts and named `-key` profiles with their matching local keys |
| **Binlog records** | `Store`, `StoreWithTime`, `MultiStore`, `MultiRemove`, `MultiAccess`; automatic detection of official 3-byte and wide 24-byte `EntrySize` layouts |
| **Cache versions** | indexed generations and surviving place files in numeric folders, including folders whose binlog is gone |
| **Streamed media** | contiguous slices, complex part maps, and "good headers" with the first slice folded in |
| **Formats** | JPEG, PNG, GIF, WebP, BMP, TIFF, ICO, AVIF, HEIC, SVG, MP4/MOV/3GP/M4V, Matroska, WebM, MPEG, MP3, AAC, OGG, Opus, FLAC, WAV, Lottie `.tgs`, gzip, PDF, ZIP, 7z, RAR, TTF/OTF/WOFF/WOFF2 |
| **Also** | files that no binlog entry references any more (the orphan scan) |

---

## Options worth knowing

**Recover files the index forgot about.** The client removes a place file lazily and the log record
immediately, and can be killed in between, so an account accumulates readable files that no log mentions.
The orphan scan (on by default) finds them; the TDEF header hash proves each one is genuinely yours.

**Choose the minimum stream coverage.** Use `--min-coverage 1` for exports that require every byte
of the known span and reject streams whose available container structure could not be checked.
Use `--min-coverage 0.05` to salvage fragments with at least 5% of the known span cached. This is also
the CLI default. Add `--require-header` when the export also requires a verified, indexed header slice.

**Do it faster.** `--no-hash` skips SHA-256 and de-duplication, which is the single biggest cost on a large
account. `--no-orphans` skips the directory walk.

**Run it while Telegram is open.** A live client locks exactly the first four bytes of every database file
with `LockFile` (see `Storage::FileLock`, `kLockOffset = 0`, `kLockLimit = 4`). Those bytes are only the
`TDEF` magic, so the reader skips the magic check and reads from offset 4 — everything else, including the
whole binlog, stays readable. Closing Telegram Desktop first still gives a more consistent snapshot.

---

## How it works

```
passcode ──Argon2id, scrypt, or PBKDF2 according to the key file──▶ passcode key
passcode key ──AES-256-IGE, SHA1 msgKey check──▶ local key
local key ──AES-256-CTR, per-file 64-byte salt──▶ TDEF payloads
                                             ├─ binlog  → key → place → size → XXH32
                                             └─ place files → media bytes
```

Every value is verified against the XXH32 checksum the binlog stores before it is used, and every TDEF file
is verified against the SHA256 in its header before it is opened. A wrong passcode, a wrong key, a stale
version folder or a truncated file all end up as a reported skip, never as a file full of noise.

Full byte-level documentation, including the exact struct layouts and the C++ source each one comes from,
is in [`docs/binary-formats.md`](docs/binary-formats.md). The architecture is described in
[`docs/architecture.md`](docs/architecture.md).

---

## Project layout

```
src/
  TelegramMediaRecovery.Core/        net10.0     — the whole format reader, no UI dependencies
    Crypto/                                        key derivation, IGE, CTR, XXH32
    Containers/                                     TDF$ and TDEF containers
    Cache/                                          binlog framing and database discovery
    Browsing/                                       scan catalog, previews and selected export
    Media/                                          sniffing, part maps, stream reassembly
    Extraction/                                     the engine and its options
    Reporting/                                      CSV / JSON manifests and the HTML gallery
  TelegramMediaRecovery.Desktop/     net10.0-windows — WPF app (MVVM, no MVVM framework)
  TelegramMediaRecovery.Cli/         net10.0     — headless front end
tests/
  TelegramMediaRecovery.Core.Tests/  net10.0     — byte layouts, crypto and recovery sessions
  TelegramMediaRecovery.Desktop.Tests/ net10.0-windows — browser workflow, previews and WPF bindings
```

`Core` has no dependency on the WPF project, which is what makes the format reader testable and reusable.

---

## Building and testing

```powershell
dotnet build                 # whole solution
dotnet test                  # core + WPF tests (Windows)
dotnet format --verify-no-changes
```

The tests cover the parts that are easy to get silently wrong:

- XXH32 against the reference vectors
- AES-256-CTR against the NIST SP 800-38A counter-mode vector
- the local blob (IGE + msgkey) round trip and its wrong-passcode failure
- both binlog layouts: 3/24-byte `EntrySize`, 32/48- and 64/80-byte record sizes, every record type, the
  `MultiRemove`/`MultiAccess` semantics, and where the reader must stop
- place-id rendering, including the low-nibble-first twist
- complex part maps and the "good header" merge
- an end-to-end run over a synthetic `tdata` folder the test builds itself
- scan without output, selected-only export, cancellation, source protection and temporary preview cleanup
- JPEG/WebP/TGS previews, filtering, checkbox selection, commands and rendered WPF bindings

Run the Core test project directly on Linux or macOS; the Desktop project and its tests require Windows.

---

## Troubleshooting

**"No readable key file was found."** The folder does not contain `key_datas` or a `<16-hex>/maps` file. Point
the tool at the `tdata` folder itself, not at `Telegram Desktop`.

**"Wrong passcode."** The passcode is the *local* one from Telegram Desktop's settings, not the account
two-step password. It is easy to forget; the app cannot tell an empty passcode from a wrong one, but it does
tell you which key file failed.

**"Unsupported cache binlog format N."** A newer Telegram Desktop introduced a container format this reader
does not know. The version number is printed; add support by extending `CacheRecordLayout`.

**A file came out as `.bin`.** The cache stores raw bytes with no metadata, so a value with no recognised
signature is genuinely unidentifiable. Use `--keep-unknown` to save these values.
`skipped.csv` records why each item was skipped. Its size field is blank when the length could
not be read, and a measured empty payload is recorded as zero.

**Everything is `.partial`.** The cache only holds slices that were actually downloaded. Raise
`--min-coverage` to skip them, or lower it to keep whatever is there.

---

## Legal

This project reads files that already exist on **your** disk, in a folder that belongs to **you**, to recover
**your own** data. It contains no Telegram code. The file-format details it relies on were derived from the
publicly documented and published structure of the storage layer; each source file in this repository names
the exact upstream file and function it corresponds to so the derivation can be checked.

This project is not affiliated with, endorsed by, or connected to Telegram FZ-LLC or 64Gram.

Licensed under the MIT licence — see [LICENSE](LICENSE).
