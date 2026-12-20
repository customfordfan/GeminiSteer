// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Threading;

namespace AgOpenWeb.Models.ImplementSteer;

/// <summary>
/// Dedicated low-priority background thread runner for off-hot-path <see cref="SparseGpSlipModel"/> training.
///
/// <para><b>Thread:</b> Owns a single background <see cref="Thread"/> (<see cref="ThreadPriority.BelowNormal"/>)
/// that executes <c>workAction</c> serially when woken. <see cref="NotifyWorkAvailable"/> is lock-free and
/// zero-allocation so it can be called safely from the GPS/MPC hot path. Lifecycle methods
/// (<see cref="Start"/>, <see cref="Stop"/>, <see cref="Dispose"/>) are serialized by <c>_lifecycleLock</c>.</para>
/// </summary>
public sealed class SparseGpBackgroundWorker : IDisposable
{
    private const int WakePollTimeoutMs = 250;
    private const int DefaultJoinTimeoutMs = 2000;

    private readonly Action _workAction;
    private readonly Action<Exception>? _onError;
    private readonly string _threadName;
    private readonly object _lifecycleLock = new();
    private readonly AutoResetEvent _wakeEvent = new(initialState: false);
    private readonly ManualResetEventSlim _idleEvent = new(initialState: true);

    private Thread? _thread;
    private volatile bool _running;
    private volatile bool _disposed;
    private int _signalPending;
    private long _workVersion;
    private long _completedPasses;
    private int _workerThreadId;

    public SparseGpBackgroundWorker(
        Action workAction,
        Action<Exception>? onError = null,
        string threadName = "SparseGpTrainer")
    {
        _workAction = workAction ?? throw new ArgumentNullException(nameof(workAction));
        _onError = onError;
        _threadName = string.IsNullOrWhiteSpace(threadName) ? "SparseGpTrainer" : threadName;
    }

    public bool IsRunning => _running;
    public int WorkerThreadId => Volatile.Read(ref _workerThreadId);
    public long CompletedPasses => Volatile.Read(ref _completedPasses);

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_disposed || _running)
            {
                return;
            }

            _running = true;
            _signalPending = 0;
            _idleEvent.Set();

            var thread = new Thread(RunLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = _threadName
            };
            _thread = thread;
            thread.Start();
        }
    }

    /// <summary>
    /// Signals the background worker that new training observations are available.
    /// Lock-free and zero heap allocations on the calling thread.
    /// </summary>
    public void NotifyWorkAvailable()
    {
        if (!_running)
        {
            return;
        }

        Interlocked.Increment(ref _workVersion);
        _idleEvent.Reset();
        if (Interlocked.Exchange(ref _signalPending, 1) == 0)
        {
            _wakeEvent.Set();
        }
    }

    /// <summary>
    /// Blocks until the background worker has drained all notified work passes or <paramref name="timeoutMs"/> elapses.
    /// Intended for tests and clean shutdown verification, never for the hot path.
    /// </summary>
    public bool WaitForIdle(int timeoutMs = DefaultJoinTimeoutMs)
    {
        if (!_running)
        {
            return true;
        }

        return _idleEvent.Wait(timeoutMs);
    }

    public void Stop()
    {
        Thread? threadToJoin;
        lock (_lifecycleLock)
        {
            if (!_running && _thread is null)
            {
                return;
            }

            _running = false;
            threadToJoin = _thread;
            _thread = null;

            if (!_disposed)
            {
                _wakeEvent.Set();
            }
        }

        if (threadToJoin is not null && Thread.CurrentThread != threadToJoin)
        {
            threadToJoin.Join(DefaultJoinTimeoutMs);
        }

        if (!_disposed)
        {
            _idleEvent.Set();
        }
    }

    private void RunLoop()
    {
        Volatile.Write(ref _workerThreadId, Environment.CurrentManagedThreadId);

        while (_running)
        {
            _wakeEvent.WaitOne(WakePollTimeoutMs);
            if (!_running)
            {
                break;
            }

            if (Interlocked.Exchange(ref _signalPending, 0) == 0 &&
                _idleEvent.IsSet)
            {
                continue;
            }

            while (_running)
            {
                long versionBefore = Volatile.Read(ref _workVersion);
                try
                {
                    _workAction();
                }
                catch (Exception ex)
                {
                    _onError?.Invoke(ex);
                }

                Interlocked.Increment(ref _completedPasses);

                if (Volatile.Read(ref _workVersion) == versionBefore &&
                    Volatile.Read(ref _signalPending) == 0)
                {
                    _idleEvent.Set();

                    // Double-check after Set() to eliminate missed-wakeup race with NotifyWorkAvailable()
                    if (Volatile.Read(ref _workVersion) != versionBefore ||
                        Volatile.Read(ref _signalPending) != 0)
                    {
                        _idleEvent.Reset();
                        Interlocked.Exchange(ref _signalPending, 0);
                        continue;
                    }
                    break;
                }

                Interlocked.Exchange(ref _signalPending, 0);
            }
        }

        if (!_disposed)
        {
            _idleEvent.Set();
        }
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }

        Stop();
        _wakeEvent.Dispose();
        _idleEvent.Dispose();
    }
}
