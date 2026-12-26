using System.Buffers;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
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

    /// <summary>
    /// PCM buffered before the first frame goes out (4 MiB, ~21.84 s of audio). Sized to
    /// ride out host/VM scheduling stalls: if the send loop is frozen, the schedule falls
    /// behind instead of losing time, and the backlog in this buffer is caught up once
    /// the loop runs again.
    /// </summary>
    private const int PrebufferBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Whole 20 ms frames that fit in <see cref="PrebufferBytes"/>: 1092 frames =
    /// 4,193,280 bytes (~21.84 s). The schedule works in whole frames, so the remaining
    /// partial frame of the 4 MiB budget is not used.
    /// </summary>
    private const int PrebufferFrames = PrebufferBytes / FrameBytes;

    /// <summary>Silent frames written after the last audio frame so receivers end cleanly.</summary>
    private const int TailSilenceFrames = 5;

    private const double FrameMilliseconds = 20.0;

    private static readonly long FrameTicks = MillisecondsToTicks(FrameMilliseconds);

    /// <summary>
    /// Shortest gap between two consecutive frame writes while catching up. Half a frame
    /// caps the catch-up rate at 2x real time, so a stall is recovered without bursting
    /// UDP packets back to back or overrunning the receiver's jitter buffer.
    /// </summary>
    private static readonly long MinCatchUpIntervalTicks = FrameTicks / 2;

    /// <summary>
    /// Extreme fallback only: lag beyond the entire prebuffer (~21.84 s) is more than the
    /// buffer could ever absorb, meaning frames were genuinely unavailable for that long
    /// (EOF or a long-blocked source). Only then does the clock re-anchor to now instead
    /// of trying to replay missed time.
    /// </summary>
    private static readonly long MaxCatchUpLagTicks = FrameTicks * PrebufferFrames;

    /// <summary>Wait this close to the target with a busy spin instead of sleeping.</summary>
    private const double SpinThresholdMilliseconds = 2.0;

    /// <summary>
    /// Final busy-spin window for the high-resolution timer path. High-resolution timers
    /// wake within roughly a millisecond of the deadline; spinning only the last 0.25 ms
    /// absorbs residual wake-up jitter for a small fraction of the old 2 ms spin's CPU.
    /// </summary>
    private const double HighResolutionSpinMilliseconds = 0.25;

    private static readonly long HighResolutionSpinTicks =
        MillisecondsToTicks(HighResolutionSpinMilliseconds);

    /// <summary>
    /// Reads frames from <paramref name="source"/> (ffmpeg's stdout) through a rolling
    /// bounded lookahead buffer of <see cref="PrebufferFrames"/> frames (~4 MiB) and writes
    /// them to <paramref name="destination"/> on an absolute 20 ms per frame grid until the
    /// source ends. Playback starts only once the lookahead is full (or the source ends
    /// first); a background producer keeps refilling it while frames are consumed. If the
    /// loop falls behind, it stays on the original timeline and catches up at up to 2x real
    /// time. A short final frame is padded with silence, then a few silent frames are sent.
    /// </summary>
    public static async Task PumpAsync(Stream source, AudioOutStream destination, CancellationToken ct)
    {
        using var pacer = FramePacer.Create(ct);

        var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(PrebufferFrames)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        var reader = channel.Reader;
        var producerState = new ProducerState();
        var prebufferReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var producerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var producer = ProduceAsync(source, channel.Writer, prebufferReady, producerState, producerCts.Token);

        var sentAnyFrame = false;
        long? lastWriteTicks = null;

        try
        {
            var prebufferFilled = await prebufferReady.Task.WaitAsync(ct).ConfigureAwait(false);
            var startupError = Volatile.Read(ref producerState.Error);
            if (startupError is not null && !prebufferFilled)
            {
                // The source failed while the initial lookahead was still filling, so
                // nothing has been sent yet; surface the read error untouched.
                ExceptionDispatchInfo.Capture(startupError).Throw();
            }

            var nextDueTicks = Stopwatch.GetTimestamp();
            while (true)
            {
                byte[]? frame = null;
                while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
                {
                    if (reader.TryRead(out frame))
                    {
                        break;
                    }
                }

                if (frame is null)
                {
                    break;
                }

                try
                {
                    await pacer.WaitUntilAsync(WaitTargetTicks(nextDueTicks, lastWriteTicks), ct).ConfigureAwait(false);
                    await destination.WriteAsync(frame, 0, FrameBytes, ct).ConfigureAwait(false);
                    sentAnyFrame = true;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(frame);
                }

                lastWriteTicks = Stopwatch.GetTimestamp();
                nextDueTicks = AdvanceSchedule(nextDueTicks, lastWriteTicks.Value);
            }

            var producerError = Volatile.Read(ref producerState.Error);
            if (producerError is not null)
            {
                ExceptionDispatchInfo.Capture(producerError).Throw();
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
                    await pacer.WaitUntilAsync(WaitTargetTicks(nextDueTicks, lastWriteTicks), ct).ConfigureAwait(false);
                    await destination.WriteAsync(silence, 0, FrameBytes, ct).ConfigureAwait(false);
                    lastWriteTicks = Stopwatch.GetTimestamp();
                    nextDueTicks = AdvanceSchedule(nextDueTicks, lastWriteTicks.Value);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(silence);
            }
        }
        finally
        {
            producerCts.Cancel();
            try
            {
                await producer.ConfigureAwait(false);
            }
            catch
            {
                // ProduceAsync records its own faults; nothing to propagate from cleanup.
            }

            while (reader.TryRead(out var leftover))
            {
                ArrayPool<byte>.Shared.Return(leftover);
            }
        }
    }

    /// <summary>Shared slot through which the producer publishes a read failure.</summary>
    private sealed class ProducerState
    {
        public Exception? Error;
    }

    /// <summary>
    /// Reads PCM frames from <paramref name="source"/> and pushes them into the bounded
    /// channel for as long as the stream lasts. When the channel is full the write waits,
    /// applying backpressure to the decoder pipe. A written frame is owned by the channel;
    /// a frame is returned to the pool here only if the write was cancelled or failed.
    /// Sets <paramref name="prebufferReady"/> to true once the initial lookahead is full,
    /// or to false when the producer exits before that (EOF, cancellation, or error).
    /// </summary>
    private static async Task ProduceAsync(
        Stream source,
        ChannelWriter<byte[]> writer,
        TaskCompletionSource<bool> prebufferReady,
        ProducerState state,
        CancellationToken ct)
    {
        Exception? error = null;
        var written = 0;
        try
        {
            while (true)
            {
                var (frame, endOfStream) = await ReadFrameAsync(source, ct).ConfigureAwait(false);
                if (frame is null)
                {
                    break;
                }

                try
                {
                    await writer.WriteAsync(frame, ct).ConfigureAwait(false);
                }
                catch
                {
                    ArrayPool<byte>.Shared.Return(frame);
                    throw;
                }

                if (++written == PrebufferFrames)
                {
                    prebufferReady.TrySetResult(true);
                }

                if (endOfStream)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutdown cancels the producer; cancellation is not a playback fault.
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            if (error is not null)
            {
                Volatile.Write(ref state.Error, error);
            }

            writer.TryComplete();
            prebufferReady.TrySetResult(false);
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
    /// Waits until an absolute Stopwatch timestamp for one pump. On Windows the
    /// high-resolution waitable timer path handles everything beyond a tiny 0.25 ms final
    /// spin. If the timer is unavailable or fails at runtime, this switches to Task.Delay
    /// plus a short spin and raises the winmm timer resolution for the rest of the pump so
    /// Task.Delay does not degrade to the 15.6 ms system tick.
    /// </summary>
    private sealed class FramePacer : IDisposable
    {
        private readonly HighResolutionPacer? _pacer;
        private TimerResolutionScope? _timerResolution;
        private bool _fallback;
        private int _disposed;

        private FramePacer(HighResolutionPacer? pacer)
        {
            _pacer = pacer;
            if (pacer is null)
            {
                _fallback = true;
                _timerResolution = TimerResolutionScope.Enter();
            }
        }

        public static FramePacer Create(CancellationToken ct) =>
            new(HighResolutionPacer.TryCreate(ct));

        public async Task WaitUntilAsync(long targetTicks, CancellationToken ct)
        {
            var pacer = _pacer;
            var fallback = _fallback;
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                var remaining = targetTicks - Stopwatch.GetTimestamp();
                if (remaining <= 0)
                {
                    return;
                }

                var remainingMs = remaining * 1000.0 / Stopwatch.Frequency;
                if (!fallback && pacer is not null && remainingMs > HighResolutionSpinMilliseconds)
                {
                    if (await pacer.WaitAsync(targetTicks, ct).ConfigureAwait(false))
                    {
                        continue;
                    }

                    // Timer backend failed; drop to the Task.Delay + spin path and keep the
                    // 1 ms system timer active until this pump ends.
                    fallback = true;
                    _fallback = true;
                    _timerResolution ??= TimerResolutionScope.Enter();
                    continue;
                }

                if (remainingMs > SpinThresholdMilliseconds)
                {
                    var sleepMs = Math.Max(1, (int)(remainingMs - SpinThresholdMilliseconds));
                    await Task.Delay(sleepMs, ct).ConfigureAwait(false);
                    continue;
                }

                Thread.SpinWait(32);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _pacer?.Dispose();
            _timerResolution?.Dispose();
        }
    }

    /// <summary>
    /// Returns the timestamp the next frame should be written at. On schedule this is the
    /// absolute 20 ms grid slot; when behind, the grid slot is in the past so the floor is
    /// <see cref="MinCatchUpIntervalTicks"/> after the previous write. That pacing lets the
    /// pump run at most 2x real time during catch-up and write the next frame as soon as
    /// the minimum gap has passed, without ever issuing a sub-10 ms burst.
    /// </summary>
    private static long WaitTargetTicks(long dueTicks, long? lastWriteTicks)
    {
        if (lastWriteTicks is not { } lastWrite)
        {
            return dueTicks;
        }

        var minNext = lastWrite + MinCatchUpIntervalTicks;
        return dueTicks < minNext ? minNext : dueTicks;
    }

    /// <summary>
    /// Advances the absolute 20 ms timeline by one frame. When the pump is behind, the next
    /// due time deliberately stays in the past on the original timeline so
    /// <see cref="WaitTargetTicks"/> can drain the backlog from the prebuffer without
    /// dropping time or letting playback drift slower. The clock re-anchors to now + one
    /// frame only when the lag exceeds the entire prebuffer (~21.84 s), i.e. frames were
    /// genuinely unavailable for that long (EOF or a blocked source) and there is no
    /// buffered audio left to replay.
    /// </summary>
    private static long AdvanceSchedule(long dueTicks, long nowTicks)
    {
        var scheduledNext = dueTicks + FrameTicks;
        if (nowTicks - scheduledNext > MaxCatchUpLagTicks)
        {
            return nowTicks + FrameTicks;
        }

        return scheduledNext;
    }

    private static long MillisecondsToTicks(double milliseconds) =>
        (long)Math.Round(Stopwatch.Frequency * milliseconds / 1000.0);

    /// <summary>
    /// Drives one pump's frame waits from a Windows high-resolution waitable timer
    /// (CREATE_WAITABLE_TIMER_HIGH_RESOLUTION). A dedicated background thread blocks on
    /// the timer and wakes the async pump through a TaskCompletionSource, so no thread
    /// pool thread is blocked and the pacer thread uses almost no CPU while waiting.
    /// <see cref="TryCreate"/> returns null when the platform or timer creation does not
    /// support this, and the pump falls back to Task.Delay plus a short spin.
    /// </summary>
    private sealed class HighResolutionPacer : IDisposable
    {
        private const uint CreateWaitableTimerHighResolution = 0x00000002;
        private const uint TimerAllAccess = 0x001F0003;
        private const uint Infinite = 0xFFFFFFFF;
        private const uint WaitObject0 = 0;
        private const uint WaitFailed = 0xFFFFFFFF;

        private readonly IntPtr _timer;
        private readonly IntPtr _commandsHandle;
        private readonly IntPtr _stopHandle;
        private readonly AutoResetEvent _commands = new(false);
        private readonly AutoResetEvent _stopSignal = new(false);
        private readonly CancellationToken _ct;
        private readonly CancellationTokenRegistration _ctRegistration;
        private readonly Thread _thread;
        private readonly object _lock = new();

        private long _pendingTarget;
        private TaskCompletionSource<bool>? _pendingTcs;
        private bool _hasPending;
        private int _disposed;
        private bool _cancelled;
        private bool _timerBroken;

        private HighResolutionPacer(IntPtr timer, CancellationToken ct)
        {
            _timer = timer;
            _ct = ct;
            _commandsHandle = _commands.SafeWaitHandle.DangerousGetHandle();
            _stopHandle = _stopSignal.SafeWaitHandle.DangerousGetHandle();
            _ctRegistration = ct.UnsafeRegister(
                static state => ((HighResolutionPacer)state!).OnCancelled(),
                this);
            _thread = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = "CloudMusicBot PCM pacer",
            };

            try
            {
                _thread.Start();
            }
            catch
            {
                _ctRegistration.Dispose();
                _commands.Dispose();
                _stopSignal.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Creates a pacer with its own timer handle, wake events, and background thread.
        /// Returns null on non-Windows platforms or when the OS rejects the high-resolution
        /// timer, letting the caller use the Task.Delay fallback.
        /// </summary>
        public static HighResolutionPacer? TryCreate(CancellationToken ct)
        {
            if (!OperatingSystem.IsWindows())
            {
                return null;
            }

            IntPtr timer;
            try
            {
                timer = CreateWaitableTimerExW(
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CreateWaitableTimerHighResolution,
                    TimerAllAccess);
            }
            catch (Exception)
            {
                // kernel32 unavailable: use the Task.Delay fallback.
                return null;
            }

            if (timer == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                return new HighResolutionPacer(timer, ct);
            }
            catch (Exception)
            {
                CloseHandle(timer);
                return null;
            }
        }

        /// <summary>
        /// Asynchronous wait until <paramref name="targetTicks"/>. Returns true once the
        /// target has been reached (leaving at most the tiny final spin window). Returns
        /// false if the timer backend failed, in which case the caller should fall back to
        /// Task.Delay + spin for the remainder. Throws OperationCanceledException through
        /// the returned task when <paramref name="ct"/> is cancelled.
        /// </summary>
        public Task<bool> WaitAsync(long targetTicks, CancellationToken ct)
        {
            TaskCompletionSource<bool> tcs;
            lock (_lock)
            {
                if (Volatile.Read(ref _disposed) != 0 || _cancelled)
                {
                    ct.ThrowIfCancellationRequested();
                    return Task.FromResult(false);
                }

                if (_timerBroken)
                {
                    return Task.FromResult(false);
                }

                tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingTarget = targetTicks;
                _pendingTcs = tcs;
                _hasPending = true;
            }

            _commands.Set();
            return tcs.Task;
        }

        private void WorkerLoop()
        {
            var allHandles = new[] { _timer, _commandsHandle, _stopHandle };
            var idleHandles = new[] { _commandsHandle, _stopHandle };

            try
            {
                while (true)
                {
                    if (!TryTakePending(out var targetTicks, out var tcs))
                    {
                        var idleWait = WaitForMultipleObjects(2, idleHandles, false, Infinite);
                        if (idleWait == WaitObject0 + 1 || idleWait == WaitFailed)
                        {
                            return;
                        }

                        // Command (or unexpected timeout): re-check pending state.
                        continue;
                    }

                    var remaining = targetTicks - Stopwatch.GetTimestamp();
                    if (remaining <= HighResolutionSpinTicks)
                    {
                        CompletePending(tcs);
                        continue;
                    }

                    var dueTime = ToRelativeDueTime100Ns(remaining);
                    if (!SetWaitableTimer(_timer, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false))
                    {
                        FailPending(tcs);
                        return;
                    }

                    var wait = WaitForMultipleObjects(3, allHandles, false, Infinite);
                    if (wait == WaitObject0)
                    {
                        // Timer fired; re-check the target to absorb early wake-ups.
                        continue;
                    }

                    if (wait == WaitObject0 + 1)
                    {
                        // Command or spurious wake-up: re-read the pending request.
                        continue;
                    }

                    // Stop signal or wait failure.
                    return;
                }
            }
            catch (Exception)
            {
                // Never let an exception escape a dedicated raw thread and tear down the process.
            }
            finally
            {
                lock (_lock)
                {
                    // Any unexpected exit disables the timer backend so later waits fall back.
                    _timerBroken = true;
                }

                ResolvePendingOnExit();
            }
        }

        private bool TryTakePending(out long targetTicks, out TaskCompletionSource<bool> tcs)
        {
            lock (_lock)
            {
                if (_hasPending && _pendingTcs is { } pending)
                {
                    targetTicks = _pendingTarget;
                    tcs = pending;
                    return true;
                }
            }

            targetTicks = 0;
            tcs = null!;
            return false;
        }

        private void CompletePending(TaskCompletionSource<bool> tcs)
        {
            lock (_lock)
            {
                if (!ReferenceEquals(_pendingTcs, tcs))
                {
                    return;
                }

                _pendingTcs = null;
                _hasPending = false;
            }

            tcs.TrySetResult(true);
        }

        private void FailPending(TaskCompletionSource<bool> tcs)
        {
            lock (_lock)
            {
                _timerBroken = true;
                if (ReferenceEquals(_pendingTcs, tcs))
                {
                    _pendingTcs = null;
                    _hasPending = false;
                }
            }

            tcs.TrySetResult(false);
        }

        private void ResolvePendingOnExit()
        {
            TaskCompletionSource<bool>? tcs;
            lock (_lock)
            {
                tcs = _pendingTcs;
                _pendingTcs = null;
                _hasPending = false;
            }

            if (tcs is null)
            {
                return;
            }

            if (_ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(_ct);
            }
            else
            {
                tcs.TrySetResult(false);
            }
        }

        private void OnCancelled()
        {
            TaskCompletionSource<bool>? tcs;
            lock (_lock)
            {
                _cancelled = true;
                tcs = _pendingTcs;
                _pendingTcs = null;
                _hasPending = false;
            }

            _stopSignal.Set();
            tcs?.TrySetCanceled(_ct);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _ctRegistration.Dispose();
            _stopSignal.Set();

            TaskCompletionSource<bool>? tcs;
            lock (_lock)
            {
                tcs = _pendingTcs;
                _pendingTcs = null;
                _hasPending = false;
            }

            if (tcs is not null)
            {
                if (_ct.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(_ct);
                }
                else
                {
                    tcs.TrySetResult(false);
                }
            }

            if (Thread.CurrentThread != _thread)
            {
                _thread.Join();
            }

            CloseHandle(_timer);
            _commands.Dispose();
            _stopSignal.Dispose();
        }

        /// <summary>
        /// Converts a remaining Stopwatch duration to a negative 100 ns relative due time
        /// for SetWaitableTimer. Rounds up so the timer never fires before the target.
        /// </summary>
        private static long ToRelativeDueTime100Ns(long remainingTicks)
        {
            var hundredNs = remainingTicks * (double)TimeSpan.TicksPerSecond / Stopwatch.Frequency;
            var roundedUp = (long)Math.Ceiling(hundredNs);
            return roundedUp <= 0 ? -1 : -roundedUp;
        }
    }

    /// <summary>
    /// Raises the Windows system timer to 1 ms while at least one pump is running, so
    /// Task.Delay lands close to its deadline, and restores it when the last one ends.
    /// </summary>
    private sealed class TimerResolutionScope : IDisposable
    {
        private static readonly object ActiveLock = new();
        private static int _active;

        private int _disposed;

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
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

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

    [DllImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW", SetLastError = true)]
    private static extern IntPtr CreateWaitableTimerExW(
        IntPtr lpTimerAttributes,
        IntPtr lpTimerName,
        uint dwFlags,
        uint dwDesiredAccess);

    [DllImport("kernel32.dll", EntryPoint = "SetWaitableTimer", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(
        IntPtr hTimer,
        ref long lpDueTime,
        int lPeriod,
        IntPtr pfnCompletionRoutine,
        IntPtr lpArgToCompletionRoutine,
        [MarshalAs(UnmanagedType.Bool)] bool fResume);

    [DllImport("kernel32.dll", EntryPoint = "WaitForMultipleObjects", SetLastError = true)]
    private static extern uint WaitForMultipleObjects(
        uint nCount,
        [In] IntPtr[] lpHandles,
        [MarshalAs(UnmanagedType.Bool)] bool bWaitAll,
        uint dwMilliseconds);

    [DllImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
