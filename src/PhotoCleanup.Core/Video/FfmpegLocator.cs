using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PhotoCleanup.Core.Video;

/// <summary>
/// Finds ffmpeg/ffprobe, or reports cleanly that they are absent.
///
/// Video support degrades gracefully by design: without ffmpeg, videos are still enumerated,
/// size-filtered, quick-hashed and SHA-256'd, so EXACT video duplicates are found exactly as
/// before. Only near-duplicate video detection - which needs frame decoding - goes dark.
/// </summary>
public sealed class FfmpegLocator
{
    private readonly Lazy<(string? Ffmpeg, string? Ffprobe)> _paths;

    public FfmpegLocator(string? configuredDirectory = null)
        => _paths = new Lazy<(string?, string?)>(() => Locate(configuredDirectory));

    public string? FfmpegPath => _paths.Value.Ffmpeg;
    public string? FfprobePath => _paths.Value.Ffprobe;
    public bool IsAvailable => FfmpegPath is not null && FfprobePath is not null;

    public string StatusMessage => IsAvailable
        ? $"ffmpeg found at {FfmpegPath}"
        : "ffmpeg/ffprobe not found. Exact video duplicates are still detected; " +
          "near-duplicate video detection is disabled until ffmpeg is on PATH " +
          "(winget install Gyan.FFmpeg) or FfmpegDirectory is set in appsettings.json.";

    private static (string?, string?) Locate(string? configuredDirectory)
    {
        var exe = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ".exe" : "";

        if (!string.IsNullOrWhiteSpace(configuredDirectory))
        {
            var a = Path.Combine(configuredDirectory, "ffmpeg" + exe);
            var b = Path.Combine(configuredDirectory, "ffprobe" + exe);
            if (File.Exists(a) && File.Exists(b)) return (a, b);
        }

        return (FindOnPath("ffmpeg" + exe), FindOnPath("ffprobe" + exe));
    }

    private static string? FindOnPath(string fileName)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim('"'), fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { /* malformed PATH entry */ }
        }
        return null;
    }

    public static async Task<(int ExitCode, byte[] StdOut, string StdErr)> RunAsync(
        string exePath, string arguments, int timeoutMs, CancellationToken ct)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };

        proc.Start();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        using var stdout = new MemoryStream();
        var copyTask = proc.StandardOutput.BaseStream.CopyToAsync(stdout, timeoutCts.Token);
        var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
            await copyTask;
            return (proc.ExitCode, stdout.ToArray(), await errTask);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKill(proc);
            return (-1, [], "Timed out.");
        }
        catch (OperationCanceledException)
        {
            TryKill(proc);
            throw;
        }
    }

    private static void TryKill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { /* already gone */ }
    }
}
