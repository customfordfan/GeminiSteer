// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace AgOpenWeb.FieldJobScenarios.Tests;

/// <summary>
/// Fork only. The job harness waits <see cref="JobRun.PaceMs"/> after every fix (official #975: one at a time, as a
/// receiver sends them). On Windows a wait is rounded up to the system timer's tick, 15.6 ms unless a process asks
/// for less, so <c>Task.Delay(1)</c> took about 16 ms: at pace 1 every job ran ten times slower than on Linux, and
/// the mini PC's night no longer fitted (2026-11-28: farm 159.5 min, was about 20; the extras ran out of time). Asking
/// Windows for a 1 ms timer (<c>timeBeginPeriod</c>) gives the harness the pace it asks for. It is asked only on
/// Windows 10 2004 and later, where it holds for this process alone (before, it changed the timer of every program
/// on the PC), and given back when the process ends. Elsewhere it does nothing. A refusal is said in each job's
/// steps (<see cref="Refused"/>), so a slow run says why.
/// <para>That was not enough: on the mini PC (4 Dec 2026) the same four jobs took 4 to 5 minutes in the morning and 20
/// to 30 just after 11:00, nothing else changed, the CPU nearly idle: Windows 11 may leave a process's timer request
/// unhonoured while it has nothing on the screen (power throttling), and the harness started by the nightly has no
/// window. So the process also opts out of that throttling, and the pace waits on a high-resolution waitable timer
/// (<see cref="Pace"/>, Windows 10 1803 and later), which wakes on time whatever timer resolution the system is at;
/// where it can't be made, <c>Task.Delay</c> as before. Each job says how long its waits really took on Windows.</para>
/// </summary>
internal static class WindowsTimer
{
    private static readonly object Gate = new();
    private static bool _asked;
    private static string? _refused;

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState { public uint Version, ControlMask, StateMask; }

    private const int ProcessPowerThrottling = 4;          // PROCESS_INFORMATION_CLASS
    private const uint ThrottleExecutionSpeed = 0x1;       // PROCESS_POWER_THROTTLING_EXECUTION_SPEED
    private const uint ThrottleTimerResolution = 0x4;      // PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION
    private const uint HighResolutionTimer = 0x2;          // CREATE_WAITABLE_TIMER_HIGH_RESOLUTION
    private const uint TimerAllAccess = 0x1F0003;          // TIMER_ALL_ACCESS
    private const uint Infinite = 0xFFFFFFFF;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PowerThrottlingState info, uint size);

    // The W function by its own name: no name of another spelling is looked for first.
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, string? name, uint flags, uint access);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(IntPtr timer, ref long dueTime, int period, IntPtr completion, IntPtr arg, bool resume);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    // The timers not in use: a pace wait takes one (or makes one) and gives it back, so there are never more than
    // the waits made at the same time, and none is left behind by a pool thread that retires (one per thread was,
    // a kernel handle open until the process ended: Sourcery on fork #485). Closed when the process ends.
    private static readonly ConcurrentBag<IntPtr> Timers = new();
    private static int _closeAtExit;
    private static volatile bool _noHighResolution;

    /// <summary>The pace's wait between two fixes: on Windows a high-resolution waitable timer on a pool thread (the
    /// caller's thread, maybe the rig's host loop after an await, is never blocked), elsewhere <c>Task.Delay</c>.</summary>
    public static Task Pace(int ms)
    {
        if (ms <= 0 || !OperatingSystem.IsWindows() || _noHighResolution) return Task.Delay(ms);
        OneMillisecond();
        return Task.Run(() => { if (!SleepHighResolution(ms)) Thread.Sleep(ms); });
    }

    private static bool SleepHighResolution(int ms)
    {
        IntPtr timer = IntPtr.Zero;
        bool keep = false;
        try
        {
            if (!Timers.TryTake(out timer))
            {
                timer = CreateWaitableTimerExW(IntPtr.Zero, null, HighResolutionTimer, TimerAllAccess);
                if (timer == IntPtr.Zero) { _noHighResolution = true; return false; } // before Windows 10 1803
                if (Interlocked.Exchange(ref _closeAtExit, 1) == 0)
                    AppDomain.CurrentDomain.ProcessExit += (_, _) => { while (Timers.TryTake(out var t)) CloseHandle(t); };
            }
            long due = -10_000L * ms; // relative, in 100 ns
            if (!SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false)) { _noHighResolution = true; return false; }
            keep = WaitForSingleObject(timer, Infinite) == 0;
            return keep;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            _noHighResolution = true;
            return false;
        }
        finally
        {
            // A timer that waited well is used again; one that failed is closed.
            if (timer != IntPtr.Zero)
            {
                if (keep) Timers.Add(timer);
                else CloseHandle(timer);
            }
        }
    }

    /// <summary>Asks Windows 11 to honour this process's timer and run it at full speed though it shows nothing on
    /// the screen; older Windows do not know the timer bit, so it is asked again without it. A refusal changes
    /// nothing else: the high-resolution timer still keeps the pace.</summary>
    private static void NoPowerThrottling()
    {
        try
        {
            foreach (uint mask in new[] { ThrottleExecutionSpeed | ThrottleTimerResolution, ThrottleExecutionSpeed })
            {
                var state = new PowerThrottlingState { Version = 1, ControlMask = mask, StateMask = 0 };
                if (SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<PowerThrottlingState>()))
                    return;
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
    }

    /// <summary>Why Windows did not give the 1 ms timer; null when it did, or not on Windows.</summary>
    public static string? Refused { get { OneMillisecond(); return _refused; } }

    /// <summary>Asks once for a 1 ms timer on Windows; true when Windows granted it (0 = TIMERR_NOERROR).</summary>
    public static bool OneMillisecond()
    {
        if (!OperatingSystem.IsWindows()) return false;
        lock (Gate)
        {
            if (_asked) return _refused == null;
            _asked = true;
            NoPowerThrottling();
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            {
                _refused = "Windows before 10 2004, where the 1 ms timer would be every program's: not asked";
                return false;
            }
            try
            {
                uint r = timeBeginPeriod(1);
                if (r != 0) { _refused = $"timeBeginPeriod(1) answered {r}"; return false; }
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                _refused = "winmm.dll has no timeBeginPeriod: " + e.GetType().Name;
                return false;
            }
            AppDomain.CurrentDomain.ProcessExit += (_, _) => timeEndPeriod(1);
            return true;
        }
    }
}
