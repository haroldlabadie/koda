using System.Runtime.InteropServices;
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
        int cleanedUp = 0;
        RegisteredWaitHandle? registeredWait = null;
        CancellationTokenRegistration ctr = default;

        void Cleanup()
        {
            if (Interlocked.Exchange(ref cleanedUp, 1) != 0) return;
            ctr.Dispose();
            registeredWait?.Unregister(null);
            waitHandle.Dispose();
        }

        registeredWait = ThreadPool.RegisterWaitForSingleObject(
            waitHandle,
            (_, _) =>
            {
                Cleanup();
                tcs.TrySetResult();
            },
            state: null,
            millisecondsTimeOutInterval: Timeout.Infinite,
            executeOnlyOnce: true);

        if (Volatile.Read(ref cleanedUp) != 0)
        {
            registeredWait.Unregister(null);
            return tcs.Task;
        }

        if (cancellationToken.CanBeCanceled)
        {
            ctr = cancellationToken.Register(() =>
            {
                Cleanup();
                tcs.TrySetCanceled(cancellationToken);
            });
            if (Volatile.Read(ref cleanedUp) != 0) ctr.Dispose();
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
                finally
                {
                    if (cancelRef) cancelHandle.DangerousRelease();
                    if (timerRef) timer.DangerousRelease();
                    onExit?.Invoke();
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
