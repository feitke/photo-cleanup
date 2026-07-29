# Photo Cleanup

Finds duplicate photos and videos in a large, OneDrive-backed library, catalogues them in local SQL Server, and lets you review and remove them from a browser — without ever hard-deleting anything.

## Documentation

| | |
|---|---|
| **[Installation Guide](docs/INSTALLATION.md)** | Prerequisites, build, configure, first run, troubleshooting |
| **[User Guide](docs/USER-GUIDE.md)** | Day-to-day use: scanning, reviewing, approving, restoring |
| **[Configuration Reference](docs/CONFIGURATION.md)** | Every setting, what it does, and when to change it |
| **[Architecture](PhotoCleanup-Architecture.md)** | The design this implements, and why |

**New here?** Read the [Installation Guide](docs/INSTALLATION.md), then do the five-minute rehearsal in [Your first run](docs/USER-GUIDE.md#your-first-run) before pointing the tool at your real library.

---

## What it does

| | |
|---|---|
| **Exact duplicates** | Byte-identical files, photos *and* videos, via SHA-256. Safe to bulk-approve. |
| **Similar photos** | Resized exports, re-compressed shares, light edits — 64-bit perceptual hash (dHash). |
| **Similar videos** | Re-encodes, downscales, container conversions — frame-sampled fingerprints via ffmpeg. |
| **Same filename** | Names that normalise to the same key but whose content differs. Lowest confidence, review-only. |

Nothing is ever hard-deleted. "Delete" means *move to a dated quarantine folder* with a JSON manifest, restorable with one click from the History page.

---

## Quick start

**Requires** .NET 10 SDK and SQL Server (Developer Edition is ideal — no size cap, free for personal use). ffmpeg is optional and only affects near-duplicate *video* detection.

```powershell
dotnet test                                  # 44 tests, incl. the safety invariants
# edit src/PhotoCleanup.Web/appsettings.json — set Roots and the connection string
dotnet run --project src/PhotoCleanup.Web
```

Open <http://127.0.0.1:5178> and click **Start scan**. The database and schema are created on first run. The server binds to loopback only.

**If anything looks wrong**, open <http://127.0.0.1:5178/_diag/status> — a JavaScript-free health report covering environment, folder paths, SQL connectivity, ffmpeg, and whether the UI is actually interactive. `/_diag/scan/start` and `/_diag/scan/progress` drive a scan without the UI.

Full walkthrough: **[Installation Guide](docs/INSTALLATION.md)**.

---

## Read this before your first scan: the OneDrive problem

Your Pictures folder is OneDrive-synced. If **Files On-Demand** is enabled, many files are *placeholders* — full size in the directory listing, zero bytes actually on disk. Any ordinary read silently triggers a download.

Hash 2 TB of placeholders naively and you will pull 2 TB over the network, fill the drive, and stall for days.

The scanner detects placeholders from the directory entry (`FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS`) **before anything opens a file**, and the dashboard shows the count and total size up front. Three policies:

| Policy | Behaviour |
|---|---|
| **`Skip`** *(default)* | Placeholders are catalogued but never opened. They can never be deleted, because their contents were never verified. Zero download risk. |
| **`Hydrate`** | Placeholders are read, accepting the download. Bound it with `MaxHydrationBytes`. |
| *Pre-pin* | In File Explorer, right-click the folder → **Always keep on this device**, let OneDrive finish, then scan normally. |

This one decision determines whether the scan takes twenty minutes or three days.

---

## How the scan avoids reading 2 TB

Seven stages, ordered so that expensive work only ever touches a small remainder:

| Stage | What it does | Cost |
|---|---|---|
| 1. Enumerate | Directory entries only. Nothing is opened. | Minutes |
| 2. Size prefilter | Pure SQL. A file with a unique byte length **cannot** be an exact duplicate — this typically eliminates most of the library before any I/O. | Seconds |
| 3. Quick hash | 64 KB from each end of the survivors. Two seeks, not a full read. | Minutes |
| 4. SHA-256 | Only for quick-hash collisions. | Bounded by *colliding* bytes, not total bytes |
| 5. Image analysis | EXIF (no pixel decode) + perceptual hash. | CPU-bound |
| 6. Video analysis | ffprobe metadata + frame-sampled fingerprints. | The long pole |
| 7. Grouping | BK-tree near-duplicate clustering, keeper election. | Seconds |

Every stage is resumable — work is selected by `ScanState`, so an interrupted scan picks up where it stopped. Re-scans skip any file whose size and timestamp are unchanged, so a second run takes minutes.

**Tune `IoConcurrency`:** 2–4 for spinning disks or network shares, 8–16 for NVMe. Over-parallelising an HDD makes it slower, not faster.

---

## Video deduplication

**Exact duplicates** work with no extra setup — SHA-256 is format-agnostic, and the size prefilter is especially effective on large files.

**Near-duplicates** sample frames at fixed *fractions* of the runtime (10%, 30%, 50%, 70%, 90% by default) and dHash each one, giving a 5×64 = 320-bit fingerprint. Sampling by fraction rather than absolute time is what makes it robust: resolution, bitrate, container and frame rate all change between copies, but the same moment still sits at the same fraction of the runtime.

Measured on synthetic clips:

| Comparison | Distance (of 320) | Result |
|---|---|---|
| Original vs 480×270 re-encode at crf 34 | **6** | Match |
| Original vs unrelated clip | **141** | Correctly rejected |
| Original vs copy trimmed by 2s | **75** | Missed — see below |

**Known limitation:** trimming shifts every sample point, so trimmed copies are not detected. The alternative — dense sampling with sequence alignment — costs orders of magnitude more decode time across a multi-terabyte library. Trimmed copies still get caught by exact matching if they are byte-identical.

Without ffmpeg the tool degrades gracefully: videos are still enumerated, hashed and exact-matched; only near-duplicate video detection goes dark, and the dashboard says so.

---

## Safety model

Six independent guardrails. Any one of them failing should still leave your photos intact.

1. **Nothing is ever hard-deleted.** Files move to `<root>\.photocleanup-quarantine\<date>\` with a JSON manifest recording original path, size and SHA-256. Quarantine sits *inside* the synced tree on purpose, so the quarantined copies are themselves backed up.

2. **Keeper election is deterministic and explained.** Exact groups are byte-identical, so only provenance matters — oldest capture date → oldest on disk → shallowest folder → no copy-suffix → shortest name → lowest ID. Near groups are *not* identical, so quality wins instead: highest resolution → longest runtime → largest file. Keeping a downscaled export over its original would be a silent quality loss. Every choice shows its reason and is overridable by clicking another tile.

3. **The last-copy invariant.** A plan that would remove every member of a group is rejected in `Core` — not in the UI — and re-checked against the live filesystem immediately before each individual move. This is the rule the whole tool exists to protect.

4. **Verify-then-move.** Size and SHA-256 are re-checked immediately before touching a file. Anything that changed since the scan is skipped, not guessed at.

5. **Dry run by default.** The Plan page shows exactly what would move and how much would be freed. Execution needs a separate confirmation on that specific plan.

6. **OneDrive's recycle bin is the backstop.** Deletions inside a synced folder propagate to the cloud, where OneDrive retains them for 30 days (personal) or 93 days (business).

Additional hard rules: never touch anything outside a configured root; never delete an unhashed file; never delete a cloud placeholder; log every action to the database *before* performing it.

### These rules are tested

```
dotnet test
```

44 tests, including an end-to-end run of the quarantine flow against a real filesystem. The critical ones prove the tool *refuses* the dangerous case:

- rejects a plan that would delete every member of a group — and both files are still on disk afterwards
- rejects deleting an unhashed file, a cloud placeholder, or anything outside a root
- rejects an exact-group deletion when no retained member shares the hash
- skips a file whose content changed between planning and execution
- restores a quarantined file, and refuses to restore over an occupied path

---

## Project layout

```
PhotoCleanup.sln
├── src/PhotoCleanup.Core/          no ASP.NET dependencies — unit-testable in isolation
│   ├── Scanning/                   enumeration, placeholder detection, bulk writer
│   ├── Hashing/                    quick hash, SHA-256, dHash
│   ├── Video/                      ffmpeg locator, ffprobe, frame fingerprinting
│   ├── Grouping/                   BK-tree, clustering, name normalisation, group builder
│   ├── Safety/                     keeper election, plan validator, quarantine
│   ├── Pipeline/                   stage orchestration, bulk hash writeback
│   └── Data/                       EF Core model + migrations
├── src/PhotoCleanup.Web/           Blazor Server: UI and background scanner in one process
└── tests/PhotoCleanup.Tests/
```

---

## Notable implementation decisions

**Magick.NET rather than ImageSharp.** ImageSharp 4.0 introduced a build-time licence key that fails the build even for free/personal use, and it cannot decode HEIC at all — which matters for a library full of iPhone photos. Magick.NET is Apache 2.0, needs no key, and handles HEIC natively.

**dHash implemented inline.** `CoenM.ImageSharp.ImageHash` pins ImageSharp 2.1.3, which would have forced a two-major-version downgrade of the imaging stack. dHash is ~20 lines.

**`SqlBulkCopy` for writes, EF Core for reads.** EF row-by-row inserts collapse at hundreds of thousands of rows. Enumeration and hash writeback stage into a temp table and reconcile with a single joined statement.

**BK-tree in memory, not in SQL.** Hamming distance is not a sargable SQL predicate, so pushing near-duplicate search into T-SQL would degrade to a full table scan per probe.

**Seed-anchored clustering, not union-find.** Transitive clustering chains "A is near B, B is near C" into enormous blobs of unrelated photos. Anchoring on a seed guarantees every member is within the threshold of that seed.

**`PathHash` is indexed, not `RelativePath`.** SQL Server caps index keys at 1700 bytes; deep paths exceed that. A SHA-256 of the lowercased relative path gives a fixed-width unique key.

**Solid-colour fingerprints are excluded.** An all-black frame hashes to zero. Without filtering, every blank scan and black video intro in the library would collapse into one meaningless group of thousands.

---

## Suggested first run

1. Set `Roots` to a **small test folder** first, not your whole Pictures library.
2. Scan, then walk the Exact duplicates page and check the keeper choices look right.
3. Approve one group, run the plan, confirm the file lands in quarantine, then **restore it** from History to prove the round trip works.
4. Only then point it at the real library.
