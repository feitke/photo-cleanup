# Configuration Reference

All settings live in `src/PhotoCleanup.Web/appsettings.json`. Every value has a working default — you normally only need to set `Roots` and the connection string.

Remember that backslashes must be doubled in JSON: `C:\\Users\\Kevin\\Pictures`.

---

## Connection string

```jsonc
"ConnectionStrings": {
  "PhotoCleanup": "Server=.;Database=PhotoCleanup;Trusted_Connection=True;TrustServerCertificate=True;Encrypt=False"
}
```

| Part | Notes |
|---|---|
| `Server=.` | Default local instance. Use `.\\SQLEXPRESS` for a named instance. |
| `Database=PhotoCleanup` | Created automatically on first run. |
| `Trusted_Connection=True` | Windows authentication. |
| `TrustServerCertificate=True` | Needed for a local instance with a self-signed certificate. |

The schema stores metadata only — no images — so it stays small. A 500,000-file library lands well under 1 GB.

---

## Folders

### `Roots`

```jsonc
"Roots": [ "C:\\Users\\Kevin\\Pictures", "D:\\Archive\\Photos" ]
```

Folders to scan, recursively. **Nothing outside these paths is ever read or modified** — it's enforced as a validator rule, not just a convention.

### `QuarantineFolderName`

Default: `".photocleanup-quarantine"`

Where removed files go. A relative name is resolved against the first root; an absolute path is used as-is.

Keeping it inside the OneDrive-synced tree is deliberate: quarantined files stay backed up while you decide, and OneDrive's own recycle bin becomes a further safety net.

### `ExcludedDirectoryNames`

Default: `[".photocleanup-quarantine", "$RECYCLE.BIN", "System Volume Information", ".git", "node_modules"]`

Folder names skipped during enumeration, matched case-insensitively at any depth.

---

## Cloud placeholders

### `PlaceholderPolicy`

Default: `"Skip"`

How to treat OneDrive Files On-Demand placeholders — files that show full size in Explorer but hold zero bytes on disk.

| Value | Behaviour |
|---|---|
| `"Skip"` | Catalogue them, never open them. They can never be deleted because their contents were never verified. **No download can occur.** |
| `"Hydrate"` | Read them, accepting that the cloud provider downloads each one. Bound it with `MaxHydrationBytes`. |

This is the most consequential setting in the file. On a 2 TB cloud-backed library it's the difference between a twenty-minute scan and a three-day one.

### `MaxHydrationBytes`

Default: `0` (unlimited)

A hard ceiling, in bytes, on how much a single scan may download when `PlaceholderPolicy` is `"Hydrate"`. When reached, the remaining placeholders are skipped and the dashboard says so.

Useful values: `10737418240` (10 GB), `53687091200` (50 GB).

---

## Performance

### `IoConcurrency`

Default: `4`

Concurrent file readers during quick-hash and SHA-256.

| Storage | Suggested |
|---|---|
| External USB / spinning disk / network share | 2–4 |
| Internal SATA SSD | 6–8 |
| Internal NVMe | 8–16 |

Over-parallelising a mechanical disk makes it **slower**, not faster — the heads thrash between files. Measure rather than guess.

### `CpuConcurrency`

Default: `0`, meaning "use all cores"

Concurrent decoders during image analysis. Video analysis automatically uses half this value, because ffmpeg is itself multi-threaded and one process per core badly oversubscribes the machine.

### `BulkBatchSize`

Default: `10000`

Rows per `SqlBulkCopy` batch during enumeration. Rarely worth changing.

### `MinFileSizeBytes`

Default: `4096` (4 KB)

Files smaller than this are ignored entirely — thumbnails, sidecars, and assorted junk that would otherwise bloat the database without being worth deduplicating.

---

## Duplicate detection

### `NearDuplicateThreshold`

Default: `30`, range `0`–`256`

Maximum Hamming distance, over a **256-bit DCT perceptual hash**, for two **photos** to be grouped as similar.

| Value | Effect |
|---|---|
| 10–20 | Very strict. Near-identical re-compressions only. |
| **30** | Default. Catches resizes, re-compressions and light edits. |
| 40–60 | Looser. Burst shots start grouping together. |
| 80+ | Not recommended. Unrelated photographs begin to merge. |

The scale changed in the `PerceptualHash256` migration. The previous 64-bit difference hash recorded only the *sign* of the brightness change between horizontally adjacent pixels, which made it nearly blind to smooth images: an overcast sky scored 7 bits set out of 64, a dark room 0, and two entirely unrelated photographs sat a distance of 5 apart. Skies, sunsets and dark interiors collapsed into enormous false groups.

The DCT hash thresholds low-frequency coefficients at their own median, so exactly half the bits are set for every image no matter how flat it is. The same unrelated images that scored 5 apart now score 120–142, out of 256.

Has no effect on exact-duplicate detection, which is always byte-exact.

### `VideoNearDuplicateThreshold`

Default: `150`, range `0`–(`VideoFrameSamples` × 256)

Maximum Hamming distance across the whole video fingerprint for two **videos** to be grouped. The default of 150 across 5 frames is 30 bits per frame, matching the image threshold's strictness.

Measured on test clips: a 480×270 crf-34 re-encode of a 1280×720 original matches comfortably; an unrelated clip is rejected by a wide margin.

### `MaxNearGroupSize`

Default: `60`

Upper bound on members in a single near-duplicate group. A group that reaches this size is almost always a symptom of too loose a threshold rather than a real find, so the UI flags it rather than presenting it as a genuine result. If you see that badge, lower `NearDuplicateThreshold`.

### `VideoFrameSamples`

Default: `5`

Frames sampled per video, spread evenly between 10% and 90% of the runtime. More samples means a more discriminating fingerprint and proportionally more decode time.

Changing this after scanning invalidates existing fingerprints — they're only compared against others of the same width, so old and new coexist safely but won't match each other. Clear `VideoFingerprint` and rescan for consistency.

### `MinVideoDurationSeconds`

Default: `1.0`

Videos shorter than this are not fingerprinted. Frame sampling is unreliable on very short clips.

### `EnableVideoFingerprinting`

Default: `true`

Set to `false` to skip video frame analysis entirely — the slowest stage. **Exact video duplicates are still detected**, since SHA-256 doesn't care about file format.

### `FfmpegDirectory`

Default: `null` (search `PATH`)

Folder containing `ffmpeg.exe` and `ffprobe.exe`. Set this if you unzipped ffmpeg somewhere rather than installing it.

Without ffmpeg the tool degrades gracefully: videos are enumerated, hashed and exact-matched as normal; only near-duplicate video detection is unavailable, and the dashboard says so.

---

## File type classification

### `ImageExtensions`

Default: `.jpg .jpeg .png .gif .bmp .tif .tiff .webp .heic .heif`

Files eligible for EXIF reading and perceptual hashing. HEIC works because the imaging stack is Magick.NET rather than ImageSharp.

### `VideoExtensions`

Default: `.mp4 .mov .avi .mkv .m4v .mts .wmv .3gp`

Files eligible for ffprobe metadata and frame fingerprinting.

Anything in neither list is still enumerated, hashed and exact-matched — it just never participates in similarity detection.

---

## Miscellaneous

### `ThumbnailCachePath`

Default: `%LOCALAPPDATA%\PhotoCleanup\thumbs`

Generated review thumbnails. Safe to delete at any time; they regenerate on demand.

---

## Complete example

```jsonc
{
  "ConnectionStrings": {
    "PhotoCleanup": "Server=.;Database=PhotoCleanup;Trusted_Connection=True;TrustServerCertificate=True;Encrypt=False"
  },
  "PhotoCleanup": {
    "Roots": [ "C:\\Users\\Kevin\\Pictures" ],
    "QuarantineFolderName": ".photocleanup-quarantine",

    "PlaceholderPolicy": "Skip",
    "MaxHydrationBytes": 0,

    "IoConcurrency": 4,
    "CpuConcurrency": 0,
    "BulkBatchSize": 10000,
    "MinFileSizeBytes": 4096,

    "NearDuplicateThreshold": 10,
    "VideoNearDuplicateThreshold": 40,
    "VideoFrameSamples": 5,
    "MinVideoDurationSeconds": 1.0,
    "EnableVideoFingerprinting": true,
    "FfmpegDirectory": null
  },
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Microsoft.AspNetCore": "Warning",
      "Microsoft.EntityFrameworkCore": "Warning"
    }
  }
}
```

Settings are read at startup — restart the application after editing.
