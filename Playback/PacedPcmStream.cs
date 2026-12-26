using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Discord.Audio;

namespace CloudMusicBot.Playback;

/// <summary>
/// Feeds 20 ms raw PCM frames into a Discord direct PCM stream on a Stopwatch-driven
/// clock. Discord.Net's built-in paced stream sleeps with Environment.TickCount and
/// Task.Delay, which on Windows lands on the 15.6 ms timer and sends frames in bursts
/// with audible gaps; the direct stream has no timer at all, so this pump owns the clock.
/// </summary>
internal static class PacedPcmStream
{
    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const int BitsPerSample = 16;

    /// <summary>Bytes in one 20 ms stereo frame: 960 samples * 2 channels * 2 bytes.</summary>
    public const int FrameBytes = SampleRate / 50 * Channels * (BitsPerSample / 8);

    /// <summary>Audio buffered before the first frame goes out, so minor decode hiccups never underrun.</summary>
    private const int PrebufferFrames = 15;

    /// <summary>Silent frames written after the last audio frame so receivers end cleanly.</summary>
    private const int TailSilenceFrames = 5;

    private const double FrameMilliseconds = 20.0;

    /// <summary>Beyond this lag the clock re-anchors instead of trying to catch up.</summary>
    private const double MaxCatchUpLagMilliseconds = 100.0;

    /// <summary>Shortest gap between two frames while catching up; never fire frames back to back.</summary>
    private const double MinCatchUpIntervalMilliseconds = 10.0;

    /// <summary>Wait this close to the target with a busy spin instead of sleeping.</summary>
    private const double SpinThresholdMilliseconds = 2.0;

    private static readonly long FrameTicks = MillisecondsToTicks(FrameMilliseconds);
    private static readonly long MaxCatchUpLagTicks = MillisecondsToTicks(MaxCatchUpLagMilliseconds);
    private static readonly long MinCatchUpIntervalTicks = MillisecondsToTicks(MinCatchUpIntervalMilliseconds);

    /// <summary>
    /// Reads frames from <paramref name="source"/> (ffmpeg's stdout) and writes them to
    /// <paramref name="destination"/> at a steady 20 ms per frame until the source ends.
    /// A short final frame is padded with silence, then a few silent frames are sent.
    /// </summary>
    public static async Task PumpAsync(Stream source, AudioOutStream destination, CancellationToken ct)
    {
        var buffered = new Queue<byte[]>(PrebufferFrames + 1);
        var eof = false;
        var sentAnyFrame = false;

        using var timerResolution = TimerResolutionScope.Enter();
        try
        {
            while (buffered.Count < PrebufferFrames)
            {
                var (frame, endOfStream) = await ReadFrameAsync(source, ct).ConfigureAwait(false);
                if (frame is null)
                {
                    eof = true;
                    break;
                }

                buffered.Enqueue(frame);
                if (endOfStream)
                {
                    eof = true;
                    break;
                }
            }

            var nextTarget = Stopwatch.GetTimestamp();
            while (true)
            {
                byte[] frame;
                if (buffered.Count > 0)
                {
                    frame = buffered.Dequeue();
                }
                else if (!eof)
                {
                    var (next, endOfStream) = await ReadFrameAsync(source, ct).ConfigureAwait(false);
                    if (next is null)
                    {
                        eof = true;
                        break;
                    }

                    frame = next;
                    if (endOfStream)
                    {
                        eof = true;
                    }
                }
                else
                {
                    break;
                }

                try
                {
                    await WaitUntilAsync(nextTarget, ct).ConfigureAwait(false);
                    await destination.WriteAsync(frame, 0, FrameBytes, ct).ConfigureAwait(false);
                    sentAnyFrame = true;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(frame);
                }

                nextTarget = AdvanceSchedule(nextTarget, Stopwatch.GetTimestamp());
            }

            if (!sentAnyFrame)
            {
                return;
            }

            var silence = ArrayPool<byte>.Shared.Rent(FrameBytes);
            try
            {
                Array.Clear(silence, 0, FrameBytes);
                for (var i = 0; i < TailSilenceFrames; i++)
                {
                    await WaitUntilAsync(nextTarget, ct).ConfigureAwait(false);
                    await destination.WriteAsync(silence, 0, FrameBytes, ct).ConfigureAwait(false);
                    nextTarget = AdvanceSchedule(nextTarget, Stopwatch.GetTimestamp());
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(silence);
            }
        }
        finally
        {
            while (buffered.Count > 0)
            {
                ArrayPool<byte>.Shared.Return(buffered.Dequeue());
            }
        }
    }

    /// <summary>
    /// Reads exactly one frame from the pipe. Returns null at end of stream; a short
    /// final frame is zero-padded to <see cref="FrameBytes"/> and reported as EOF.
    /// </summary>
    private static async Task<(byte[]? Frame, bool EndOfStream)> ReadFrameAsync(Stream source, CancellationToken ct)
    {
        var frame = ArrayPool<byte>.Shared.Rent(FrameBytes);
        var filled = 0;
        try
        {
            while (filled < FrameBytes)
            {
                var read = await source.ReadAsync(frame.AsMemory(filled, FrameBytes - filled), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                filled += read;
            }
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(frame);
            throw;
        }

        if (filled == 0)
        {
            ArrayPool<byte>.Shared.Return(frame);
            return (null, true);
        }

        if (filled < FrameBytes)
        {
            // Rented arrays carry stale bytes past what was read.
            Array.Clear(frame, filled, FrameBytes - filled);
            return (frame, true);
        }

        return (frame, false);
    }

    /// <summary>
    /// Sleeps until the absolute Stopwatch timestamp, spinning only the last couple of
    /// milliseconds so wake-up jitter stays well below one frame.
    /// </summary>
    private static async Task WaitUntilAsync(long targetTicks, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var remaining = targetTicks - Stopwatch.GetTimestamp();
            if (remaining <= 0)
            {
                return;
            }

            var remainingMs = remaining * 1000.0 / Stopwatch.Frequency;
            if (remainingMs > SpinThresholdMilliseconds)
            {
                var sleepMs = Math.Max(1, (int)(remainingMs - SpinThresholdMilliseconds));
                await Task.Delay(sleepMs, ct).ConfigureAwait(false);
                continue;
            }

            Thread.SpinWait(32);
        }
    }

    /// <summary>
    /// Picks the target timestamp for the next frame. Normally one 20 ms tick later;
    /// if slightly late, the next interval is shortened (but never below
    /// <see cref="MinCatchUpIntervalMilliseconds"/>) to ease back on schedule; after a
    /// long stall the clock re-anchors instead of sending a burst of missed frames.
    /// </summary>
    private static long AdvanceSchedule(long targetTicks, long nowTicks)
    {
        var scheduledNext = targetTicks + FrameTicks;
        if (nowTicks - scheduledNext > MaxCatchUpLagTicks)
        {
            return nowTicks + FrameTicks;
        }

        var minNext = nowTicks + MinCatchUpIntervalTicks;
        return scheduledNext < minNext ? minNext : scheduledNext;
    }

    private static long MillisecondsToTicks(double milliseconds) =>
        (long)Math.Round(Stopwatch.Frequency * milliseconds / 1000.0);

    /// <summary>
    /// Raises the Windows system timer to 1 ms while at least one pump is running, so
    /// Task.Delay lands close to its deadline, and restores it when the last one ends.
    /// </summary>
    private sealed class TimerResolutionScope : IDisposable
    {
        private static readonly object ActiveLock = new();
        private static int _active;

        private bool _disposed;

        private TimerResolutionScope()
        {
        }

        public static TimerResolutionScope Enter()
        {
            if (OperatingSystem.IsWindows())
            {
                lock (ActiveLock)
                {
                    if (_active++ == 0)
                    {
                        try
                        {
                            TimeBeginPeriod(1);
                        }
                        catch (Exception)
                        {
                            // Timer API unavailable; pacing still works, just less precisely.
                        }
                    }
                }
            }

            return new TimerResolutionScope();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (OperatingSystem.IsWindows())
            {
                lock (ActiveLock)
                {
                    if (--_active == 0)
                    {
                        try
                        {
                            TimeEndPeriod(1);
                        }
                        catch (Exception)
                        {
                            // Timer API unavailable; nothing to restore.
                        }
                    }
                }
            }
        }
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint milliseconds);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint milliseconds);
}
