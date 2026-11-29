using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace MockRtsp;

/// <summary>
/// Measures movement through a whole video in the background: FFmpeg decodes it into small
/// grey pictures, 5 a second, and each is compared with the one before. Small differences
/// (sensor noise, compression) are ignored, so only real changes count. <see cref="SoFar"/> gives
/// what is measured so far, for showing the graph while it grows.
///
/// FFmpeg's software decoding already uses every CPU core, so the only way to make it faster
/// without changing a single picture is to decode on the graphics card. When asked, that is
/// used, but checked: while the graphics card decodes the whole video, the CPU decodes a few
/// short windows of it (the start, the quarters, the end) and the pictures must be the same,
/// byte for byte. If any differs, or the graphics card cannot decode the video, the video is
/// measured again in software, so the result is always what software decoding gives.
/// </summary>
public sealed class MotionScan : IDisposable
{
    public const double SamplesPerSecond = 5;
    private const int Width = 160;
    private const int Height = 90;
    private const int PixelThreshold = 18;              // grey levels a pixel must change by to count

    // The check of graphics card decoding: windows of this many samples...
    private const int CheckSamples = 25;
    // ...each decoded from this many samples before it (seeking lands on a keyframe before, then
    // decodes up to the window, so the window's pictures are those of a full decode).
    private const int CheckLeadIn = 10;
    // Shorter videos are decoded in software (starting the graphics card would not pay off).
    private const double GraphicsCardMinSeconds = 60;

    private readonly CancellationTokenSource _cancel = new();
    // With the graphics card: true once FFmpeg says it uses it, false when it found none (it then
    // decodes in software), null at the first picture when it said neither.
    private readonly TaskCompletionSource<bool?> _graphicsCardFound = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly double _duration;
    private readonly List<byte> _levels = new();      // guarded by itself
    private readonly List<Process> _processes = new(); // guarded by itself
    private int _samples;

    private MotionScan(double durationSeconds)
    {
        _duration = durationSeconds;
    }

    /// <summary>0 to 1.</summary>
    public double Progress => _duration <= 0 ? 0 : Math.Min(1, _samples / (_duration * SamplesPerSecond));

    public bool IsComplete { get; private set; }

    public bool IsCancelled => _cancel.IsCancellationRequested;

    /// <summary>The measured movement, once complete without error.</summary>
    public MotionProfile? Result { get; private set; }

    public string? Error { get; private set; }

    /// <summary>How the video was decoded, for the log (set when complete).</summary>
    public string Decoding { get; private set; } = "software";

    /// <summary>The movement measured so far (any thread), or null before the first sample.</summary>
    public MotionProfile? SoFar
    {
        get
        {
            lock (_levels)
                return _levels.Count == 0 ? null : new MotionProfile(1 / SamplesPerSecond, _levels.ToArray());
        }
    }

    /// <param name="graphicsCard">Decode on the graphics card when it gives the same pictures (checked).</param>
    public static MotionScan Start(string ffmpegPath, string file, VideoInfo source, bool graphicsCard = false)
    {
        var scan = new MotionScan(source.DurationSeconds);
        _ = Task.Run(() => scan.Run(ffmpegPath, file, graphicsCard && source.DurationSeconds >= GraphicsCardMinSeconds));
        return scan;
    }

    private void Run(string ffmpegPath, string file, bool graphicsCard)
    {
        try
        {
            if (graphicsCard && RunOnGraphicsCard(ffmpegPath, file))
                return;
            if (_cancel.IsCancellationRequested)
                return;

            lock (_levels)
                _levels.Clear();
            _samples = 0;
            Finish(Measure(ffmpegPath, file, hardware: false, keep: null));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception or ObjectDisposedException)
        {
            if (!_cancel.IsCancellationRequested)
            {
                Error = ex.Message;
                ErrorReporter.Report(ex, $"Motion scan of {file}");
            }
        }
        finally
        {
            IsComplete = true;
        }
    }

    /// <summary>
    /// Measures on the graphics card and checks it against software. True when that gave the
    /// result (or the scan was cancelled); false to measure again in software (<see cref="Decoding"/> says why).
    /// </summary>
    private bool RunOnGraphicsCard(string ffmpegPath, string file)
    {
        int total = (int)Math.Floor(_duration * SamplesPerSecond);
        var windows = CheckWindows(total);
        var keep = new Dictionary<int, byte[]>();
        foreach (int start in windows)
        {
            for (int i = start; i < start + CheckSamples; i++)
                keep[i] = Array.Empty<byte>();
        }

        var main = Task.Run(() =>
        {
            try
            {
                return Measure(ffmpegPath, file, hardware: true, keep);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception)
            {
                return ex.Message;
            }
        });

        // The software windows run on the CPU while the graphics card decodes. When FFmpeg found
        // no graphics card decoder for the video, it decodes in software, the same as without
        // asking, so nothing needs checking.
        Task.WaitAny(main, _graphicsCardFound.Task);
        bool? found = _graphicsCardFound.Task.IsCompleted ? _graphicsCardFound.Task.Result : null;
        var checks = found == false || (main.IsCompleted && main.Result is not null)
            ? Array.Empty<Task<List<byte[]>?>>()
            : windows.Select(start => Task.Run(() => SoftwareWindow(ffmpegPath, file, start))).ToArray();

        string? error = main.Result;
        Task.WaitAll(checks);
        if (_cancel.IsCancellationRequested)
            return true;

        if (error is not null)
        {
            Decoding = $"software (the graphics card could not decode it: {error})";
            return false;
        }

        if (found == false)
        {
            // Decoded in software all along: the result is what software gives.
            Decoding = "software (FFmpeg found no graphics card decoder for this video)";
            Finish(null);
            return true;
        }

        if (checks.Length == 0)
        {
            // It ended before saying how it decodes (not expected): measure in software to be sure.
            Decoding = "software (FFmpeg did not say whether it used the graphics card)";
            return false;
        }

        for (int w = 0; w < windows.Count; w++)
        {
            var expected = checks[w].Result;
            int start = windows[w];
            bool same = expected is not null && expected.Count == CheckSamples
                && Enumerable.Range(0, CheckSamples).All(j => keep[start + j].AsSpan().SequenceEqual(expected[j]));
            if (!same)
            {
                Decoding = expected is null
                    ? $"software (the check at {start / SamplesPerSecond:0.#} s could not be decoded in software)"
                    : $"software (the graphics card's pictures differed from software at {start / SamplesPerSecond:0.#} s)";
                return false;
            }
        }

        Decoding = $"graphics card (same pictures as software at {windows.Count} checked places)";
        Finish(null);
        return true;
    }

    /// <summary>Where to check: the start, the quarters and the end (sample numbers, no overlaps).</summary>
    private static List<int> CheckWindows(int total)
    {
        int last = Math.Max(0, total - CheckSamples - 2 * (int)SamplesPerSecond);   // clear of the very end
        var starts = new List<int>();
        foreach (double share in new[] { 0, 0.25, 0.5, 0.75, 1 })
        {
            int start = (int)Math.Round(last * share);
            if (starts.Count == 0 || start >= starts[^1] + CheckSamples)
                starts.Add(start);
        }

        return starts;
    }

    /// <summary>The pictures of samples start to start + CheckSamples, decoded in software; null when that failed.</summary>
    private List<byte[]>? SoftwareWindow(string ffmpegPath, string file, int start)
    {
        try
        {
            int lead = Math.Min(CheckLeadIn, start);
            double seek = (start - lead) / SamplesPerSecond;
            var frames = new List<byte[]>();
            var psi = Ffmpeg(ffmpegPath, file, hardware: false, seekSeconds: start > 0 ? seek : null);
            var process = StartProcess(psi, out _);
            try
            {
                var output = process.StandardOutput.BaseStream;
                while (frames.Count < lead + CheckSamples && !_cancel.IsCancellationRequested)
                {
                    var frame = new byte[Width * Height];
                    if (output.ReadAtLeast(frame, frame.Length, throwOnEndOfStream: false) != frame.Length)
                        break;
                    frames.Add(frame);
                }
            }
            finally
            {
                Stop(process);
            }

            return frames.Count == lead + CheckSamples ? frames.GetRange(lead, CheckSamples) : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception or ObjectDisposedException)
        {
            return null;
        }
    }

    private ProcessStartInfo Ffmpeg(string ffmpegPath, string file, bool hardware, double? seekSeconds)
    {
        var inv = CultureInfo.InvariantCulture;
        var psi = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        // With the graphics card: verbose, to see whether FFmpeg uses it (errors are then told by their tag).
        var args = new List<string> { "-hide_banner", "-loglevel", hardware ? "level+verbose" : "error", "-nostdin" };
        if (hardware)
            args.AddRange(new[] { "-hwaccel", "auto" });     // the pictures come back to memory as usual
        if (seekSeconds is { } seek)
            args.AddRange(new[] { "-ss", seek.ToString("0.###", inv) });

        // A window after a seek starts its sample count at the seek point (start_time=0), which is
        // where the full decode's count is at that time.
        string fps = SamplesPerSecond.ToString(inv) + (seekSeconds is null ? string.Empty : ":start_time=0");
        args.AddRange(new[]
        {
            "-i", file, "-map", "0:v:0", "-an", "-sn", "-dn",
            // area scaling averages blocks of pixels, which also smooths away most noise
            "-vf", $"fps={fps},scale={Width}:{Height}:flags=area,format=gray",
            "-f", "rawvideo", "pipe:1"
        });

        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        return psi;
    }

    private Process StartProcess(ProcessStartInfo psi, out Func<string> lastError, bool hardware = false)
    {
        string last = string.Empty;
        lastError = () => last;
        lock (_processes)
        {
            if (_cancel.IsCancellationRequested)
                throw new ObjectDisposedException(nameof(MotionScan));

            var process = Process.Start(psi) ?? throw new InvalidOperationException("FFmpeg did not start.");
            process.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data))
                    return;
                string line = e.Data.Trim();
                if (!hardware)
                {
                    last = line;
                    return;
                }

                if (line.Contains("Using auto hwaccel type", StringComparison.Ordinal))
                    _graphicsCardFound.TrySetResult(true);
                else if (line.Contains("Auto hwaccel disabled", StringComparison.Ordinal))
                    _graphicsCardFound.TrySetResult(false);
                else
                {
                    int tag = Math.Max(line.IndexOf("[error] ", StringComparison.Ordinal), line.IndexOf("[fatal] ", StringComparison.Ordinal));
                    if (tag >= 0)
                        last = line[(tag + "[error] ".Length)..];
                }
            };
            process.BeginErrorReadLine();
            _processes.Add(process);
            return process;
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // Already gone.
        }
    }

    private void Stop(Process process)
    {
        Kill(process);
        lock (_processes)
            _processes.Remove(process);
        process.Dispose();
    }

    /// <summary>
    /// Decodes the whole video into <see cref="_levels"/>, keeping the pictures of the samples in
    /// <paramref name="keep"/>. Null when done, else what went wrong.
    /// </summary>
    private string? Measure(string ffmpegPath, string file, bool hardware, Dictionary<int, byte[]>? keep)
    {
        var process = StartProcess(Ffmpeg(ffmpegPath, file, hardware, seekSeconds: null), out var lastError, hardware);
        try
        {
            var output = process.StandardOutput.BaseStream;
            var previous = new byte[Width * Height];
            var current = new byte[Width * Height];
            int index = 0;

            while (!_cancel.IsCancellationRequested
                   && output.ReadAtLeast(current, current.Length, throwOnEndOfStream: false) == current.Length)
            {
                byte level = index == 0 ? (byte)0 : Level(previous, current);
                lock (_levels)
                    _levels.Add(level);
                if (keep is not null && keep.ContainsKey(index))
                    keep[index] = (byte[])current.Clone();
                if (hardware && index == 0)
                    _graphicsCardFound.TrySetResult(null);
                (previous, current) = (current, previous);
                index++;
                _samples++;
            }

            process.WaitForExit();
            if (_cancel.IsCancellationRequested)
                return null;

            if (index == 0)
                return lastError() is { Length: > 0 } e ? e : "FFmpeg could not read the video.";
            if (hardware && process.ExitCode != 0)
                return lastError() is { Length: > 0 } e2 ? e2 : $"FFmpeg ended with code {process.ExitCode}";
            return null;
        }
        finally
        {
            Stop(process);
        }
    }

    private void Finish(string? error)
    {
        if (_cancel.IsCancellationRequested)
            return;

        lock (_levels)
        {
            if (error is not null)
                Error = error;
            else
                Result = new MotionProfile(1 / SamplesPerSecond, _levels.ToArray());
        }
    }

    /// <summary>Share of pixels that changed by more than the noise threshold, as a level (percent x 10).</summary>
    private static byte Level(byte[] previous, byte[] current)
    {
        int changed = 0;
        for (int i = 0; i < current.Length; i++)
        {
            if (Math.Abs(current[i] - previous[i]) > PixelThreshold)
                changed++;
        }

        double percent = 100.0 * changed / current.Length;
        return (byte)Math.Min(255, Math.Round(percent * 10));
    }

    /// <summary>Stops the scan. Its result is then never set.</summary>
    public void Dispose()
    {
        Process[] running;
        lock (_processes)
        {
            _cancel.Cancel();
            running = _processes.ToArray();
        }

        foreach (var process in running)
            Kill(process);
    }
}
