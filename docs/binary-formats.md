# Binary formats

Every layout in this document was derived from the published source of Telegram Desktop and its
`lib_storage` library. Each section names the file and function it comes from so the derivation can be
checked. Offsets are byte offsets, all integers are little-endian unless stated otherwise, and struct sizes
include the padding a 64-bit MSVC/Itanium build inserts.

Reference repositories:

- `Telegram/SourceFiles/...` — [telegramdesktop/tdesktop](https://github.com/telegramdesktop/tdesktop), branch `dev`
- Official cache layout — [desktop-app/lib_storage](https://github.com/desktop-app/lib_storage), branch `master`
- Wide-entry variant — [TDesktop-x64/lib_storage](https://github.com/TDesktop-x64/lib_storage), branch `master`

---

## 1. Overview

```
tdata/
├─ key_datas                     TDF$ container: salt + wrapped local key + wrapped info + optional trailer
├─ <16 hex chars>/maps           legacy (pre-multi-account) variant of the same
└─ user_data#N/
   ├─ cache/0/                   one cache database generation
   │  ├─ binlog                  the index: which key lives in which file, with what size and checksum
   │  └─ XX/XXXXXXXXXXXX         the values, two hex digits of directory then twelve of file name
   └─ media_cache/0/             the same, for streamed video and audio
```

Named profiles launched with `-key <name>` use `key_<name>s` and `user_<name>[#N]`. The `s` is the safe
file suffix; older key copies use `0` or `1`. Account directories belonging to one profile share that
profile's local key. [Telegram key name](https://github.com/telegramdesktop/tdesktop/blob/v7.3.0/Telegram/SourceFiles/storage/storage_domain.cpp#L66-L70) ·
[Account directory name](https://github.com/telegramdesktop/tdesktop/blob/v7.3.0/Telegram/SourceFiles/storage/storage_account.cpp#L124-L134)

A backup can contain an unsuffixed key whose last character also matches a slot suffix. Recovery
tries the bare name when its account directory exists, the slot's profile has no account directory,
and the bare profile has no assigned key candidate. The key must open an index header for that account.

Read path for one value:

```
key_datas ──passcode key──▶ local key ──AES-CTR──▶ TDEF payload ──XXH32 check──▶ media bytes
                                                          ▲
binlog ──AES-CTR─────────────────────────────────────────┘
```

---

## 2. The `TDF$` container

Used by every small bookkeeping file: `key_datas`, `settingss`, `maps`, `configs`, the legacy `<hash>/*s`
files.

> Source: `storage/details/storage_file_utilities.cpp` → `ReadFile()`, `EncryptedDescriptor`,
> `FileWriteDescriptor::finish()`

```
[0:4]    "TDF$"
[4:8]    int32 LE   AppVersion
[8:E-16] payload    QDataStream-serialised, big-endian lengths
[E-16:]  MD5( payload ‖ int32le(payloadLength) ‖ int32le(version) ‖ "TDF$" )
```

`QtDataStreamReader` implements the only primitive these payloads need: a length-prefixed `QByteArray`,
where the length is a **big-endian** `quint32` and `0xFFFFFFFF` encodes a null (empty) array. Qt's
`QDataStream` default byte order is big-endian and Telegram Desktop never changes it.

The original multi-account `key_datas` holds three arrays in this order:

```
salt (32) ‖ keyEncrypted ‖ infoEncrypted
```

The version-2 layout appends a fourth `QByteArray`. With app lock enabled, the second array is null
and the local key is in the trailer. The trailer starts with four big-endian `quint32` fields for
the magic `0x4B443200`, format version `2`, committed generation and wrapper count. Each wrapper
stores the derivation family, generation, three cost parameters, salt array and encrypted key array.
The reader selects the wrapper whose generation matches the committed generation. An extended file
can also carry an open wrapper for use with an empty passcode. [Telegram key trailer reader and writer](https://github.com/telegramdesktop/tdesktop/blob/v7.3.0/Telegram/SourceFiles/storage/storage_domain.cpp#L121-L234)

---

## 3. Local key derivation

> Source: `storage/details/storage_file_utilities.cpp` → `CreateLocalKey()`, `CreateLegacyLocalKey()`
> Constants: `LocalEncryptSaltSize = 32`, `kStrongIterationsCount = 100000`,
> `LocalEncryptIterCount = 4000`, `LocalEncryptNoPwdIterCount = 4`

### 3.1 Multi-account (`key_datas`)

```
inner  = SHA512( salt ‖ passcode ‖ salt )
key    = PBKDF2-HMAC-SHA512( inner, salt, iterations, dkLen = 256 )
iterations = 100000 when a passcode is set, otherwise 1
```

The original three-array layout and the version-2 open wrapper use PBKDF2. A version-2 passcode wrapper
instead uses Argon2id or scrypt with the recorded parameters. Both derive the 256-byte wrapping key
that is passed to the same AES-IGE envelope reader. [Telegram passcode derivation](https://github.com/telegramdesktop/tdesktop/blob/v7.3.1/Telegram/SourceFiles/storage/details/storage_file_utilities.cpp#L505-L584)

### 3.2 Legacy (`<hash>/maps`)

```
key = PBKDF2-HMAC-SHA1( passcode, salt, iterations, dkLen = 256 )
iterations = 4000 with a passcode, otherwise 4
```

The result is the **local key**: 256 bytes (`EncryptionKey::kSize`) or, for folders written by a newer
build, 64 bytes (`kSize_v2`). Both are accepted by `LocalKey`.

### 3.3 Unwrapping a local blob

Every encrypted blob is `[msgKey(16)] [AES-256-IGE ciphertext]`:

```
aesKey, aesIv = prepareAES_oldmtp(localKey, msgKey)

sha1_a = SHA1( msgKey  | K[  8: 40] )
sha1_b = SHA1( K[40: 56] | msgKey | K[ 56: 72] )
sha1_c = SHA1( K[ 72:104] | msgKey )
sha1_d = SHA1( msgKey | K[104:136] )
aesKey = sha1_a[0:8] ‖ sha1_b[8:20] ‖ sha1_c[4:16]
aesIv  = sha1_a[8:20] ‖ sha1_b[0:8] ‖ sha1_c[16:20] ‖ sha1_d[0:8]
```

> Source: `Telegram/SourceFiles/mtproto/mtproto_auth_key.cpp` → `MTP::AuthKey::prepareAES_oldmtp()`

`aesIv` is 32 bytes: the two IGE registers. The mode is

```
decrypt: out[i] = D( in[i] ^ iv1 ) ^ iv0 ;  iv0 = in[i]  ; iv1 = out[i]
encrypt: out[i] = E( in[i] ^ iv0 ) ^ iv1 ;  iv0 = out[i] ; iv1 = in[i]
```

After decryption the plaintext is:

```
[0:4]   uint32 LE   logical length n, including this length field and excluding padding
[4:n]   payload
[n:]    random padding out to a multiple of 16
```

and it is only accepted when `SHA1(plaintext)[0:16] == msgKey`. That check is what turns "wrong passcode"
into a clear error instead of 256 bytes of noise.

> Source: `storage/details/storage_file_utilities.cpp` → `DecryptLocal()`

---

## 4. The `TDEF` container

Every cache value and every binlog lives in one.

> Source: `lib_storage/storage/storage_encrypted_file.cpp` → `File::readHeader()`

```
[0:4]     "TDEF"                       also the base::FileLock::kSkipBytes region
[4:68]    salt, 64 bytes, in clear
[68:116]  encrypted header (48 bytes = 3 CTR blocks):
            uint8 format | 24 reserved bits | uint32 reserved
            | uint64 applicationVersion | byte checksum[32]
[116:]    encrypted payload; the CTR counter continues from block 3
```

The header checksum is

```
SHA256( localKey ‖ salt ‖ format ‖ reserved ‖ applicationVersion )
```

The reader verifies the header checksum and supports format `0`. The format is the first byte of the
decrypted header. Both reserved fields contribute to the checksum.
[Upstream encrypted file reader](https://github.com/desktop-app/lib_storage/blob/master/storage/storage_encrypted_file.cpp#L128-L159).

### 4.1 Key and counter derivation

```
ctrKey = SHA256( localKey[0 : len/2] ‖ salt[0 : 32] )
ctrIV  = SHA256( localKey[len/2:]  ‖ salt[32:64] )[0 : 16]
```

> Source: `lib_storage/storage/storage_encryption.cpp` → `EncryptionKey::prepareCtrState()`

The counter is 128-bit and **big-endian**: `CtrState::incrementedIv(blockIndex)` adds the block index with
the carry running from byte 15 towards byte 0, exactly like `CRYPTO_ctr128_encrypt`. The payload starts at
block 3, the header occupied blocks 0..2.

> Note: .NET has no CTR mode — `CipherMode` only offers CBC, ECB, OFB, CFB and CTS. `AesCtrCipher` gets
> there by noting that an ECB transform ignores its IV and therefore *is* the raw AES block function;
> encrypting an incrementing counter block yields the keystream. Note also that CTR needs the **forward**
> permutation: constructing the block transform with `CreateDecryptor()` silently produces garbage.

### 4.2 Padding

`File::writeWithPadding()` rounds the payload up to a multiple of 16 and fills the tail with random bytes.
So a value whose logical size is 1481 occupies 1488 bytes on disk, and only the first 1481 are real.
The container exposes the stored size. Indexed reads use the logical size from the cache record.
Index replay drops an incomplete final encrypted block after verifying the TDEF header and reports
the physical truncation. Regular cache values still require an aligned payload.

### 4.3 File locking

`base::FileLock` takes a byte-range lock on `[0, 4)` for as long as a database is open.

> Source: `Telegram/SourceFiles/storage/storage_file_lock.h` → `kLockOffset = 0`, `kLockLimit = kSkipBytes = 4`
> and `storage_file_lock_win.cpp` → `LockFile(handle, 0, 0, 4, 0)`

Only the `TDEF` magic lives in that range. When reading the magic returns Windows
`ERROR_LOCK_VIOLATION`, the reader proceeds from offset 4 and validates the encrypted header.
`TdefFile.IsLocked` records that lock conflict. Other I/O errors propagate normally.

---

## 5. Binlog records

The binlog is an append-only log: a 16-byte header followed by records, replayed from the start to
rebuild the set of live entries.

> Source: `lib_storage/storage/cache/storage_cache_types.h`,
> `lib_storage/storage/cache/storage_cache_binlog_reader.h`,
> `lib_storage/storage/cache/storage_cache_database_object.cpp` → `readBinlog()`

### 5.1 BasicHeader (16 bytes)

```cpp
struct BasicHeader {
    uint32 format : 8;    // +0  byte 0
    uint32 flags  : 24;   // +1  bytes 1..3, little-endian
    uint32 systemTime;    // +4  unix time the log was created
    uint32 reserved1;     // +8
    uint32 reserved2;     // +12
};
```

`flags & 0x01` (`kTrackEstimatedTime`) selects the timestamped record size. **Getting this wrong is the
single most common reason a binlog parser finds nothing at all:** every record then looks 16 bytes too
short and the framing collapses immediately.

### 5.2 Store / StoreWithTime

There are two supported native layouts. Official Telegram Desktop uses the compact layout; the
TDesktop-x64 variant uses a wider `EntrySize`. Offsets for 64-bit builds are:

| Field | Official compact | Wide-entry variant |
|---|---|---|
| `type`, `tag` | 0, 1 | 0, 1 |
| `size` | 2 (3 bytes) | 8 (24 bytes) |
| `place` | 5 | 32 |
| `checksum` | 12 | 40 |
| `key` | 16 | 48 |
| `time` (`StoreWithTime`) | 32 | 64 |
| `Store` size | 32 | 64 |
| `StoreWithTime` size | 48 | 80 |

The wide-entry structs are:

```cpp
struct Store {                     // sizeof == 64
    uint8     type;                // +0   0x01
    uint8     tag;                 // +1   opaque category, see 5.6
    // 6 bytes padding
    EntrySize size;                // +8   std::array<uint64,3>  == 24 bytes
    PlaceId   place;               // +32  std::array<uint8,7>
    // 1 byte padding
    uint32    checksum;            // +40  XXH32(value, 0)
    // 4 bytes padding
    Key       key;                 // +48  { uint64 high; uint64 low; }
};

struct StoreWithTime : Store {     // sizeof == 80
    EstimatedTimePoint time;        // +64  { uint32 relative1, relative2, system; }
    uint32 reserved;                // +76
};
```

Both sizes are multiples of 16 because every record has to be encryptable as whole CTR blocks
(`GoodForEncryption<Record>` in `storage_cache_binlog_reader.h`).

### 5.3 `EntrySize` variants

```cpp
using EntrySize = std::array<uint8, 3>;   // official Telegram Desktop
// using EntrySize = std::array<uint64, 3>; // TDesktop-x64 variant

size_type Store::getSize() const {          // storage_cache_types.cpp
    auto result = size_type();
    for (auto &element : (size | ranges::views::reverse)) {
        result <<= 8;
        result |= size_type(element);
    }
    return result;
}
```

`ReadTo()` writes the value's successive bytes into `element[0]`, `element[1]`, `element[2]`. In the
wide variant only the **first byte of each `uint64`** carries information and the remaining 21 bytes
are zero. Folding the elements back together most-significant-last gives

```
compact: size = raw[2] | (raw[3] << 8) | (raw[4] << 16)
wide:    size = raw[8] | (raw[16] << 8) | (raw[24] << 16)
```

Using the wrong layout changes both field offsets and record framing. `CacheBinlogReader` tries both
layouts and chooses the longest valid parsed prefix, validating that each wide element fits in one byte.
When both layouts stop at the same bundle header, the reader compares how many bundled stores each
layout validated before stopping. Equal progress retains the official compact layout.
Callers can also select a layout explicitly with `CacheRecordFormat`. The indexed size field can
represent up to `0xFFFFFF` bytes. The recovery tool defaults to a 128 MiB limit, which also applies to
place files read without an index.

### 5.4 Multi* records

```cpp
struct MultiStore  { uint8 type; uint8 count[3]; uint32 r1, r2, r3; };  // 16-byte head, then count * Store(WithTime)
struct MultiRemove { uint8 type; uint8 count[3]; uint32 r1, r2, r3; };  // 16-byte head, then count * Key (16 bytes)
struct MultiAccess { uint8 type; uint8 count[3]; EstimatedTimePoint t;}; // 16-byte head, then count * Key
```

`count` is a `std::array<uint8,3>` (`RecordsCount`), bounded by `kBundledRecordsLimit = 1 << 24`.
The header's time-tracking flag enables `MultiAccess` records.

### 5.5 Replay semantics

`processRecordStoreGeneric()`, `processRecordMultiStore()`, `processRecordMultiRemove()`,
`processRecordMultiAccess()`:

| Record | Effect |
|---|---|
| `Store` / `MultiStore` | insert or **replace** the entry for the key |
| `MultiRemove` | erase the key |
| `MultiAccess` | update the listed keys' last-use time, or only the clock when the list is empty |

Recovery checks each `Store` type, encoded size and key before applying it, including every member of
a `MultiStore`. An invalid or incomplete member stops replay at the bundle and preserves its valid
prefix. For a complete record with a rejected field, the warning identifies the field and byte offset,
and the place is excluded from unverified orphan recovery. Each recovered value still has to match
its recorded checksum.

### 5.6 The `tag` byte

Telegram's `data/data_types.h` defines `1` = image, `2` = sticker, `3` = voice message,
`4` = video message, `5` = animation. These are cache statistics categories, not container signatures;
for example a video does not have to use tag 5. The sniffer remains independent of the tag.

The desktop additionally classifies cache **usage** using `StorageFileLocation::cacheKey()` in
[`ui/image/image_location.cpp`](https://github.com/telegramdesktop/tdesktop/blob/dev/Telegram/SourceFiles/ui/image/image_location.cpp)
and the key builders in
[`data/data_types.cpp`](https://github.com/telegramdesktop/tdesktop/blob/dev/Telegram/SourceFiles/data/data_types.cpp):

| Recognized key | Role |
|---|---|
| `high = 0x900 | dc` | user, group or channel profile picture |
| `high = 0x200 | dc` | generated document thumbnail / cover |
| `high = (letter << 16) | 0x500 | dc` | document thumbnail |
| `high = (version << 16) | 0xA00 | dc` | sticker-set thumbnail |
| `high = 0x300` | audio album cover |
| `high = (letter << 16) | 0x800 | dc` | photo, potentially one of several size variants |
| `high = 0x100 | dc` | document/media body; sticker tag 2 takes precedence |

The classifier validates the whole recognized key shape rather than using only its type byte. Web/URL
keys contain hash bits that could otherwise look like profile or thumbnail markers. Unsupported shapes
remain unknown, including legacy locations whose role cannot be recovered reliably. Sticker-set thumbnail
classification in the plain cache is restricted to keys fitting 32 bits to avoid hashed namespaces.
Streamed keys use their separate big-file namespace. TGS and sticker tag 2 identify sticker content even
without a known storage key. Explicit thumbnail/profile roles take precedence over sticker tags.

These roles do not describe the visual contents: a logo sent as a photo is still a photo; a small square
image is not proof of an avatar. Unknown roles are retained, and no classification changes source bytes.

The browser matches cached document thumbnails to videos by account and document ID. Whole-document
keys include a data-center byte, so those videos also require a match on that byte. For a documented
streamed document key, the full ID combines the low 16 bits of `high` with the upper 48 bits of `low`.
The current stream key carries no usable data-center field, so thumbnails from different data centers
make the match ambiguous. A message-specific custom video cover is a separate photo linked through
message metadata.

### 5.7 Timestamps

`EstimatedTimePoint` pairs a monotonic counter (`relative1 | relative2 << 32`) with a Unix wall-clock
reading (`system`). A standalone store records its event time. A subsequent `MultiAccess` supplies the
last-use time for the keys it names. A clock update with zero keys leaves all entry times intact.

The compactor writes `MultiStore` with a shared wall-clock reading and each key's original relative
last use. The reader keeps that clock group with the compacted entries it dates. The estimate uses
the distance from the newest preserved use in the group and the native counter's Unix-time origin.
Later access events supply their wall-clock reading to the entries they name. Clock adjustments and
missing events can reduce the precision of the compacted estimates.
[Upstream access replay](https://github.com/desktop-app/lib_storage/blob/0dd4c906021e2c66feb3b178647b70e3751cf4ca/storage/cache/storage_cache_database_object.cpp#L564-L579)
and [compactor record writing](https://github.com/desktop-app/lib_storage/blob/0dd4c906021e2c66feb3b178647b70e3751cf4ca/storage/cache/storage_cache_compactor.cpp#L361-L366).

### 5.8 Place ids

```cpp
using PlaceId = std::array<uint8, 7>;

QString PlaceFromId(PlaceId place) {          // storage_cache_database_object.cpp
    for (auto i = 0; i != place.size(); ++i) {
        pushDigit(place[i] & 0x0F);           // LOW nibble first
        pushDigit(place[i] >> 4);
        if (!i) result.push_back('/');
    }
}
```

Each byte is written **low nibble first**, and a directory separator follows the first byte — which is where
the two-character bucket directories (`00` … `FF`) come from. Example: the raw bytes
`12 DE DB 9A 6F F5 19` render as `21/EDBDA9F65F91`.

### 5.9 Cache versions

`DatabaseObject::computePath()` returns `base + std::to_string(version) + '/'`, and a little-endian
`int32` in a file called `version` names the live generation. The reader enumerates numeric generation
directories, including those whose index is missing. The marked directory takes precedence when present.
Within each generation Telegram adopts a completed `binlog-ready` before it opens `binlog`. Recovery
reads in that order. A complete ready index controls which keys are live. The regular index can still
supply matching copies, and errors in that optional index are silent. When the ready index cannot be
replayed, recovery reports the problem and tries the regular index. If neither copy is complete,
a readable prefix is retained, with `binlog-ready` taking
precedence when both contain one. [Upstream index opening](https://github.com/desktop-app/lib_storage/blob/0dd4c906021e2c66feb3b178647b70e3751cf4ca/storage/cache/storage_cache_database_object.cpp#L193-L204)
Older indexes can supply other keys and alternate locations for a current key with the same size and
checksum. The lookup retains the directory and place named by each index, including when version
numbers coincide. Each generation also contributes the places named by its surviving entries to the
set of indexed locations used during orphan recovery. Every indexed value is verified against the
current entry before publication.

When both copies stop after readable records, historical recovery also considers the second prefix.
These entries follow the normal generation indexes in recovery order and use the same size and
checksum checks. The manifest labels files using these supplemental entries `binlog-fallback`.
A companion can also supply another physical copy of an already selected entry when its key, size
and checksum agree. This applies within the selected generation with `--live-version-only`.
The orphan scan excludes places named by the readable companion prefix of the selected generation.

### 5.10 Reading while the app is running

A live client holds `LockFile` on `[0, 4)` of the binlog. That is four bytes of magic, so the reader catches
the resulting `IOException`, sets `IsLocked`, and continues from offset 4. Nothing else is affected.

---

## 6. Streamed media (`media_cache`)

> Source: `Telegram/SourceFiles/media/streaming/media_streaming_reader.cpp`

```cpp
constexpr auto kPartSize          = Loader::kPartSize;          // 128 KiB
constexpr auto kPartsInSlice     = 64;
constexpr auto kInSlice          = kPartsInSlice * kPartSize;  // 8 MiB
constexpr auto kMaxPartsInHeader = 64;
constexpr auto kMaxOnlyInHeader  = 80 * kPartSize;             // 10 MiB
constexpr auto kPartsOutsideFirstSliceGood = 8;

Storage::Cache::Key Reader::CacheHelper::key(int sliceNumber) const {
    return Storage::Cache::Key{ baseKey.high, baseKey.low + sliceNumber };
}
```

A streamed file therefore lives at keys `baseKey + n`: slice 0 is the *header*, slice `n` holds file bytes
`[(n-1)·kInSlice, n·kInSlice)`. `StorageFileLocation::bigFileBaseCacheKey()` in
`ui/image/image_location.cpp` reserves the bottom nine bits of `low` for slices. The file identity is
`(high, low & ~0x1FF)`, and the slice number is `low - baseLow`. Many unrelated documents share `high`,
so grouping by `high` alone merges different files. Clearing the slice bits also recovers the correct
base when slice 0 has been evicted; the lowest surviving entry must not be assumed to be the header.

### 6.1 Two serializations

**Contiguous** — the raw bytes of the slice. `IsContiguousSerialization(size, maxSliceSize)` is
`size % kPartSize == 0 || size == maxSliceSize`; the reader then splits the value into part-aligned chunks.

**Complex** — an explicit list of the parts that did arrive:

```cpp
uint32 count;                  // 1 .. 80   (kMaxOnlyInHeader / kPartSize)
repeat count:
    uint32 offset;             // part-aligned, relative to the slice
    uint32 size;
    byte   data[size];         // offset + size must fit inside maxSize
```

### 6.2 Headers

Slice zero can hold continuous file bytes or a table of **file-absolute** ranges, such as an MP4
`moov` index at the end of the file. When the client serializes a good header together with the first
slice, it writes the complex header first. The appended first-slice ranges start at zero. An empty
appended table is valid. The client can add zero padding to disambiguate a serialized length.

```
header map (offsets at/after 8 MiB)  ‖  first-slice map (offsets from 0)
```

### 6.3 Reassembly

`SliceLayoutReader` validates the framing, including an optional first slice and permitted padding.
The planner combines the selected ranges and identifies the media from the reconstructed prefix.
The original length can be absent.
A native part shorter than the part size used by its writer ends at EOF. If both 128 KiB and
1 MiB layouts fit a table, the last part must be short in both to establish EOF. When an independently verified header map holds such
a part, its endpoint and digest can distinguish a raw final body slice from a legal table with the same
serialized bytes. A container boundary can also settle the choice when raw bytes reach it exactly and the
table interpretation would put a native short final part before it or violate both supported part layouts.
Splitting a folded raw slice into 128 KiB output ranges does not establish the native part size.
The planner evaluates both supported sizes against the actual table entries and the folded slice length.
Within a scan, a confirmed choice stays associated with that same checksum-verified entry. An unresolved
unaligned tail favors the table.
64Gram can use 1 MiB parts within the same 8 MiB slice span. A value aligned to 128 KiB can then represent
either raw bytes or a sparse table with a short final part. Verified part geometry and media headers guide the
choice, and the report records remaining uncertainty.
[Telegram's part validation](https://github.com/telegramdesktop/tdesktop/blob/d9e3a015e30b62e3af643e71d5198bc1c883a09a/Telegram/SourceFiles/media/streaming/media_streaming_loader.cpp#L13-L17) ·
[slice serialization](https://github.com/telegramdesktop/tdesktop/blob/d9e3a015e30b62e3af643e71d5198bc1c883a09a/Telegram/SourceFiles/media/streaming/media_streaming_reader.cpp#L778-L799) ·
[64Gram part sizing](https://github.com/TDesktop-x64/tdesktop/commit/71d935bcedec83d6b6eacc2bd8be2216805219ca).

A valid ID3v2.2–2.4 header establishes the minimum end of the tag even when the first audio frame
is missing. A v2.4 footer, when declared, contributes another ten bytes to that bound. A verified ADTS
header extends the minimum to the end of the declared frame, including when the frame follows an ID3 tag.
The stream probe follows consecutive frame lengths in 16 KiB windows. It carries up to six bytes of
a split header and stops at a gap or invalid frame boundary. A tag alone leaves the audio format
provisional, so losing the first frame cannot turn previously verified AAC into MP3 in the same session.
[ID3v2.3 tag size](https://id3.org/id3v2.3.0) · [ID3v2.4 footer](https://id3.org/id3v2.4.0-structure) ·
[ADTS frame length](https://github.com/FFmpeg/FFmpeg/blob/master/libavcodec/adts_header.c#L44-L69)

`StreamedFileWriter` writes verified ranges at their offsets and sets the final logical length. It requests
sparse allocation for gaps on Windows and uses normal seek-created holes on systems that support them.
An unsupported filesystem can allocate the full span. Coverage counts overlapping ranges once and
divides cached bytes by the minimum expected original size. The last indexed body slice supplies a
lower bound even when its data is missing. For an unreadable unaligned body, the bound subtracts the
maximum table framing from the indexed size. The framing comprises a count, up to 80 pairs of offset and
length fields, and up to two padding bytes. A later verified read can establish the actual layout.
The probe starts in the first 4 KiB of contiguous media.
RIFF sizes for WAVE, AVI and WebP, verified ISO box headers, and finite EBML Segment sizes can raise that bound.
For unindexed RIFF values, the probe checks the form declaration separately from a first child whose
header may include storage padding. A recognized ISO `ftyp` major brand and a valid declared box
length establish a lower bound even if the minor version is missing.
The EBML size field encodes a payload length or the unknown-size marker. A finite Segment contributes the
end of its declared payload to the known span. At that boundary the probe can include another finite Segment
when verified header bytes establish the same document type. A recognized continuation with an unverified
document type or an incomplete Segment header leaves the inspection limited. A complete unknown-size
marker leaves the original length unknown.
[RFC 8794 §§6, 9](https://www.rfc-editor.org/rfc/rfc8794.html#section-6)
· [RFC 9559 §4.5](https://www.rfc-editor.org/rfc/rfc9559.html#section-4.5)

For OpenDML AVI the probe
follows verified `AVIX` siblings at their word-aligned offsets. The ISO walk can follow verified headers at later
offsets and identify pure audio in a neutral MP4 container when its movie metadata establishes every track's type.
An open-ended `moov` carries no length of its own, but its
finite children can establish a minimum end. At the inspection limit, the walk keeps verified bounds
and can identify a movie from the final inspected child. JPEG 2000 signatures and image brands disable
the MP4 fallback from a generic ISO brand.
A container declaration alone never extends the output file, and further boxes can follow a fully
cached span.
[RIFF chunk sizes](https://learn.microsoft.com/en-us/windows/win32/xaudio2/resource-interchange-file-format--riff-) ·
[ISO media atom sizes](https://developer.apple.com/documentation/quicktime-file-format/atoms) ·
[JPEG 2000 file identification](https://www.itu.int/rec/dologin_pub.asp?id=T-REC-T.800-201906-S%21%21PDF-E&lang=f&type=items#page=155).

---

## 7. Integrity checks

| Check | Where | Protects against |
|---|---|---|
| `SHA256(localKey ‖ salt ‖ header)` | TDEF header | wrong local key, non-TDEF file |
| `SHA1(plaintext)[0:16] == msgKey` | local blob | wrong passcode |
| `MD5(payload ‖ len ‖ version ‖ magic)` | TDF$ container | truncated or edited bookkeeping file |
| `XXH32(value, 0)` | every cache value | stale version folder, corrupt place file |

None of these are authentication — they are integrity checks against noise, and that is exactly what is
needed to avoid writing 80 000 files of garbage when something is off.

> Source for the checksum: `lib_storage/storage/cache/storage_cache_database_object.cpp` →
> `uint32 CountChecksum(bytes::const_span data) { return XXH32(data.data(), data.size(), 0); }`
