namespace Framedash
{
    public sealed class EventBuffer
    {
        private readonly TelemetryEvent[] _buffer;
        private readonly object _lock = new object();
        private int _head;
        private int _tail;
        private int _count;
        private int _droppedCount;
        private int _rejectedNewestCount;
        public static readonly int DefaultCapacity = 10000;
        private const int DropLogInterval = 100;

        public int Count
        {
            get { lock (_lock) return _count; }
        }

        /// <summary>
        /// Cumulative number of events dropped because the ring was full (oldest evicted).
        /// Monotonic for the buffer's lifetime; the offline queue uses it to detect when a
        /// burst has evicted restored (persisted) events from the head.
        /// </summary>
        public int DroppedCount
        {
            get { lock (_lock) return _droppedCount; }
        }

        public int Capacity => _buffer.Length;

        public EventBuffer(int capacity)
        {
            if (capacity <= 0)
            {
                SdkLog.Warning($"[Framedash] EventBuffer capacity must be > 0. Using default {DefaultCapacity}.");
                capacity = DefaultCapacity;
            }
            _buffer = new TelemetryEvent[capacity];
        }

        public void Enqueue(TelemetryEvent evt)
        {
            EnqueueInternal(evt, preserveOldestWhenFull: false);
        }

        /// <summary>
        /// False when the incoming event was rejected.
        /// </summary>
        internal bool TryEnqueuePreservingOldest(TelemetryEvent evt)
        {
            return EnqueueInternal(evt, preserveOldestWhenFull: true);
        }

        private bool EnqueueInternal(TelemetryEvent evt, bool preserveOldestWhenFull)
        {
            int rejectedSoFar = 0;
            int droppedSoFar = 0;
            bool accepted = true;
            lock (_lock)
            {
                if (_count == _buffer.Length && preserveOldestWhenFull)
                {
                    _rejectedNewestCount++;
                    if (_rejectedNewestCount % DropLogInterval == 1) rejectedSoFar = _rejectedNewestCount;
                    accepted = false;
                }
                else
                {
                    _buffer[_tail] = evt;
                    _tail = (_tail + 1) % _buffer.Length;

                    if (_count == _buffer.Length)
                    {
                        _head = (_head + 1) % _buffer.Length;
                        _droppedCount++;
                        if (_droppedCount % DropLogInterval == 1) droppedSoFar = _droppedCount;
                    }
                    else
                    {
                        _count++;
                    }
                }
            }

            // Track takes the lifecycle lock before this one, and a game log handler may call Track.
            if (rejectedSoFar > 0)
            {
                SdkLog.Warning(
                    $"[Framedash] Event buffer full - {rejectedSoFar} incoming event(s) rejected to preserve buffered events.");
            }
            if (droppedSoFar > 0)
            {
                SdkLog.Warning($"[Framedash] Event buffer full - {droppedSoFar} event(s) dropped so far.");
            }
            return accepted;
        }

        public TelemetryEvent[] DequeueLeading(long maxEstimatedBytes, int minCount = 0)
        {
            lock (_lock)
            {
                if (_count == 0) return System.Array.Empty<TelemetryEvent>();

                int taken = System.Math.Max(
                    FlushChunkPolicy.LeadingCount(_buffer, _head, _count, maxEstimatedBytes), System.Math.Min(minCount, _count));
                var result = new TelemetryEvent[taken];
                for (int i = 0; i < taken; i++)
                {
                    int idx = (_head + i) % _buffer.Length;
                    result[i] = _buffer[idx];
                    _buffer[idx] = default;
                }

                _head = (_head + taken) % _buffer.Length;
                _count -= taken;

                return result;
            }
        }

        public TelemetryEvent[] DequeueAll()
        {
            lock (_lock)
            {
                if (_count == 0) return System.Array.Empty<TelemetryEvent>();

                var result = new TelemetryEvent[_count];
                for (int i = 0; i < _count; i++)
                {
                    int idx = (_head + i) % _buffer.Length;
                    result[i] = _buffer[idx];
                    _buffer[idx] = default;
                }

                _head = 0;
                _tail = 0;
                _count = 0;

                return result;
            }
        }
    }
}
