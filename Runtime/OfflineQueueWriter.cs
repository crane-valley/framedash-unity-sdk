#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;

namespace Framedash
{
    // FilePersistence rewrites the whole queue file on every mutation, which hitched the main
    // thread after each failed flush. Routine reconciliation runs on a serialized worker; the
    // blocking paths (FlushBlocking, pause, Shutdown) run inline after the earlier work so their
    // result and on-disk order stay what a synchronous call would have produced.
    internal sealed class OfflineQueueWriter
    {
        // Flush stops dequeuing while this many writes are pending, so a stalled worker holds at
        // most this many batches and the rest stay in the bounded ring.
        public const int MaxPendingOperations = 2;

        private readonly IPersistenceProvider _provider;
        private readonly SerialOpQueue _queue;
        private readonly object _unpersistedLock = new object();
        private readonly Queue<TelemetryEvent[]> _unpersisted = new Queue<TelemetryEvent[]>();
        private volatile bool _acknowledgementFailed;

        public OfflineQueueWriter(IPersistenceProvider provider, Action<Action> schedule)
        {
            _provider = provider;
            _queue = new SerialOpQueue(schedule);
        }

        public bool AcknowledgementFailed => _acknowledgementFailed;

        public int PendingOperations => _queue.PendingCount;

        // Positional acks are only valid while the in-memory prefix still mirrors the file head.
        public void StopAcknowledgements()
        {
            _acknowledgementFailed = true;
        }

        // The ring evicts its oldest events first, and the persisted prefix is the oldest.
        public static int RemainingPersistedPrefix(int pendingPrefix, int droppedSinceBaseline)
        {
            if (droppedSinceBaseline <= 0) return pendingPrefix;
            return droppedSinceBaseline >= pendingPrefix ? 0 : pendingPrefix - droppedSinceBaseline;
        }

        public void SubmitReconcile(TelemetryEvent[] events, int persistedCount, int deliveredLeadingCount)
        {
            Plan(events, persistedCount, deliveredLeadingCount, out int ackCount, out TelemetryEvent[]? fresh);
            Submit(ackCount, fresh);
        }

        // Unbudgeted calls run on the caller after earlier work. A budgeted call runs on the worker
        // and is abandoned at the deadline: it still completes there, and a write it could not
        // make is handed back through TakeUnpersisted instead of being dropped.
        public bool Reconcile(TelemetryEvent[] events, int persistedCount, int deliveredLeadingCount,
            int timeoutMs, out TelemetryEvent[]? unpersisted)
        {
            Plan(events, persistedCount, deliveredLeadingCount, out int ackCount, out TelemetryEvent[]? fresh);
            if (timeoutMs == Timeout.Infinite)
            {
                bool ok = false;
                TelemetryEvent[]? retained = null;
                _queue.RunInline(() => ok = Apply(ackCount, fresh, out retained));
                unpersisted = retained;
                return ok;
            }

            var call = new BudgetedCall();
            _queue.Submit(() =>
            {
                bool ok = Apply(ackCount, fresh, out TelemetryEvent[]? retained);
                lock (call)
                {
                    if (!call.Abandoned)
                    {
                        call.Done = true;
                        call.Ok = ok;
                        call.Unpersisted = retained;
                        return;
                    }
                }
                RetainUnpersisted(retained);
            });
            _queue.WaitUntilIdle(timeoutMs);
            lock (call)
            {
                if (call.Done)
                {
                    unpersisted = call.Unpersisted;
                    return call.Ok;
                }
                call.Abandoned = true;
            }
            unpersisted = null;
            return false;
        }

        public bool Append(TelemetryEvent[] events)
        {
            bool ok = false;
            _queue.RunInline(() => ok = _provider.Append(events));
            return ok;
        }

        public bool AppendInline(TelemetryEvent[] events, out int accepted, out int existingCount)
        {
            bool ok = false;
            int acceptedCount = 0;
            int existing = -1;
            _queue.RunInline(() => ok = AppendCounted(events, false, out acceptedCount, out existing));
            accepted = acceptedCount;
            existingCount = _acknowledgementFailed ? -1 : existing;
            return ok;
        }

        public bool TryLoad(out TelemetryEvent[] events)
        {
            bool ok = true;
            TelemetryEvent[] loaded = Array.Empty<TelemetryEvent>();
            _queue.RunInline(() =>
            {
                if (_provider is IQueueFile file) ok = file.TryLoad(out loaded);
                else loaded = _provider.Load();
            });
            events = loaded;
            return ok;
        }

        public TelemetryEvent[]? TakeUnpersisted()
        {
            lock (_unpersistedLock)
            {
                return _unpersisted.Count > 0 ? _unpersisted.Dequeue() : null;
            }
        }

        public List<TelemetryEvent[]> TakeAllUnpersisted()
        {
            lock (_unpersistedLock)
            {
                var all = new List<TelemetryEvent[]>(_unpersisted);
                _unpersisted.Clear();
                return all;
            }
        }

        public void ReturnUnpersisted(TelemetryEvent[] events)
        {
            RetainUnpersisted(events);
        }

        public bool WaitUntilIdle(int timeoutMs = Timeout.Infinite)
        {
            return _queue.WaitUntilIdle(timeoutMs);
        }

        // The discarding shutdown deletes the file next, so writes not yet started are dropped, and a
        // write that was running hands its leftovers back only before the return paths are emptied.
        public int Discard()
        {
            _queue.CancelPendingAndWait();
            if (_provider is FilePersistence file) file.Close();
            int dropped = 0;
            foreach (TelemetryEvent[] events in TakeAllUnpersisted()) dropped += events.Length;
            return dropped;
        }

        private void Submit(int ackCount, TelemetryEvent[]? fresh)
        {
            if (ackCount == 0 && fresh == null) return;
            _queue.Submit(() =>
            {
                Apply(ackCount, fresh, out TelemetryEvent[]? unpersisted);
                RetainUnpersisted(unpersisted);
            });
        }

        private void RetainUnpersisted(TelemetryEvent[]? events)
        {
            if (events == null) return;
            lock (_unpersistedLock) _unpersisted.Enqueue(events);
        }

        private sealed class BudgetedCall
        {
            public bool Done;
            public bool Abandoned;
            public bool Ok;
            public TelemetryEvent[]? Unpersisted;
        }

        // Re-appending an undelivered persisted prefix would duplicate it on the next run.
        private static void Plan(TelemetryEvent[] events, int persistedCount, int deliveredLeadingCount,
            out int ackCount, out TelemetryEvent[]? fresh)
        {
            ackCount = Math.Min(persistedCount, deliveredLeadingCount);
            int persistStart = Math.Max(deliveredLeadingCount, persistedCount);
            fresh = null;
            if (persistStart >= events.Length) return;
            fresh = new TelemetryEvent[events.Length - persistStart];
            Array.Copy(events, persistStart, fresh, 0, fresh.Length);
        }

        private bool AppendCounted(TelemetryEvent[] events, bool wholeOnly, out int accepted, out int existingCount)
        {
            if (_provider is IQueueFile file) return file.Append(events, wholeOnly, out accepted, out existingCount);
            existingCount = -1;
            bool ok = _provider.Append(events);
            accepted = ok ? events.Length : 0;
            return ok;
        }

        // An append extends the in-memory persisted prefix only when the file held exactly that
        // prefix; anything else on disk would sit between them and misalign positional acks.
        public static bool ExtendsPersistedPrefix(bool appended, int existingCount, int persistedPrefix)
        {
            return appended && existingCount >= 0 && existingCount == persistedPrefix;
        }

        public static TelemetryEvent[] Tail(TelemetryEvent[] events, int start)
        {
            if (start <= 0) return events;
            if (start >= events.Length) return Array.Empty<TelemetryEvent>();
            var tail = new TelemetryEvent[events.Length - start];
            Array.Copy(events, start, tail, 0, tail.Length);
            return tail;
        }

        private bool Apply(int ackCount, TelemetryEvent[]? fresh, out TelemetryEvent[]? unpersisted)
        {
            unpersisted = null;
            bool persistenceOk = ackCount == 0 || !_acknowledgementFailed;
            try
            {
                // A later positional ack cannot skip an earlier prefix that failed removal.
                if (ackCount > 0 && persistenceOk && !_provider.DropOldest(ackCount))
                {
                    _acknowledgementFailed = true;
                    persistenceOk = false;
                    SdkLog.Warning("[Framedash] Offline queue acknowledgement failed; positional acknowledgements are paused until reinitialization. Delivered events may replay.");
                }

                if (fresh != null)
                {
                    if (!AppendCounted(fresh, true, out int accepted, out _))
                    {
                        persistenceOk = false;
                        unpersisted = fresh;
                        SdkLog.Warning($"[Framedash] Offline queue write failed; retaining {fresh.Length} event(s) outside the producer ring for retry.");
                    }
                    else if (accepted < fresh.Length)
                    {
                        persistenceOk = false;
                        unpersisted = Tail(fresh, accepted);
                        SdkLog.Warning($"[Framedash] Offline queue full; retaining {unpersisted.Length} event(s) outside the producer ring for retry.");
                    }
                }
                return persistenceOk;
            }
            catch (Exception e)
            {
                if (ackCount > 0) _acknowledgementFailed = true;
                unpersisted = fresh;
                SdkLog.Error($"[Framedash] Offline queue update failed: {e}");
                return false;
            }
        }
    }
}
