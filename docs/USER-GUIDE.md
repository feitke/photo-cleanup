# User Guide

How to use Photo Cleanup day to day. If you haven't installed it yet, start with the [Installation Guide](INSTALLATION.md).

---

## The core promise

**Nothing is ever permanently deleted.** When you clean up a duplicate, the file is *moved* into a dated quarantine folder alongside a manifest recording where it came from and what it hashed to. You can put it back with one click from the History page, at any time, until you explicitly purge it.

Everything below is built on that. If you're ever unsure about a decision, make it — it's reversible.

---

## Your first run

Do a rehearsal before touching your real library. It takes five minutes and it's worth it.

1. Make a folder like `C:\PhotoCleanupTest` and copy a few dozen photos into it. Duplicate a handful — copy/paste some so Windows makes `photo (1).jpg` copies, and resize one or two in Paint so you get near-duplicates too.
2. Point `Roots` at that folder in `appsettings.json`.
3. Run a scan and walk through the review pages.
4. **Approve one group, run the plan, then restore the file from History.** Watch it reappear in its original location.

Once you've seen the round trip work with your own eyes, point it at your real library.

---

## Dashboard

The landing page. Three things to look at:

**The cloud-only warning.** If your library is OneDrive-synced with Files On-Demand, this tells you how many files are placeholders and how much data reading them would cost. Read it before changing any settings — see [Handling cloud-only files](#handling-cloud-only-files) below.

**Library summary.** File counts, total size, how many are photos vs videos, how many have been hashed, and how many produced read errors.

**Recoverable space.** How much you'd get back from each category, and how much is currently approved for cleanup.

### Running a scan

Click **Start scan**. The progress bar shows which of the seven stages is running:

| Stage | What's happening |
|---|---|
| Enumerating | Reading directory entries. No file is opened, so this is fast and safe. |
| Size filtering | Working out which files could possibly be duplicates. Pure database work. |
| Quick hashing | Reading 64 KB from each end of the candidates. |
| Full hashing | SHA-256 on the files that survived. This is the first stage that reads whole files. |
| Image analysis | EXIF and perceptual hashes. |
| Video analysis | ffmpeg frame sampling. Usually the longest stage. |
| Grouping | Building the review queues. |
| Verifying | SHA-256 for every duplicate-group member that doesn't have one yet, so they can actually be acted on. |

Before any of that, a **preflight check** runs: it confirms your folders exist and are readable, and that the scanner can open its own SQL Server connection. Anything wrong is reported immediately and by name, rather than as a progress bar that sits still until a timeout expires.

**Cancelling is safe.** Work is saved as it completes, so restarting resumes rather than starting over. Re-scanning an unchanged library takes minutes because unchanged files keep their hashes.

### The scan log

Under the progress bar is a timestamped **scan log** of everything the scan did — folders enumerated, files skipped and why, counts at each stage, and any warnings. If a scan seems to do nothing, this tells you exactly what happened.

The bar is **indeterminate** (a moving stripe) during enumeration, because the total file count isn't knowable until the walk finishes. Once a stage knows its total, it switches to a real percentage.

### "The scan finished but found nothing"

Usually one of two things, and the completion message distinguishes them:

- **Everything was skipped as cloud-only.** With `PlaceholderPolicy: "Skip"`, OneDrive placeholders are catalogued but never read, so they can't be compared. This is very common for phone-import folders. See [Handling cloud-only files](#handling-cloud-only-files).
- **There genuinely are no duplicates** in that folder. The summary line says how many files were catalogued and hashed, so you can tell the difference at a glance.

---

## Reviewing duplicates

There are four queues, in descending order of confidence. Work through them top to bottom.

### Exact duplicates

Byte-for-byte identical files — same SHA-256. The members are genuinely interchangeable, so which one you keep only affects where the file lives, not what you end up with.

Start here — it's usually where most of the recoverable space is, at essentially zero risk. Three options:

- **Approve this page** — the 20 groups currently shown.
- **Approve ALL *n* groups** — every exact group at once, with a confirmation showing how much space it queues. With tens of thousands of groups, paging through them by hand isn't a workflow anyone would finish, and there's nothing to weigh up per group because the members are interchangeable.
- **Unapprove all** — clears the queue if you change your mind.

Approving still moves nothing. You review the whole plan before anything is quarantined.

### Similar photos

Visually similar but **not** identical: resized exports, re-compressed shares, lightly edited versions. Look at each pair before approving. A 4000px original and its 800px web export are both real files, and only you know whether you still want the small one.

The `distance` pill on each tile shows how different it is from the group's anchor — lower means more similar.

### Similar videos

Videos whose sampled frames match: re-encodes, downscales, container conversions. Same review discipline as similar photos.

**Trimmed videos are not detected.** The fingerprint samples fixed fractions of the runtime, so cutting two seconds off the front shifts every sample. If you have manually trimmed clips, they'll show up as separate files.

### Same filename

Files whose names normalise to the same key but whose *content differs* — `IMG_1234.jpg` and `IMG_1234 (1).jpg` that aren't actually the same picture. The weakest signal in the tool. Treat this as a "worth a look" list rather than a duplicate list.

---

## Choosing what to keep

Each group has one file marked **KEEP** with a green border and a reason.

### How the default is chosen

The rules differ by group type, deliberately:

**Exact groups** are identical, so resolution and file size tell you nothing. Only provenance matters:

1. Oldest capture date (EXIF `DateTimeOriginal`)
2. Oldest file on disk
3. Shallowest folder
4. Filename without a copy suffix — `photo.jpg` beats `photo (1).jpg`
5. Shortest filename

**Similar groups** are *not* identical, so quality wins instead:

1. Highest resolution
2. Longest runtime (video)
3. Largest file — least re-compressed

This matters: the downscaled export is often the *older* file on disk, so applying the provenance rules to a near-duplicate group would quietly throw away your full-resolution original.

### Overriding it

**Click any tile to make it the keeper.** The reason changes to "Chosen manually" and the group's recoverable-space figure updates to match.

### Cloud-only tiles

A file that's still in the cloud shows a placeholder message instead of a thumbnail. Browsing the review pages will never trigger a download, and these files can never be deleted — the tool refuses to remove anything whose contents it hasn't verified.

---

## Approving and cleaning up

Reviewing doesn't move anything. It's a two-step commit:

**Step 1 — Approve.** Click **Approve this group** on any group you're happy with. That adds it to the plan. **Remove from plan** undoes it. Approve as many as you like across as many sessions as you like; approvals persist.

**Step 2 — Review plan.** Go to the **Review plan** page. It shows:

- Exactly how many files would move and how much space that frees
- Every file, with its size and hash
- The result of the safety validator

You'll see one of two banners:

> **Safety validator passed all checks, including the last-copy invariant: every group retains at least one file.**

or a red banner listing precisely what's wrong. **If validation fails, nothing can be moved** — the button doesn't appear. The rules that can block a plan:

| Rule | Meaning |
|---|---|
| `LastCopy` | The plan would remove every member of a group. Always refused. |
| `Unhashed` | A file was never read in full. Run a scan — the Verifying stage fixes this — then rebuild the plan. |
| `Placeholder` | A cloud-only file whose contents were never read. |
| `HashMismatch` | An exact-group deletion where no retained file shares the hash. |
| `KeeperMissing` | The file you're keeping is no longer on disk. |
| `OutsideRoot` | A path outside your configured folders. |

**Step 3 — Confirm.** Click **Move N files to quarantine**, then confirm. Immediately before each individual move, the tool re-checks the file's size and hash. Anything that changed since the scan is skipped and reported rather than moved on a stale assumption.

Where the files go:

```
<your Pictures folder>\.photocleanup-quarantine\2026-07-27_143022\
    1234_photo (1).jpg
    1235_IMG_0042.jpg
    manifest.json
```

The quarantine sits *inside* your synced folder on purpose, so those copies are still backed up by OneDrive while you decide.

---

## History and restoring

Every action is logged: what moved, when, how big it was, and its hash at the moment it moved.

**To undo a single cleanup**, find the row and click **Restore**.

**To undo a bulk cleanup**, use the *Quarantine batches* table: **Restore batch** puts back everything from one cleanup run, and **Restore ALL** puts back everything currently quarantined. A bulk approval can queue tens of thousands of files in one click, so undoing it one row at a time was never a realistic recovery path.

> **If every duplicate count reads zero after a scan**, check the quarantine figure on the Dashboard. Quarantined files are deliberately excluded from duplicate detection, so if a large cleanup was executed there is nothing left to compare. Nothing is lost — restore and rescan.

The file goes back to its exact original path. Restore refuses in two cases, both protective:

- Something else already occupies the original path — restoring would overwrite it
- The quarantined file no longer matches the hash recorded when it was moved

---

## Reclaiming the space

Quarantined files still take up disk space. That's the point: they're recoverable.

Once you're confident — a few weeks is a reasonable wait — delete the dated quarantine folders in File Explorer. Because they're inside your OneDrive folder, they'll also go to OneDrive's recycle bin, which retains deleted items for 30 days (personal) or 93 days (business). Even then, you have a grace period.

---

## Handling cloud-only files

If the dashboard warns about placeholders, pick one of three approaches:

**Leave it alone (default).** `PlaceholderPolicy: "Skip"`. Cloud-only files are listed but never opened or deleted. Nothing downloads. You clean up only what's already on your disk.

**Download first, then scan.** In File Explorer, right-click your Pictures folder → **Always keep on this device**. Let OneDrive finish, then rescan. Everything becomes eligible. This needs enough free disk space for the whole library.

**Let the scanner download, with a budget.** Set `PlaceholderPolicy` to `"Hydrate"` and `MaxHydrationBytes` to a ceiling you're comfortable with. The scan stops hydrating when it hits the budget and tells you so.

---

### Full rescan

**Full rescan** on the Dashboard clears the cached state that makes a scan skip work, then scans:

- perceptual fingerprints, so similarity is recomputed with the current algorithm and settings
- the *missing* flag, so rows an earlier run excluded are reconsidered
- unresolved duplicate groups, which are rebuilt

SHA-256 values are kept deliberately — they describe file content, which hasn't changed, and re-reading every byte of a large library to recompute them would cost hours for nothing. **Quarantine history is never touched**, so nothing you've already cleaned up becomes unrecoverable.

Use it after changing `NearDuplicateThreshold`, after a version upgrade that changes the hash, or when the catalogue looks out of step with what's on disk. You should not need to drop the database — doing that would also discard the audit trail that makes quarantined files restorable.

### If the scan log reports a MISMATCH

Each folder's reconcile step now checks its own arithmetic and logs one line per root:

```
C:\...\Pictures: walked 520,408 file(s) (520,408 distinct paths) -
  1,204 new, 0 changed, 0 no longer present.
  Catalogue now holds 520,408 live row(s) for this folder.
```

Two warnings can follow:

- **repeated paths** — the walk returned the same path more than once, which normally means a directory junction or symbolic link points back inside the folder and the walk is revisiting files. The catalogue is correct; the walk count is inflated.
- **a large "no longer present" count on a folder that hasn't changed** — files are only flagged missing when the walk genuinely did not find them, decided by matching paths rather than by comparing timestamps. A big number here means files really did move or get deleted outside the tool. Run a **Full rescan** to clear the flags and re-evaluate.
- **MISMATCH** — the number of distinct paths walked doesn't equal the number of live rows for that folder. Rows are being lost or wrongly flagged. Open `/_diag/stats` for a per-folder breakdown of live, missing, placeholder and hashed counts.

### Changing which folders you scan

Editing `Roots` does **not** remove the previous folder's files from the catalogue. They stay, they aren't marked missing (nothing rescans them), and they keep counting towards every number on the dashboard — so the totals can look nothing like what the last scan reported.

The dashboard now warns when this happens and lists the folders involved. For a per-folder breakdown of exactly where the rows came from, open **<http://127.0.0.1:5178/_diag/stats>**.

To start clean, drop the database and let it be recreated on next start:

```powershell
sqlcmd -S . -Q "DROP DATABASE PhotoCleanup"
```

That discards quarantine *history* too, so only do it if nothing is currently quarantined.

## Re-scanning

Run a scan whenever you've added photos. It's cheap: files whose size and modification time haven't changed keep their hashes and are skipped.

- **Changed files** have their hashes cleared and are reprocessed.
- **Files that vanished** are flagged as missing, never silently dropped — the row stays as history.
- **Unresolved groups** are rebuilt from scratch. **Groups you already acted on are never touched**; they're the record of a decision you made.

---

## Tuning

Two settings are worth adjusting; the rest have sensible defaults, all documented in [CONFIGURATION.md](CONFIGURATION.md).

**`IoConcurrency`** — how many files are read at once. Use 2–4 for an external drive, spinning disk or network share; 8–16 for internal NVMe. Over-parallelising a mechanical disk makes it *slower*, because the heads thrash.

**`NearDuplicateThreshold`** — how similar two photos must be to group (0–256, default 30). Lower is stricter. If unrelated photos are still being grouped, drop to 20; if obvious duplicates are missed, raise to 40. The video equivalent is `VideoNearDuplicateThreshold`, default 150.

A group carrying a **"hit size cap"** badge is the clearest signal the threshold is too loose for your material — a genuine near-duplicate group is two to five files, not sixty.

---

## Frequently asked

**Can this delete my only copy of a photo?**
No. A plan that would empty a group is rejected in the core library — not just hidden in the UI — and re-checked against the live filesystem immediately before each move. It's covered by explicit tests that assert both files remain on disk after a rejected plan.

**What if I approve something by mistake?**
Use **Remove from plan** before confirming. If you've already confirmed, restore it from History.

**Why is a file listed as a duplicate but not deletable?**
Almost always a cloud-only placeholder. The tool won't delete anything whose contents it hasn't read.

**Why did it keep the newer file?**
In a *similar* group, resolution wins over age — the older file is often a downscaled export. Click any tile to override.

**Do I need ffmpeg?**
Only for near-duplicate video. Exact video duplicates are detected without it.

**Is anything sent anywhere?**
No. Everything runs locally, the database is on your machine, and the web server binds to loopback only.
