# Photo Cleanup — Recommended Architecture

**Target:** ~2 TB OneDrive-synced Pictures folder, local SQL Server, C#/.NET, browser-based review UI, exact + near-duplicate detection.

**Non-negotiable requirement:** an original is never lost. Every design decision below is subordinate to that.

---

## 1. Platform decisions

| Decision | Choice | Rationale |
|---|---|---|
| Runtime | **.NET 10 (LTS)** | Released 11 Nov 2025, supported to 10 Nov 2028. Long support window for a tool you'll run for years. |
| App model | **ASP.NET Core Blazor Server**, single process | One `dotnet run` gives you the web UI *and* the scanner. No JS build chain, no separate API, no client/server DTO layer. Lowest maintenance for a single-user local tool. |
| Data access | **EF Core 10** for queries/UI, **`SqlBulkCopy`** for the enumeration insert | EF row-by-row inserts collapse at 100k+ rows. Bulk copy for writes, EF for everything else. |
| Database | **SQL Server Developer Edition**, local instance | Full feature set, free for non-production use, and no database size cap. Moot in any case — the schema stores metadata only, no image blobs, so ~500k files lands well under 1 GB. |
| Image decode / EXIF | **MetadataExtractor** (Apache 2.0) for metadata; **Magick.NET-Q8-AnyCPU** (Apache 2.0) for decode + thumbnails | MetadataExtractor reads EXIF without decoding pixels — dramatically faster. Magick.NET only where pixels are actually needed. |
| Perceptual hash | **256-bit DCT pHash, implemented inline** | A difference hash was tried first and failed on real libraries - see below. |
| Video decode | **ffmpeg / ffprobe**, invoked as a process | No wrapper package, so video support can degrade gracefully when ffmpeg is absent. |

> **Why not ImageSharp.** The obvious choice, and it was the original pick — but ImageSharp 4.0 introduced a **build-time licence key** that fails compilation even under the free tier until you register at licensing.sixlabors.com. It also cannot decode HEIC at all, which is disqualifying for a library full of iPhone photos. Magick.NET is Apache 2.0 with no key, and handles HEIC natively.
>
> `CoenM.ImageSharp.ImageHash` was likewise dropped: its current release pins ImageSharp 2.1.3, so using it would have forced the imaging stack back two major versions. dHash is short enough to own.

---

## 2. Solution structure

Two projects. Resist adding more.

```
PhotoCleanup.sln
├── PhotoCleanup.Core/          class library
│   ├── Scanning/               enumerator, placeholder detection
│   ├── Hashing/                quick hash, SHA-256, pHash
│   ├── Grouping/               exact grouper, BK-tree near-dup index
│   ├── Safety/                 keeper election, delete-plan validator
│   └── Data/                   DbContext, entities, migrations
└── PhotoCleanup.Web/           Blazor Server host
    ├── Services/ScanService    BackgroundService + Channel pipeline
    ├── Components/             Dashboard, GroupReview, History
    └── Endpoints/Thumbnail     /thumb/{fileId}?w=320
```

Core has zero ASP.NET dependencies, so the pipeline stays unit-testable without spinning up a host.

---

## 3. Data model

```sql
Roots        (RootId, Path, AddedUtc, LastScanUtc)

Files        (FileId BIGINT IDENTITY, RootId, RelativePath NVARCHAR(400),
              FileName, Extension, SizeBytes BIGINT,
              CreatedUtc, ModifiedUtc,
              IsPlaceholder BIT, IsReadOnly BIT,
              QuickHash BINARY(16) NULL,     -- head+tail+size
              Sha256 BINARY(32) NULL,
              PHash BINARY(8) NULL,
              ScanState TINYINT,             -- 0 enumerated .. 3 fully hashed
              LastSeenUtc, IsMissing BIT)

ImageMeta    (FileId PK/FK, Width, Height, DateTakenUtc,
              CameraMake, CameraModel, Orientation)

DupGroups    (GroupId, GroupType TINYINT,    -- 0 exact, 1 near
              MemberCount, WastedBytes, ResolvedUtc NULL)

DupMembers   (GroupId, FileId, IsKeeper BIT, Distance TINYINT)

Actions      (ActionId, FileId, ActionType,  -- quarantine | restore | purge
              QuarantinePath, PerformedUtc, RestoredUtc NULL,
              SizeBytes, Sha256AtAction BINARY(32))
```

**Indexes that matter:**

- `Files(SizeBytes) INCLUDE (FileId, RootId)` — drives the size prefilter, the single most important query.
- `Files(Sha256)` filtered `WHERE Sha256 IS NOT NULL` — exact grouping.
- `Files(RootId, RelativePath)` **unique** — idempotent rescans.
- `Files(FileName)` — the "matching names" heuristic from the original brief.

`Actions.Sha256AtAction` is the audit anchor: it proves what was deleted, and lets a restore verify byte-identity.

---

## 4. Scan pipeline

Five stages, each a `Channel<T>` with its own concurrency setting. The ordering exists to avoid reading 2 TB off disk.

**Stage 1 — Enumerate (metadata only, no file opens).**
`System.IO.Enumeration.FileSystemEnumerator<T>` reads name, size, timestamps, and attributes straight from the directory entry. Nothing is opened, so nothing hydrates. Batch to `SqlBulkCopy` in 10k-row chunks. Expect minutes, not hours.

**Stage 2 — Size prefilter (pure SQL, zero I/O).**
A file with a unique byte size cannot be an exact duplicate of anything. One `GROUP BY SizeBytes HAVING COUNT(*) > 1` typically eliminates 60–90% of candidates before a single byte is read.

**Stage 3 — Quick hash.**
For survivors only: read first 64 KB + last 64 KB + size, hash to 16 bytes. Two seeks per file instead of a full read. Collisions here are rare and get resolved in stage 4.

**Stage 4 — Full SHA-256.**
Only for files that collide on quick hash. `SHA256.HashDataAsync` over a `FileStream` with `SequentialScan`. This is the only stage that reads whole files, and by now it's a small fraction of the corpus.

**Stage 5 — Perceptual hash (images only).**
Requires pixel decode, so it's the expensive stage — CPU-bound, unlike 1–4. Run it as a separate, resumable pass with `Parallel.ForEachAsync`, `MaxDegreeOfParallelism = Environment.ProcessorCount`. Skip files already carrying a `PHash`.

**Concurrency tuning:** stages 3–4 are I/O-bound. Use **2–4** concurrent readers on spinning disk or a network share, **8–16** on NVMe. Over-parallelizing an HDD makes it slower, not faster. Make this a config value and measure.

**Incremental rescans:** skip any file whose `(RelativePath, SizeBytes, ModifiedUtc)` is unchanged. A second scan should take minutes.

---

## 5. The OneDrive problem — handle this first

Your Pictures folder is OneDrive-synced, and if Files On-Demand is enabled, many files exist locally only as **placeholders**: full size in the directory entry, zero bytes actually on disk. Any ordinary read (`FileStream`, `File.ReadAllBytes`) silently triggers hydration — the file downloads in full.

Hash 2 TB of placeholders naively and you will download 2 TB, fill the drive, and stall for days.

**Detection, before any read:**

```csharp
const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
const FileAttributes RecallOnOpen       = (FileAttributes)0x00040000;

bool isPlaceholder =
    attrs.HasFlag(RecallOnDataAccess) ||
    attrs.HasFlag(RecallOnOpen)       ||
    attrs.HasFlag(FileAttributes.Offline);
```

Stage 1 records this as `Files.IsPlaceholder`. Stage 3 then follows one of three configurable policies:

- **Skip** (default) — placeholders are enumerated and size-matched, but never hashed. They can still be exact-duplicate *candidates* by size+name, but are never proposed for deletion without a hash.
- **Hydrate on demand** — read them, accept the download, with a live counter of GB pulled and a hard cap.
- **Pre-pin** — you run `attrib +P /s` on the tree beforehand and let OneDrive download everything before scanning.

The dashboard must show placeholder count and total placeholder bytes up front, before the user commits to a policy. This is the decision that determines whether the tool takes 20 minutes or three days.

---

## 6. Duplicate detection

### Exact duplicates
`GROUP BY Sha256 HAVING COUNT(*) > 1`. SHA-256 collisions are not a practical concern. These groups are byte-identical — safe to auto-select keepers.

### Name-matched (the brief's second criterion)
`IMG_1234.JPG` and `IMG_1234 (1).JPG` with different hashes are **not** duplicates and must never be auto-deleted. Surface them as a separate, lower-confidence review queue. Normalize `" (n)"`, `"-copy"`, `"_1"` suffixes for matching.

### Near-duplicates
256-bit DCT perceptual hash, **Hamming distance ≤ 30** as the default threshold (tunable in the UI, with a live count of groups produced at each setting).

Naive pairwise comparison is O(n²) — at 300k images that's 45 billion comparisons. Two viable indexes:

- **BK-tree** over Hamming distance. Simple, ~100 lines, good enough at this scale.
- **Multi-index hashing** — split the 64-bit hash into 4×16-bit bands and index each. By the pigeonhole principle, two hashes within distance 3 must match exactly on at least one band. Faster, tighter distance ceiling.

Start with the BK-tree. Build it in memory in Core; **do not attempt Hamming distance in T-SQL.**

Near-duplicate groups are **always** manual-review-only. A resized export and its original are genuinely different files, and only you can say which one to keep.

---

### Why not a difference hash

The first implementation used a 64-bit dHash: reduce to 9×8 greyscale, compare each pixel with its right-hand neighbour, one bit per comparison. It is the standard cheap choice and it tested well on detailed images.

It failed badly in production. dHash records only the **sign** of the brightness change between horizontally adjacent pixels, so an image that is smooth left-to-right produces almost no set bits. Measured on synthetic low-detail frames:

| Image | Bits set (of 64) |
|---|---|
| Bright overcast sky | 7 |
| Hazy blue sky | 14 |
| Dark indoor wall | 0 |
| Dim evening sky | 5 |

Everything clusters near zero, so unrelated photographs land 5–7 apart — inside any usable threshold. In a phone library full of skies, sunsets and dim interiors, this merged thousands of unrelated images into single groups.

A DCT hash thresholds the low-frequency coefficients at **their own median**, which guarantees exactly half the bits are set for every image regardless of how flat it is. The same four images above score 120–142 apart out of 256. A flat frame with no structure at all is rejected outright rather than being given a confident-looking fingerprint built from rounding noise.

The lesson generalises: a perceptual hash whose bit density depends on image content will fail on whichever content produces sparse hashes, and a library is exactly where that content accumulates.

---

## 6a. Video deduplication

**Exact duplicates need nothing extra.** SHA-256 is format-agnostic, and because videos are large, the size prefilter is unusually effective on them — most video files in a library have a unique byte length.

**Near-duplicates** require frame decoding. The fingerprint samples frames at fixed *fractions* of the runtime (10/30/50/70/90% by default) and dHashes each, giving 5 × 64 = 320 bits. Sampling by fraction rather than absolute time is what makes it robust: resolution, bitrate, container and frame rate all differ between copies, but the same moment still sits at the same fraction of the runtime.

Because summing per-frame Hamming distances is itself a metric, the same BK-tree serves images (1 block) and video (N blocks) without modification.

ffmpeg is asked for raw 9×8 greyscale directly (`-vf scale=9:8 -pix_fmt gray -f rawvideo -`), so no image decoder is involved — the 72 bytes off the pipe *are* the dHash input. `-ss` precedes `-i` for keyframe seek, which is the difference between milliseconds and minutes on a long file.

Measured on synthetic clips:

| Comparison | Distance (of 320) | Outcome at threshold 40 |
|---|---|---|
| 1280×720 original vs 480×270 crf-34 re-encode | 6 | Match |
| Original vs unrelated clip | 141 | Correctly rejected |
| Original vs copy trimmed by 2 s | 75 | **Missed** |

**Known limitation:** trimming shifts every sample point, so trimmed copies are not detected. The alternative — dense sampling with sequence alignment — costs orders of magnitude more decode time across a multi-terabyte library. Accepted and documented rather than hidden.

Without ffmpeg the tool degrades gracefully: videos are still enumerated, hashed and exact-matched; only near-duplicate video detection goes dark, and the dashboard says so.

---

## 7. Safety model

Six independent guardrails. Any one of them failing should still leave your photos intact.

1. **Nothing is ever hard-deleted.** "Delete" means *move to quarantine*: `\Pictures\.photocleanup-quarantine\{yyyy-MM-dd}\{fileId}_{originalName}`, plus a JSON manifest recording the original full path, size, and SHA-256. Restore is a manifest replay. Purge is a separate, explicit, dated action.

2. **Keeper election runs before any UI is shown**, and is deterministic:
   oldest `DateTaken` → oldest `Created` → shortest path depth → filename without a copy-suffix → shortest name → lowest FileId. Displayed with the reason, and overridable.

3. **The last-copy invariant.** A delete plan is rejected — hard, in Core, not in the UI — if it would remove every member of a group. Assert it again immediately before each file move. This is the rule that makes the tool safe.

4. **Verify-then-move.** Re-stat the file and re-check its hash immediately before moving. If size or hash changed since the scan, abort that item. Guards against edits between scan and cleanup.

5. **Dry run is the default.** The delete button produces a plan: files, sizes, keeper for each group, total reclaimed. Execution requires a separate confirm on that specific plan.

6. **OneDrive's own recycle bin is your backstop.** Deletions inside a synced folder propagate to the cloud, where OneDrive retains them for 30 days (personal) or 93 days (business). Verify your retention setting before the first purge. Quarantine *inside* the synced tree — that way the quarantine folder is itself backed up.

**Additional hard rules:** never touch anything outside a configured Root; skip system, hidden, and `.photocleanup-*` paths; require exclusive access before moving; log every action to `Actions` before performing it, not after.

---

## 8. Review UI

- **Dashboard** — scan progress by stage, file/byte counts, placeholder warning, reclaimable-space estimate.
- **Exact groups** — compact list, keeper preselected, bulk-approve is reasonable here since members are byte-identical.
- **Near groups** — side-by-side thumbnails at ≥400px with dimensions, file size, date taken, camera, and full path. This is where the actual judgment happens; give it the most screen real estate.
- **Plan review** — the dry run, before confirmation.
- **History** — every action, with one-click restore from quarantine.

Thumbnails come from a `/thumb/{fileId}?w=320` minimal-API endpoint: ImageSharp decode, resize, cache to `%LOCALAPPDATA%\PhotoCleanup\thumbs\`, `IMemoryCache` in front. Never decode a full-resolution image inside a Blazor render path. Never serve a placeholder as a thumbnail — show a "cloud-only" badge instead, so browsing the UI can't accidentally hydrate your library.

Bind to `localhost` only. No auth needed; it's single-user and loopback-bound.

---

## 9. Expected performance

For ~2 TB:

| Stage | Cost |
|---|---|
| Enumerate | Minutes. No file reads. |
| Size prefilter | Seconds. Pure SQL. |
| Quick hash | Minutes to ~1 hour, depending on how many size collisions survive. |
| Full SHA-256 | Bounded by *colliding* bytes, not total bytes. Typically a small fraction. Worst case, hashing all 2 TB runs ~1 hour at 500 MB/s (NVMe) or ~5 hours at 120 MB/s (HDD/network). |
| Perceptual hash | The long pole. CPU-bound decode; budget hours for a large image count. Resumable, so it can run overnight in passes. |

Placeholder policy dominates every number above. If most of the library is cloud-only, download bandwidth — not disk or CPU — is the binding constraint.

---

## 10. Build order

1. Schema + EF migrations + enumerate-only scan. Verify counts against Explorer.
2. Placeholder detection and the dashboard warning. **Before** anything reads a file.
3. Quick hash → SHA-256 → exact grouping.
4. Keeper election + last-copy invariant + unit tests for both. Test the invariant before writing any delete code.
5. Quarantine move, manifest, restore. Prove restore works on throwaway files first.
6. Blazor review UI for exact groups.
7. Perceptual hash pass + BK-tree + near-group UI.
8. Name-matching queue.

Steps 1–6 alone will recover most of the wasted space, and each step is independently useful. Ship them before starting 7.

---

## Sources

- [.NET 10 release and LTS support policy — dotnet/core release notes](https://github.com/dotnet/core/blob/main/release-notes/10.0/README.md)
- [Announcing .NET 10 — .NET Blog](https://devblogs.microsoft.com/dotnet/announcing-dotnet-10/)
- [The official .NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core)
- [Six Labors: License Changes for Six Labors Products](https://sixlabors.com/posts/license-changes/)
- [Six Labors commercial licensing / pricing](https://sixlabors.com/pricing/)
- [Placeholder files — Windows Compatibility Cookbook, Microsoft Learn](https://learn.microsoft.com/en-us/windows/compatibility/placeholder-files)
- [OneDrive Files On-Demand — Microsoft Learn](https://learn.microsoft.com/en-us/onedrive/files-on-demand-windows)
- [OneDrive file attributes explained — TechTarget](https://www.techtarget.com/searchenterprisedesktop/blog/Windows-Enterprise-Desktop/OneDrive-File-Attributes-Uncovered)
- [SQL Server Express database size limits](https://expressdb.io/sql-server-express-database-size-limit.html)
