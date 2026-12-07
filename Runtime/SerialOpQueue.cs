#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Framedash
{
    // Offline-queue mutations are positional (append at the tail, acknowledge at the head), so
    // they must apply in submission order and never overlap. Waiting callers run the remainder
    // inline so pause and quit never depend on a suspended or starved worker being scheduled.
    // Mirrors the UE5 SDK's FSerialOpQueue.
    internal sealed class SerialOpQueue
    {
        private readonly object _gate = new object();
        private readonly Queue<Action> _ops = new Queue<Action>();
        private readonly Action<Action> _schedule;
        private bool _running;
        private bool _workerScheduled;

        public SerialOpQueue(Action<Action> schedule)
        {
            _schedule = schedule;
        }

        public int PendingCount
        {
            get
            {
                lock (_gate) return _ops.Count + (_running ? 1 : 0);
            }
        }

        public void Submit(Action op)
        {
            lock (_gate) _ops.Enqueue(op);
            EnsureWorker();
        }

        private void EnsureWorker()
        {
            lock (_gate)
            {
                if (_workerScheduled || _ops.Count == 0) return;
                _workerScheduled = true;
            }
            try
            {
                _schedule(DrainOnWorker);
            }
            catch
            {
                lock (_gate) _workerScheduled = false;
            }
        }

        // A budgeted wait never runs an op itself: file I/O cannot be interrupted, so running one
        // inline could overrun the budget. Only the unbudgeted lifecycle drain runs ops inline.
        public bool WaitUntilIdle(int timeoutMs = Timeout.Infinite)
        {
            if (timeoutMs == Timeout.Infinite)
            {
                RunInline(null);
                return true;
            }
            EnsureWorker();
            var elapsed = Stopwatch.StartNew();
            lock (_gate)
            {
                while (_running || _ops.Count > 0)
                {
                    long remaining = timeoutMs - elapsed.ElapsedMilliseconds;
                    if (remaining <= 0) return false;
                    Monitor.Wait(_gate, (int)remaining);
                }
                return true;
            }
        }

        // Runs every queued op, then op, on the caller, waiting for a worker op already started.
        public void RunInline(Action? op)
        {
            while (true)
            {
                Action next;
                lock (_gate)
                {
                    while (_running) Monitor.Wait(_gate);
                    if (_ops.Count == 0 && op == null) return;
                    if (_ops.Count > 0)
                    {
                        next = _ops.Dequeue();
                    }
                    else
                    {
                        next = op!;
                        op = null;
                    }
                    _running = true;
                }
                RunAndRelease(next);
            }
        }

        // For the discarding shutdown, which deletes what the dropped ops would write. Running them
        // here would also raise their log lines inside that shutdown.
        public void CancelPendingAndWait()
        {
            lock (_gate)
            {
                _ops.Clear();
                while (_running) Monitor.Wait(_gate);
            }
        }

        private void DrainOnWorker()
        {
            while (true)
            {
                Action op;
                lock (_gate)
                {
                    // An inline caller owns the remaining ops; it runs them all before returning.
                    if (_running || _ops.Count == 0)
                    {
                        _workerScheduled = false;
                        return;
                    }
                    op = _ops.Dequeue();
                    _running = true;
                }
                RunAndRelease(op);
            }
        }

        private void RunAndRelease(Action op)
        {
            try
            {
                op();
            }
            catch
            {
            }
            finally
            {
                lock (_gate)
                {
                    _running = false;
                    Monitor.PulseAll(_gate);
                }
            }
        }
    }
}
