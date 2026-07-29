# Installation Guide

Everything runs on your own machine. Nothing is uploaded anywhere, and the web interface is bound to loopback only.

---

## 1. Prerequisites

### .NET 10 SDK — required

Check whether you already have it:

```powershell
dotnet --list-sdks
```

You need a line beginning with `10.`. If not, install it:

```powershell
winget install Microsoft.DotNet.SDK.10
```

Or download from <https://dotnet.microsoft.com/download/dotnet/10.0>.

Close and reopen your terminal afterwards so `PATH` refreshes.

### SQL Server — required

You already have **Developer Edition**, which is the best fit: full feature set, no database size cap, free for non-production use.

Confirm the instance name and that you can connect:

```powershell
sqlcmd -S . -Q "SELECT @@VERSION"
```

If `sqlcmd` isn't installed, SQL Server Management Studio or Azure Data Studio will do just as well. Note whatever server name works — usually `.` for a default instance, or `.\SQLEXPRESS` for a named one. You'll need it in step 3.

You do **not** need to create the database yourself. The application creates it and applies its schema on first run.

### ffmpeg — optional, for near-duplicate video

Only needed to detect videos that are re-encodes or downscales of each other. **Exact** video duplicates are found without it.

```powershell
winget install Gyan.FFmpeg
```

Verify (reopen your terminal first):

```powershell
ffmpeg -version
ffprobe -version
```

If you'd rather not put it on `PATH`, unzip it anywhere and set `FfmpegDirectory` in configuration instead — see step 3.

---

## 2. Build

From the folder containing `PhotoCleanup.sln`:

```powershell
dotnet build
```

First build downloads NuGet packages and takes a minute or two. Subsequent builds are quick.

Run the test suite to confirm the safety rules behave:

```powershell
dotnet test
```

You should see **44 passed**. These include an end-to-end run of the quarantine and restore flow against real files. If any fail, stop and investigate before pointing the tool at your library.

---

## 3. Configure

Open `src/PhotoCleanup.Web/appsettings.json`.

### Connection string

```jsonc
"ConnectionStrings": {
  "PhotoCleanup": "Server=.;Database=PhotoCleanup;Trusted_Connection=True;TrustServerCertificate=True;Encrypt=False"
}
```

Replace `Server=.` if your instance is named — for example `Server=.\\SQLEXPRESS` (note the doubled backslash; JSON requires escaping).

### Folders to scan

```jsonc
"PhotoCleanup": {
  "Roots": [ "C:\\Users\\Kevin\\Pictures" ]
}
```

Backslashes must be doubled. You can list several folders.

> **For your first run, point this at a small test folder — not your whole library.** See the [User Guide](USER-GUIDE.md#your-first-run) for a safe rehearsal.

### ffmpeg location — only if not on PATH

```jsonc
"FfmpegDirectory": "C:\\tools\\ffmpeg\\bin"
```

Leave it `null` to search `PATH`.

Every other setting is documented in [CONFIGURATION.md](CONFIGURATION.md) and has a sensible default.

---

## 4. Run

```powershell
dotnet run --project src/PhotoCleanup.Web
```

On first start the application creates the `PhotoCleanup` database and applies its schema. Then open:

**<http://127.0.0.1:5178>**

The server listens on loopback only — it is not reachable from other machines, and there is no login because there is nothing to log in to.

To stop it, press `Ctrl+C` in the terminal.

---

## 5. Before your first real scan: check for OneDrive placeholders

This is the single most important step, and it's easy to skip.

Your Pictures folder is OneDrive-synced. If **Files On-Demand** is on, many files are *placeholders*: they show their full size in Explorer but occupy zero bytes on disk. Opening one silently downloads it.

If a scan read 2 TB of placeholders, it would pull 2 TB over your internet connection, fill your drive, and take days.

**The application protects you from this by default.** It detects placeholders from the directory entry before opening anything, and the dashboard reports how many there are and how much they'd cost. The default `PlaceholderPolicy` is `Skip`: placeholders are catalogued but never read, and can never be deleted.

Look at the dashboard warning after your first scan and decide:

| If you want to… | Do this |
|---|---|
| Only clean up files already on disk | Leave `PlaceholderPolicy` as `Skip`. Nothing downloads. |
| Include cloud-only files | In File Explorer, right-click your Pictures folder → **Always keep on this device**. Wait for OneDrive to finish, then rescan. |
| Let the scanner download as it goes | Set `PlaceholderPolicy` to `"Hydrate"` and set `MaxHydrationBytes` to a budget you're comfortable with, e.g. `21474836480` for 20 GB. |

---

## Troubleshooting

**`Login failed for user` / `A network-related or instance-specific error`**
The server name in the connection string is wrong, or SQL Server isn't running. Check `services.msc` for *SQL Server (MSSQLSERVER)*, and confirm the name that works with `sqlcmd -S <name> -Q "SELECT 1"`.

**`A connection was successfully established… certificate chain`**
Add `TrustServerCertificate=True` to the connection string. It's already in the default.

**Dashboard says ffmpeg not found, but you installed it**
The application reads `PATH` as it was when it started. Close the terminal, open a new one, and run again. If it still doesn't resolve, set `FfmpegDirectory` explicitly.

**Migration fails: "The index ... is dependent on column ..." (SQL error 5074)**

SQL Server won't alter a column that an index depends on — including a dependency that exists only through a filtered index's `WHERE` clause. EF's scaffolder doesn't detect filter-only dependencies, so a generated `AlterColumn` can fail on a schema like this one. The fix is to drop the affected indexes, alter the column, and recreate them; the `PerceptualHash256` migration does exactly that.

Migrations run inside a transaction, so a failure like this rolls back cleanly and leaves the database untouched — just rebuild and run again.

**Build fails with `NU1605` package downgrade errors**
A stale `obj/` folder from an earlier build. Run `dotnet clean`, delete any `bin/` and `obj/` folders, then `dotnet build` again.

**Buttons do nothing at all — no message, no progress, no error**

The page renders and looks completely normal, but nothing responds to clicks. This means the Blazor interactive circuit never started, so the page you're looking at is inert prerendered HTML.

Open **<http://127.0.0.1:5178/_diag/status>** — it reports everything about the app's health without needing JavaScript, including the exact URL to check. Then open **<http://127.0.0.1:5178/_framework/blazor.web.js>**:

- **200 with a large file** → interactivity is fine; the problem is elsewhere (see the next entry).
- **404** → static web assets aren't being served. `blazor.web.js` isn't a file in `wwwroot`; it's contributed by the framework packages, and ASP.NET only wires those up automatically in the *Development* environment. `Program.cs` calls `builder.WebHost.UseStaticWebAssets()` explicitly to make this work in every environment — if you see a 404, you're running a stale build. Stop the app, `dotnet build`, and run again.

After any rebuild, **hard-refresh the browser** (`Ctrl+F5`) so a cached copy of the old page isn't reused.

You can also drive a scan entirely without the UI:

```
http://127.0.0.1:5178/_diag/scan/start
http://127.0.0.1:5178/_diag/scan/progress
```

If those work but the buttons don't, the problem is definitively browser-side, not the scanner.

**"Start scan" appears to do nothing**

Watch the **scan log** panel that appears under the progress bar — it records every step with timestamps and is the fastest way to see what actually happened. In order of likelihood:

1. **Every file is a cloud-only placeholder.** Very common for OneDrive phone-import folders. With the default `PlaceholderPolicy: "Skip"`, those files are catalogued but never read, so the scan legitimately finds no duplicates. The dashboard shows a cloud-only warning and the completion message reports how many were skipped. Fix: right-click the folder in File Explorer → **Always keep on this device**, wait for OneDrive to finish, then rescan.
2. **A configured folder doesn't exist.** Preflight reports this immediately, by name. Remember backslashes must be doubled in JSON.
3. **SQL Server is reachable by Entity Framework but not by the bulk-copy connection.** The scanner opens its own `SqlConnection` for `SqlBulkCopy`, separate from EF — so the app can start, migrate, and render the UI, and *still* be unable to scan. Preflight tests that connection explicitly with a 5-second timeout and reports the exact driver error.
4. **The scan is running normally and the folder is just large.** Enumeration can't know its total in advance, so the bar is deliberately indeterminate (a moving stripe) rather than pinned at 0%. The file counter increments as it goes.

**Scan seems stuck on "Analysing videos"**
Video fingerprinting is the most expensive stage — it decodes five frames per file. Watch the counter rather than the clock. It's resumable: cancel, and the next run continues where it stopped.

**Port 5178 is already in use**
Change the port in `src/PhotoCleanup.Web/Program.cs` (`UseUrls`).

**Some files show read errors**
Usually files locked by another application, or permission-denied paths. They're recorded with the error and skipped — they're never deleted. The dashboard shows the count.
