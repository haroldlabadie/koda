using System.Runtime.InteropServices;
using Koda.Core.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace Koda.Windows.Timing;

/// <summary>
/// Millisecond-accurate waits via Windows high-resolution waitable timers
/// (<c>CREATE_WAITABLE_TIMER_HIGH_RESOLUTION</c>) without altering the global system clock.
/// </summary>
public static class HighResolutionDelay
{
    private const uint CREATE_WAITABLE_TIMER_MANUAL_RESET = 0x00000001;
    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_ACCESS = 0x00100002;
    private const uint INFINITE = 0xFFFFFFFF;
    private const uint WAIT_OBJECT_0 = 0x00000000;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(
        IntPtr lpTimerAttributes, string? lpTimerName, uint dwFlags, uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(
        SafeWaitHandle hTimer, ref long pDueTime, int lPeriod,
        IntPtr pfnCompletionRoutine, IntPtr lpArgToCompletionRoutine,
        [MarshalAs(UnmanagedType.Bool)] bool fResume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeWaitHandle hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForMultipleObjects(
        uint nCount, IntPtr[] lpHandles, [MarshalAs(UnmanagedType.Bool)] bool bWaitAll, uint dwMilliseconds);

    private sealed class TimerWaitHandle : WaitHandle
    {
        public TimerWaitHandle(SafeWaitHandle handle) => SafeWaitHandle = handle;
    }

    internal static SafeWaitHandle? TryCreateTimer()
    {
        var handle = CreateWaitableTimerExW(
            IntPtr.Zero, null,
            CREATE_WAITABLE_TIMER_MANUAL_RESET | CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
            TIMER_ACCESS);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }
        return handle;
    }

    public static void Sleep(int milliseconds)
    {
        if (milliseconds <= 0) return;

        using var timer = TryCreateTimer();
        if (timer == null)
        {
            Thread.Sleep(milliseconds);
            return;
        }

        long dueTime = -milliseconds * 10_000L;
        if (!SetWaitableTimer(timer, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false))
        {
            Thread.Sleep(milliseconds);
            return;
        }

        WaitForSingleObject(timer, INFINITE);
    }

    public static Task DelayAsync(int milliseconds, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled(cancellationToken);
        if (milliseconds <= 0) return Task.CompletedTask;

        var timerHandle = TryCreateTimer();
        if (timerHandle == null) return Task.Delay(milliseconds, cancellationToken);

        long dueTime = -milliseconds * 10_000L;
        if (!SetWaitableTimer(timerHandle, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false))
        {
            timerHandle.Dispose();
            return Task.Delay(milliseconds, cancellationToken);
        }

        var waitHandle = new TimerWaitHandle(timerHandle);
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new object();
        bool cleanedUp = false;
        RegisteredWaitHandle? registeredWait = null;
        CancellationTokenRegistration ctr = default;

        void Cleanup()
        {
            RegisteredWaitHandle? toUnregister;
            CancellationTokenRegistration ctrToDispose;
            lock (gate)
            {
                if (cleanedUp) return;
                cleanedUp = true;
                toUnregister = registeredWait;
                registeredWait = null;
                ctrToDispose = ctr;
                ctr = default;
            }

            ctrToDispose.Dispose();
            toUnregister?.Unregister(null);
            waitHandle.Dispose();
        }

        var rwh = ThreadPool.RegisterWaitForSingleObject(
            waitHandle,
            (_, _) =>
            {
                Cleanup();
                tcs.TrySetResult();
            },
            state: null,
            millisecondsTimeOutInterval: Timeout.Infinite,
            executeOnlyOnce: true);

        bool alreadyCleaned;
        lock (gate)
        {
            alreadyCleaned = cleanedUp;
            if (!alreadyCleaned) registeredWait = rwh;
        }
        if (alreadyCleaned)
        {
            rwh.Unregister(null);
            return tcs.Task;
        }

        if (cancellationToken.CanBeCanceled)
        {
            var reg = cancellationToken.Register(() =>
            {
                Cleanup();
                tcs.TrySetCanceled(cancellationToken);
            });
            lock (gate)
            {
                alreadyCleaned = cleanedUp;
                if (!alreadyCleaned) ctr = reg;
            }
            if (alreadyCleaned) reg.Dispose();
        }

        return tcs.Task;
    }

    public static bool TryRunPeriodicLoop(
        TimeSpan interval,
        Func<bool> onTick,
        CancellationToken cancellationToken,
        string threadName = "Koda-HighRes-Loop",
        Action? onExit = null)
    {
        var timer = TryCreateTimer();
        if (timer == null) return false;

        long periodTicks100Ns = Math.Max(10_000L, interval.Ticks);
        var thread = new Thread(() =>
        {
            using var cancelEvent = new ManualResetEvent(false);
            using var ctr = cancellationToken.Register(() =>
            {
                try { cancelEvent.Set(); } catch (ObjectDisposedException) { }
            });
            using (timer)
            {
                bool timerRef = false;
                bool cancelRef = false;
                var cancelHandle = cancelEvent.SafeWaitHandle;
                try
                {
                    timer.DangerousAddRef(ref timerRef);
                    cancelHandle.DangerousAddRef(ref cancelRef);
                    IntPtr[] handles = [timer.DangerousGetHandle(), cancelHandle.DangerousGetHandle()];

                    while (!cancellationToken.IsCancellationRequested)
                    {
                        long dueTime = -periodTicks100Ns;
                        if (!SetWaitableTimer(timer, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false))
                            break;

                        uint waitResult = WaitForMultipleObjects(2, handles, false, INFINITE);
                        if (waitResult != WAIT_OBJECT_0 || cancellationToken.IsCancellationRequested)
                            break;

                        if (!onTick())
                            break;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    KodaLog.Warn("HighResDelay", $"{threadName} failed: {ex.Message}");
                }
                finally
                {
                    if (cancelRef) cancelHandle.DangerousRelease();
                    if (timerRef) timer.DangerousRelease();
                    try { onExit?.Invoke(); }
                    catch (Exception ex) { KodaLog.Warn("HighResDelay", $"{threadName} onExit failed: {ex.Message}"); }
                }
            }
        })
        {
            Name = threadName,
            IsBackground = true
        };

        thread.Start();
        return true;
    }
}
