using System;
using System.Collections;
using System.Threading;
using UnityEngine;

namespace Framedash
{
    public sealed partial class TelemetrySDK : MonoBehaviour
    {
        public void Flush()
        {
            try
            {
                if (Interlocked.CompareExchange(ref _isFlushing, 1, 0) != 0) return;
                if (_initialized) ReclaimUnpersisted();
                if (!_initialized || (_buffer.Count == 0 && _inFlightBatch == null && _retainedBlockingBatch == null)
                    || (_offlineQueueActive && _offlineQueue.PendingOperations >= OfflineQueueWriter.MaxPendingOperations))
                {
                    Interlocked.Exchange(ref _isFlushing, 0);
                    return;
                }
                // Reset _flushRequested AFTER the _isFlushing guard so a
                // background-thread request arriving between the two checks
                // is not silently dropped.
                bool retainedFromBlocking = _inFlightBatch != null || _retainedBlockingBatch != null;
                _flushRequested = false;
                if (!retainedFromBlocking) Interlocked.Exchange(ref _estimatedPayloadBytes, 0);

                AccountForPrefixEvictions();

                // The whole persisted prefix rides in one batch: acks are positional, so a later
                // prefix chunk delivered after an earlier one failed would drop the wrong events.
                TelemetryEvent[] batch = _inFlightBatch ?? _retainedBlockingBatch
                    ?? _buffer.DequeueLeading(FlushChunkPolicy.BudgetBytes(_flushPolicy.MaxPayloadBytes),
                        _pendingPersistedEventsToAck);
                bool drainRemaining = !retainedFromBlocking && _buffer.Count > 0;
                if (ReferenceEquals(batch, _retainedBlockingBatch))
                {
                    _retainedBlockingBatch = null;
                    _inFlightPersistedCount = 0;
                }
                // The leading min(pendingAck, batch) events are already on disk; mark
                // them so the flush can ack (DropOldest) them on success and avoid
                // re-persisting them on failure. They leave the buffer now, so drop them
                // from the pending count (whether the send succeeds or not).
                int persistedCount = retainedFromBlocking
                    ? _inFlightPersistedCount : Math.Min(_pendingPersistedEventsToAck, batch.Length);
                if (!retainedFromBlocking) _pendingPersistedEventsToAck -= persistedCount;
                // Retain the batch + its persisted count so FlushBlocking can reclaim
                // this in-flight send (the blocked main thread cannot advance its coroutine).
                _inFlightBatch = batch;
                _inFlightPersistedCount = persistedCount;
                _inFlightFlush = StartCoroutine(FlushCoroutine(batch, _flushGeneration, persistedCount, retainedFromBlocking, drainRemaining));
            }
            catch (Exception e)
            {
                Interlocked.Exchange(ref _isFlushing, 0);
                SdkLog.Error($"[Framedash] Flush() failed: {e}");
            }
        }

        private IEnumerator FlushCoroutine(TelemetryEvent[] events, int generation, int persistedCount, bool retainInMemory,
            bool drainRemaining)
        {
            var result = new DeliveryResult();
            try
            {
                yield return _transport.SendBatch(events, result);
            }
            finally
            {
                // A re-init (Shutdown then Initialize) makes this flush stale: a newer
                // session now owns the offline queue and the single-flight guard. Skip
                // both the queue accounting and the guard release so the stale flush
                // cannot disturb the new session (matches the Godot FlushAsync guard and
                // UE5, whose transport AliveFlag drops a stale flush's callback).
                if (generation == _flushGeneration)
                {
                    if ((retainInMemory || !_initialized) && !_offlineQueueActive && result.DeliveredLeadingCount < events.Length)
                    {
                        _inFlightBatch = UndeliveredTail(events, result.DeliveredLeadingCount);
                        _inFlightPersistedCount = 0;
                    }
                    else if (_offlineQueueActive && _persistingForPause && persistedCount == 0)
                    {
                        // Pause persists this tail itself, after the ring, so the ring can still
                        // extend a persisted prefix that the file holds exactly.
                        _inFlightBatch = UndeliveredTail(events, result.DeliveredLeadingCount);
                        _inFlightPersistedCount = 0;
                    }
                    else if (_offlineQueueActive && (!_initialized || _persistingForPause))
                    {
                        // Stopped by Shutdown or pause, which hold the lifecycle lock and must not
                        // wait for the worker; their queue is already drained, so this runs inline.
                        ApplyPersistenceResult(events, persistedCount, result.DeliveredLeadingCount,
                            Timeout.Infinite, out _inFlightBatch);
                        _inFlightPersistedCount = 0;
                    }
                    else
                    {
                        if (_offlineQueueActive)
                            _offlineQueue.SubmitReconcile(events, persistedCount, result.DeliveredLeadingCount);
                        _inFlightBatch = null;
                        _inFlightPersistedCount = 0;
                    }
                    // A backlog drains chunk by chunk only while delivery succeeds; after a failure the
                    // normal triggers pace the next attempt instead of chaining retry ladders.
                    bool continueDrain = drainRemaining && result.DeliveredLeadingCount == events.Length;
                    if ((retainInMemory || continueDrain) && _inFlightBatch == null && _initialized
                        && (_buffer.Count > 0 || _retainedBlockingBatch != null))
                        _flushRequested = true;
                    _inFlightFlush = null;
                    Interlocked.Exchange(ref _isFlushing, 0);
                }
            }
        }

        private bool ApplyPersistenceResult(TelemetryEvent[] events, int persistedCount, int deliveredLeadingCount,
            int timeoutMs, out TelemetryEvent[] unpersisted)
        {
            unpersisted = null;
            if (!_offlineQueueActive) return true;
            return _offlineQueue.Reconcile(events, persistedCount, deliveredLeadingCount, timeoutMs, out unpersisted);
        }

        private static int RemainingBudgetMs(System.Diagnostics.Stopwatch elapsed, int budgetMs)
        {
            long remaining = budgetMs - elapsed.ElapsedMilliseconds;
            return remaining > 0 ? (int)remaining : 0;
        }

        // Once the ring has evicted a persisted-prefix event, the remaining prefix no longer lines
        // up with the file head, so positional acks stop for the session. The file keeps every
        // event: the cost is duplicates on the next launch, never loss.
        private void AccountForPrefixEvictions()
        {
            int dropped = _buffer.DroppedCount - _persistedDropBaseline;
            _persistedDropBaseline = _buffer.DroppedCount;
            if (!_offlineQueueActive || _pendingPersistedEventsToAck <= 0 || dropped <= 0) return;
            _pendingPersistedEventsToAck = OfflineQueueWriter.RemainingPersistedPrefix(_pendingPersistedEventsToAck, dropped);
            _offlineQueue.StopAcknowledgements();
            SdkLog.Warning("[Framedash] A buffer overflow evicted restored offline-queue events; acknowledgements stop for this session and the queue keeps the events for the next launch.");
        }

        // A tail whose append failed on the persistence worker is sent as the next envelope, as a
        // failed main-thread append was before.
        private void ReclaimUnpersisted()
        {
            if (!_offlineQueueActive || _inFlightBatch != null) return;
            TelemetryEvent[] retry = _offlineQueue.TakeUnpersisted();
            if (retry == null) return;
            _inFlightBatch = retry;
            _inFlightPersistedCount = 0;
        }

        /// <summary>
        /// Coroutine delivery cannot advance while the main thread is blocked. A bounded
        /// synchronous attempt can run before exit, but HTTP acknowledgement does not prove
        /// durable ingestion and disabled persistence cannot retain memory after process exit.
        /// </summary>
        public bool FlushBlocking(int timeoutMs)
        {
            try
            {
                // Off the main thread: refuse rather than marshal-and-block, which would
                // deadlock against the main loop the blocked caller waits on.
                if (Thread.CurrentThread.ManagedThreadId != _mainThreadId)
                {
                    SdkLog.Warning("[Framedash] FlushBlocking() must be called from the main thread. Ignored.");
                    return false;
                }

                int budgetMs = BlockingFlush.ResolveBudgetMs(timeoutMs);
                if (budgetMs <= 0) return false;

                if (!_initialized) return false;

                // Configuration can change while initialized; this endpoint belongs to
                // the active credential, unlike the pending configured URL.
                if (!EndpointSecurity.IsEndpointTransportSecure(_transport.EndpointUrl)) return false;

#if UNITY_WEBGL
                // WebGL has no sockets and cannot block its single thread; the async path
                // + offline queue remain the only delivery mechanism there.
                SdkLog.Warning("[Framedash] FlushBlocking() is not supported on WebGL; use Flush().");
                return false;
#else
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                System.Collections.Generic.List<TelemetryEvent[]> unpersisted = null;
                if (_offlineQueueActive)
                {
                    // Nothing has changed yet, so a queue that cannot drain in time leaves every
                    // event where it was.
                    if (!_offlineQueue.WaitUntilIdle(budgetMs)) return false;
                    ReclaimUnpersisted();
                    // A true result must cover every envelope the worker handed back, not only
                    // the one an async flush would reclaim next.
                    unpersisted = _offlineQueue.TakeAllUnpersisted();
                }

                // Reclaim any in-flight async flush BEFORE draining the buffer: the blocked
                // main thread cannot pump its coroutine, so its already-dequeued batch must
                // be delivered here or it is stranded. Capture the batch, then bump the
                // flush generation so the coroutine's generation-gated finally (run when
                // StopCoroutine disposes the iterator) neither re-persists the batch nor
                // releases the single-flight guard -- FlushBlocking accounts for the batch
                // itself. Mirrors Shutdown's in-flight handling, but delivers, not persists.
                TelemetryEvent[] inFlight = _inFlightBatch;
                int inFlightPersisted = _inFlightPersistedCount;
                _inFlightBatch = null;
                _flushGeneration++;
                if (_inFlightFlush != null)
                {
                    StopCoroutine(_inFlightFlush);
                    _inFlightFlush = null;
                    // Unity does not guarantee disposing the NESTED SendBatch enumerator of
                    // a stopped coroutine, so its UnityWebRequest using-block may never run;
                    // release it explicitly (no-op when it already completed/disposed).
                    _transport.AbortInFlightRequest();
                }
                // Hold the single-flight guard for the blocking send (defensive: with the
                // main thread blocked, no coroutine flush can start meanwhile anyway).
                Interlocked.Exchange(ref _isFlushing, 1);

                try
                {
                    return DrainBlocking(inFlight, inFlightPersisted, unpersisted, elapsed, budgetMs);
                }
                finally
                {
                    // Release the single-flight guard so the periodic FlushLoop resumes. Do
                    // NOT clear _flushRequested / _estimatedPayloadBytes here: a background
                    // Track() during the block may have enqueued post-snapshot events and set
                    // those signals, and erasing them would delay those events to the next
                    // periodic interval. DrainBlocking resets them BEFORE its dequeue (like
                    // Flush), so only genuinely post-snapshot signals survive.
                    Interlocked.Exchange(ref _isFlushing, 0);
                }
#endif
            }
            catch (Exception e)
            {
                // Never throw out of a public method; release the guard defensively in case
                // the failure happened after it was taken.
                Interlocked.Exchange(ref _isFlushing, 0);
                SdkLog.Error($"[Framedash] FlushBlocking() failed: {e}");
                return false;
            }
        }

#if !UNITY_WEBGL
        // Merging envelopes changes the consumer's hash and can duplicate an uncertain send.
        private bool DrainBlocking(TelemetryEvent[] inFlight, int inFlightPersisted,
            System.Collections.Generic.List<TelemetryEvent[]> unpersisted,
            System.Diagnostics.Stopwatch elapsed, int budgetMs)
        {
            AccountForPrefixEvictions();

            bool producerDeferred = _retainedBlockingBatch != null;
            if (!producerDeferred)
            {
                // Preserve signals from producers admitted after this snapshot.
                _flushRequested = false;
                Interlocked.Exchange(ref _estimatedPayloadBytes, 0);
            }
            // Retrying before another dequeue bounds retained memory to two envelopes.
            TelemetryEvent[] buffered = _retainedBlockingBatch ?? _buffer.DequeueAll();
            _retainedBlockingBatch = null;
            // A live in-flight batch already carried the ENTIRE persisted prefix when the
            // earlier Flush dequeued it, so bufferedPersisted is 0 whenever inFlight is
            // present; the two prefixes are never both non-zero.
            int bufferedPersisted = producerDeferred ? 0 : Math.Min(_pendingPersistedEventsToAck, buffered.Length);
            _pendingPersistedEventsToAck -= bufferedPersisted;

            TelemetryEvent[][] envelopes = BatchPolicy.BuildBlockingEnvelopes(buffered, inFlight, unpersisted);
            if (envelopes.Length == 0) return true;

            var sender = new BlockingHttpSender(_transport.EndpointUrl, _effectiveApiKey, SdkVersion, _transport.BlockingDnsResolver);
            Func<long> clock = () => elapsed.ElapsedMilliseconds;
            BlockingFlush.BlockingPost post = payload =>
            {
                long remaining = budgetMs - elapsed.ElapsedMilliseconds;
                return remaining <= 0 ? 0 : sender.Post(payload, remaining);
            };

            int deliveredBuffered = 0;
            int deliveredInFlight = 0;
            var deliveredUnpersisted = new System.Collections.Generic.Dictionary<TelemetryEvent[], int>();
            // Strict budget contract: a 2xx confirmed at/after the deadline still ACKS its
            // events (delivered counts include them, so they are DropOldest'd / not
            // re-persisted -- never resent, no duplicate), but the flush as a whole reports
            // false because the confirmation missed the budget.
            bool withinBudget = true;
            foreach (TelemetryEvent[] envelope in envelopes)
            {
                // Preserve an async envelope's accepted shape for deduplication; blocking
                // snapshots use deterministic splits to bound serialization work.
                bool isBuffered = ReferenceEquals(envelope, buffered);
                int delivered = BlockingFlush.SendLeading(
                    envelope, _maxPayloadBytes, clock, budgetMs, post,
                    allowChunkBytesSplit: isBuffered, out bool envelopeWithinBudget);
                if (!envelopeWithinBudget) withinBudget = false;
                if (isBuffered) deliveredBuffered = delivered;
                else if (ReferenceEquals(envelope, inFlight)) deliveredInFlight = delivered;
                else deliveredUnpersisted[envelope] = delivered;
            }

            // Reconcile the older prefix before appending: a bounded append can evict the
            // disk head and make a later positional acknowledgement delete the wrong events.
            bool allDelivered = true;
            if (inFlight != null && inFlight.Length > 0)
            {
                if (!ReconcileBlockingDelivery(inFlight, inFlightPersisted, deliveredInFlight,
                        RemainingBudgetMs(elapsed, budgetMs), out _inFlightBatch))
                    allDelivered = false;
                _inFlightPersistedCount = 0;
            }
            if (buffered.Length > 0
                && !ReconcileBlockingEnvelope(buffered, bufferedPersisted, deliveredBuffered,
                    RemainingBudgetMs(elapsed, budgetMs)))
            {
                allDelivered = false;
            }
            if (unpersisted != null)
            {
                foreach (TelemetryEvent[] envelope in unpersisted)
                {
                    deliveredUnpersisted.TryGetValue(envelope, out int delivered);
                    if (ReconcileBlockingDelivery(envelope, 0, delivered, RemainingBudgetMs(elapsed, budgetMs),
                            out TelemetryEvent[] tail))
                        continue;
                    allDelivered = false;
                    if (tail != null && tail.Length > 0) _offlineQueue.ReturnUnpersisted(tail);
                }
            }

            if (producerDeferred && _buffer.Count > 0)
            {
                _flushRequested = true;
                allDelivered = false;
            }
            if (allDelivered && _verboseLogging)
                SdkLog.Info($"[Framedash] FlushBlocking delivered {deliveredInFlight + deliveredBuffered} event(s).");
            // A late-confirmed delivery was still acked above (no resend, no duplicate);
            // the false return only reports that confirmation missed the budget.
            return allDelivered && withinBudget;
        }

        // Merging envelopes would change the consumer's dedup token.
        private bool ReconcileBlockingEnvelope(TelemetryEvent[] events, int persistedCount, int delivered, int timeoutMs)
        {
            return ReconcileBlockingDelivery(events, persistedCount, delivered, timeoutMs, out _retainedBlockingBatch);
        }

        private bool ReconcileBlockingDelivery(TelemetryEvent[] events, int persistedCount, int delivered,
            int timeoutMs, out TelemetryEvent[] retained)
        {
            retained = null;
            if (events == null || events.Length == 0) return true;
            bool persisted = true;
            if (_offlineQueueActive)
            {
                persisted = ApplyPersistenceResult(events, persistedCount, delivered, timeoutMs, out retained);
            }
            else if (delivered < events.Length)
            {
                // Producers can refill the ring while the snapshot is being sent.
                retained = UndeliveredTail(events, delivered);
            }
            if (retained != null) _flushRequested = true;
            return delivered == events.Length && persisted;
        }
#endif

        private static TelemetryEvent[] UndeliveredTail(TelemetryEvent[] events, int delivered)
        {
            if (delivered <= 0) return events;
            if (delivered >= events.Length) return Array.Empty<TelemetryEvent>();
            var tail = new TelemetryEvent[events.Length - delivered];
            Array.Copy(events, delivered, tail, 0, tail.Length);
            return tail;
        }

        public void Shutdown()
        {
            try
            {
                // A worker op's log line can reach a game log handler that calls Track, which
                // takes the lifecycle lock, so the worker is drained before that lock is held.
                if (_initialized && _offlineQueueActive) _offlineQueue.WaitUntilIdle();
                using (SdkLog.Hold())
                lock (_lifecycleGate)
                {
                    if (!_initialized) return;
                    if (_flushCoroutine != null) StopCoroutine(_flushCoroutine);
                    EndPerformanceRun(completed: false);
                    // A normal send's finalizer must retain its tail when stopped during shutdown.
                    _initialized = false;
                    // Stopping a send must not clear its tail before final reconciliation.
                    if (_inFlightFlush != null)
                    {
                        StopCoroutine(_inFlightFlush);
                        _inFlightFlush = null;
                        // Unity may leave yielded transport iterators alive after stopping the owner.
                        _transport.AbortInFlightRequest();
                    }
                    _flushGeneration++;
                    if (_offlineQueueActive)
                    {
                        // Stopped iterators may not finalize; reconcile any remaining owned envelope.
                        if (_inFlightBatch != null)
                            ApplyPersistenceResult(_inFlightBatch, _inFlightPersistedCount, 0, Timeout.Infinite, out _inFlightBatch);
                        _inFlightPersistedCount = 0;
                        if (_retainedBlockingBatch != null)
                            ApplyPersistenceResult(_retainedBlockingBatch, 0, 0, Timeout.Infinite, out _retainedBlockingBatch);
                        for (TelemetryEvent[] retry = _offlineQueue.TakeUnpersisted(); retry != null; retry = _offlineQueue.TakeUnpersisted())
                            ApplyPersistenceResult(retry, 0, 0, Timeout.Infinite, out _);
                        AccountForPrefixEvictions();
                        TelemetryEvent[] remaining = _buffer.DequeueAll();
                        // Skip the leading block already on disk (restored this run and not yet
                        // flushed); appending it would double-persist those events and resend
                        // them twice next run. Only the fresh tail needs persisting.
                        int alreadyPersisted = Math.Min(_pendingPersistedEventsToAck, remaining.Length);
                        int freshCount = remaining.Length - alreadyPersisted;
                        if (freshCount > 0)
                        {
                            var fresh = new TelemetryEvent[freshCount];
                            Array.Copy(remaining, alreadyPersisted, fresh, 0, freshCount);
                            if (_offlineQueue.Append(fresh))
                                SdkLog.Info($"[Framedash] Shutdown: persisted {freshCount} buffered event(s) for next run.");
                            else
                                SdkLog.Warning($"[Framedash] Shutdown: {freshCount} buffered event(s) could not be persisted.");
                        }
                    }
                    else
                    {
                        var envelopes = new System.Collections.Generic.List<TelemetryEvent[]>(3);
                        var buffered = _buffer.DequeueAll();
                        if (buffered.Length > 0) envelopes.Add(buffered);
                        if (_retainedBlockingBatch != null) envelopes.Add(_retainedBlockingBatch);
                        if (_inFlightBatch != null) envelopes.Add(_inFlightBatch);
                        _retainedBlockingBatch = null;
                        if (envelopes.Count > 0)
                        {
                            Interlocked.Exchange(ref _isFlushing, 1);
                            _inFlightBatch = envelopes[0];
                            _inFlightFlush = StartCoroutine(FlushShutdownEnvelopes(envelopes.ToArray(), _flushGeneration));
                        }
                    }
                    _queueFile?.ReleaseWriter();
                    _queueFile = null;
                    SdkLog.Info("[Framedash] SDK shut down.");
                }
            }
            catch (Exception e)
            {
                SdkLog.Error($"[Framedash] Shutdown() failed: {e}");
            }
        }

        private IEnumerator FlushShutdownEnvelopes(TelemetryEvent[][] envelopes, int generation)
        {
            try
            {
                // Capture both envelopes before disabling the SDK; Flush() then rejects further work.
                foreach (TelemetryEvent[] events in envelopes)
                {
                    if (generation != _flushGeneration) yield break;
                    _inFlightBatch = events;
                    yield return _transport.SendBatch(events, new DeliveryResult());
                }
            }
            finally
            {
                if (generation == _flushGeneration)
                {
                    _inFlightFlush = null;
                    _inFlightBatch = null;
                    Interlocked.Exchange(ref _isFlushing, 0);
                }
            }
        }

        private IEnumerator FlushLoop()
        {
            float lastFlushTime = Time.realtimeSinceStartup;
            while (true)
            {
                // Poll each frame up to the flush interval (capped at 1s) and
                // break early when Track() sets _flushRequested.
                // Per-frame bool check is negligible; battery cost comes from network I/O.
                float pollWindow = Mathf.Min(_flushPolicy.FlushIntervalSeconds, 1.0f);
                float waitStart = Time.realtimeSinceStartup;
                while (!_flushRequested && (Time.realtimeSinceStartup - waitStart) < pollWindow)
                {
                    yield return null;
                }
                float elapsed = Time.realtimeSinceStartup - lastFlushTime;
                if (_flushPolicy.ShouldFlush(_flushRequested, elapsed))
                {
                    lastFlushTime = Time.realtimeSinceStartup;
                    Flush();
                }
                // Guarantee at least one yield per outer iteration to prevent
                // tight-spinning when _flushRequested stays set (e.g. a flush
                // is already in progress so Flush() returns without clearing it).
                yield return null;
            }
        }

        private void OnApplicationPause(bool pauseStatus)
        {
            // Wrap so no exception escapes the engine callback (the NEVER-throw hard rule).
            try
            {
                if (!pauseStatus) return;
                if (_initialized && _offlineQueueActive) PersistForPause();
                else Flush();
            }
            catch (Exception e)
            {
                SdkLog.Error($"[Framedash] OnApplicationPause() failed: {e}");
            }
        }

        // A suspended app cannot advance a coroutine send and may be killed in the background,
        // so pause writes every owned event that is not already on disk to the offline queue.
        // The persisted prefix stays at the ring head so its positional acks still line up with
        // the file head. Events the queue refuses stay in memory.
        private void PersistForPause()
        {
            // Drained before the lifecycle lock for the same reason as Shutdown.
            _offlineQueue.WaitUntilIdle();
            using (SdkLog.Hold())
            lock (_lifecycleGate)
            {
                if (!_initialized || !_offlineQueueActive) return;
                if (_inFlightFlush != null)
                {
                    _persistingForPause = true;
                    try
                    {
                        StopCoroutine(_inFlightFlush);
                    }
                    finally
                    {
                        _persistingForPause = false;
                    }
                    _inFlightFlush = null;
                    _transport.AbortInFlightRequest();
                }
                _flushGeneration++;
                Interlocked.Exchange(ref _isFlushing, 0);

                AccountForPrefixEvictions();
                PersistRingForPause();

                var unpersisted = new System.Collections.Generic.List<TelemetryEvent[]>();
                if (_inFlightBatch != null)
                    KeepUnpersisted(ApplyPersistenceResult(_inFlightBatch, _inFlightPersistedCount, 0, Timeout.Infinite, out var tail), tail, unpersisted);
                _inFlightBatch = null;
                _inFlightPersistedCount = 0;
                if (_retainedBlockingBatch != null)
                    KeepUnpersisted(ApplyPersistenceResult(_retainedBlockingBatch, 0, 0, Timeout.Infinite, out var tail), tail, unpersisted);
                _retainedBlockingBatch = null;
                for (TelemetryEvent[] retry = _offlineQueue.TakeUnpersisted(); retry != null; retry = _offlineQueue.TakeUnpersisted())
                    KeepUnpersisted(ApplyPersistenceResult(retry, 0, 0, Timeout.Infinite, out var tail), tail, unpersisted);

                if (unpersisted.Count == 0) return;
                int total = 0;
                foreach (TelemetryEvent[] part in unpersisted) total += part.Length;
                var retained = new TelemetryEvent[total];
                int offset = 0;
                foreach (TelemetryEvent[] part in unpersisted)
                {
                    Array.Copy(part, 0, retained, offset, part.Length);
                    offset += part.Length;
                }
                _inFlightBatch = retained;
                _flushRequested = true;
                SdkLog.Warning($"[Framedash] Pause: {total} event(s) could not be persisted; keeping them in memory.");
            }
        }

        // The ring tail is appended first: when the file then held exactly the in-memory prefix,
        // the appended events extend that prefix and stay in the ring, so the first flush after
        // resume delivers and acknowledges them instead of leaving them on disk until the next
        // launch. Otherwise they leave memory as before, except what the queue refused.
        private void PersistRingForPause()
        {
            TelemetryEvent[] buffered = _buffer.DequeueAll();
            int prefix = Math.Min(_pendingPersistedEventsToAck, buffered.Length);
            for (int i = 0; i < prefix; i++) _buffer.Enqueue(buffered[i]);
            if (prefix == buffered.Length) return;

            TelemetryEvent[] fresh = OfflineQueueWriter.Tail(buffered, prefix);
            bool appended = _offlineQueue.AppendInline(fresh, out int accepted, out int existingCount);
            bool extendsPrefix = OfflineQueueWriter.ExtendsPersistedPrefix(appended, existingCount, prefix);
            int keepFrom = extendsPrefix ? 0 : accepted;
            for (int i = keepFrom; i < fresh.Length; i++) _buffer.Enqueue(fresh[i]);
            if (extendsPrefix) _pendingPersistedEventsToAck = prefix + accepted;
            if (extendsPrefix || keepFrom < fresh.Length) _flushRequested = true;
            if (!appended)
                SdkLog.Warning($"[Framedash] Pause: {fresh.Length} buffered event(s) could not be persisted; keeping them in memory.");
        }

        private static void KeepUnpersisted(bool persisted, TelemetryEvent[] tail,
            System.Collections.Generic.List<TelemetryEvent[]> unpersisted)
        {
            if (!persisted && tail != null && tail.Length > 0) unpersisted.Add(tail);
        }

        private void OnApplicationQuit()
        {
            // Wrap so no exception escapes the engine callback (the NEVER-throw hard rule).
            try
            {
                Shutdown();
            }
            catch (Exception e)
            {
                SdkLog.Error($"[Framedash] OnApplicationQuit() failed: {e}");
            }
        }

#if UNITY_EDITOR
        // Propagate an Inspector edit of _verboseLogging to the live transport. Unity
        // writes a [SerializeField] private field directly (bypassing the VerboseLogging
        // property setter), so without this an in-editor Play Mode toggle would not reach
        // _transport. Editor-only (OnValidate never runs in a build) and no-op before init.
        private void OnValidate()
        {
            if (_transport != null) _transport.VerboseLogging = _verboseLogging;
        }
#endif

        private void OnDestroy()
        {
            // Wrap so no exception escapes the engine callback (the NEVER-throw hard rule).
            try
            {
                if (s_instance == this)
                {
                    Shutdown();
                    s_instance = null;
                }
            }
            catch (Exception e)
            {
                SdkLog.Error($"[Framedash] OnDestroy() failed: {e}");
            }
        }
    }
}
