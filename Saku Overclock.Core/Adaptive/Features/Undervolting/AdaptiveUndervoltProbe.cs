using System.Runtime.InteropServices;

namespace Saku_Overclock.Core.Adaptive.Features.Undervolting;

/// <summary>
///     Deterministic computation self-test pinned to one logical core.
///     A too weak Curve Optimizer offset breaks arithmetic at boost clocks; the silent form of that failure
///     produces wrong results without any event in the system log. The reference checksum is computed once
///     on the service thread, the pinned thread recomputes it for a short time and compares.
///     No dependencies, runs only while a step is under test, at the lowest thread priority
/// </summary>
public sealed class AdaptiveUndervoltProbe : IDisposable
{
    /// <summary>
    ///     Work of one pass (about 0.3 ms), the loop is short so a marginal core fails often
    /// </summary>
    private const int InnerIterations = 15000;

    private readonly Lock _lock = new();
    private Thread? _thread;
    private long _reference;
    private int _logicalCore;
    private int _durationMs;
    private int _stopRequested;

    /// <summary>
    ///     Passes of the last run
    /// </summary>
    public int Passes { get; private set; }

    /// <summary>
    ///     Passes with a wrong result (0 = the core computes correctly at its current clocks)
    /// </summary>
    public int Mismatches { get; private set; }

    /// <summary>
    ///     -1: the self-test thread itself failed (treated as a problem), 0: not pinned, 1: affinity confirmed
    /// </summary>
    public int Pinned { get; private set; }

    public bool IsRunning => Volatile.Read(ref _thread) != null;

    /// <summary>
    ///     Starts the test. Does nothing when a test is already running
    /// </summary>
    public void Start(int logicalCore, double durationSeconds)
    {
        lock (_lock)
        {
            if (_thread != null)
            {
                return;
            }

            _reference = Checksum(InnerIterations); // Control run on the service thread
            _logicalCore = logicalCore;
            _durationMs = Math.Max(200, (int)(durationSeconds * 1000));
            Passes = 0;
            Mismatches = 0;
            Pinned = 0;
            Volatile.Write(ref _stopRequested, 0);

            var thread = new Thread(Run)
            {
                Name = "SakuUndervoltProbe",
                IsBackground = true,
                Priority = ThreadPriority.Lowest
            };
            Volatile.Write(ref _thread, thread);
            thread.Start();
        }
    }

    /// <summary>
    ///     Asks a running test to finish (it also finishes by itself after its duration)
    /// </summary>
    public void Stop() => Interlocked.Exchange(ref _stopRequested, 1);

    public void Finish()
    {
        var thread = Volatile.Read(ref _thread);
        if (thread == null)
        {
            return;
        }

        if (thread == Thread.CurrentThread)
        {
            Volatile.Write(ref _thread, null);
            return;
        }

        thread.Join(TimeSpan.FromMilliseconds(200));
        Volatile.Write(ref _thread, null);
    }

    private void Run()
    {
        ulong previousMask = 0;
        var affinitySet = false;
        try
        {
            Thread.BeginThreadAffinity();

            // Cores above 63 cannot be described by a mask: the test runs unpinned (it still verifies values)
            if (_logicalCore is >= 0 and < 64)
            {
                var mask = 1UL << _logicalCore;
                previousMask = SetThreadAffinityMask(GetCurrentThread(), mask);
                affinitySet = previousMask != 0;
                Pinned = affinitySet ? 1 : 0;
            }

            var end = Environment.TickCount64 + _durationMs;
            var passes = 0;
            var mismatches = 0;
            do
            {
                if (Checksum(InnerIterations) != _reference)
                {
                    mismatches++;
                }

                passes++;
                if (Volatile.Read(ref _stopRequested) != 0)
                {
                    break;
                }
            } while (Environment.TickCount64 < end);

            lock (_lock)
            {
                Passes = passes;
                Mismatches = mismatches;
            }
        }
        catch
        {
            lock (_lock)
            {
                Mismatches = -1;
            }
        }
        finally
        {
            if (affinitySet)
            {
                SetThreadAffinityMask(GetCurrentThread(), previousMask);
            }

            Thread.EndThreadAffinity();
            Volatile.Write(ref _thread, null);
        }
    }

    /// <summary>
    ///     Integer rotations plus a float accumulation: covers both the integer and the FP units of the core.
    ///     Fully deterministic on x64 (SSE2), so a different result means the hardware computed wrongly
    /// </summary>
    private static long Checksum(int iterations)
    {
        var acc = 0x9E3779B97F4A7C15UL;
        var fp = 1.0;
        for (var i = 1; i <= iterations; i++)
        {
            acc += (ulong)(i * 7919L);
            acc = (acc << 7) | (acc >> 57);
            acc ^= (ulong)(i * 104729L);
            fp = fp * 1.000000181 + Math.Sqrt(i);
        }

        return unchecked((long)(acc ^ (ulong)fp));
    }

    public void Dispose()
    {
        Stop();
        Finish();
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll")]
    private static extern ulong SetThreadAffinityMask(IntPtr hThread, ulong dwThreadAffinityMask);
}
