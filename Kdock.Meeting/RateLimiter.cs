using System;
using System.Collections.Generic;
using System.Linq;

namespace Kdock
{
    /// <summary>
    /// Sliding window counter per key. Memory is bounded: at most <see cref="BrokerLimits.MaxTrackedKeys"/> keys, each holding
    /// at most "limit" time stamps; idle keys are pruned. The clock is injectable for tests.
    /// </summary>
    public sealed class RateLimiter
    {
        private sealed class Entry
        {
            public readonly Queue<long> Times = new Queue<long>();
            public long Last;
        }

        private readonly Func<DateTime> _clock;
        private readonly long _windowMs;
        private readonly int _limit;
        private readonly int _maxKeys;
        private readonly Dictionary<string, Entry> _map = new Dictionary<string, Entry>();
        private readonly object _gate = new object();
        private int _ops;

        public RateLimiter(Func<DateTime> clock, TimeSpan window, int limit, int maxKeys = BrokerLimits.MaxTrackedKeys)
        {
            _clock = clock;
            _windowMs = (long)window.TotalMilliseconds;
            _limit = limit;
            _maxKeys = maxKeys;
        }

        private long Now() => (long)(_clock() - DateTime.UnixEpoch).TotalMilliseconds;

        public int TrackedKeys
        {
            get { lock (_gate) return _map.Count; }
        }

        /// <summary>True when one more event would be within the limit. Does not record anything.</summary>
        public bool CanAcquire(string key)
        {
            lock (_gate)
            {
                Entry entry;
                if (!_map.TryGetValue(key, out entry))
                    return _limit > 0;
                Trim(entry, Now());
                return entry.Times.Count < _limit;
            }
        }

        public void Record(string key)
        {
            lock (_gate)
            {
                long now = Now();
                RecordLocked(key, now);
            }
        }

        /// <summary>Records and returns true when within the limit; returns false (recording nothing) when over.</summary>
        public bool TryAcquire(string key)
        {
            lock (_gate)
            {
                long now = Now();
                Entry entry;
                if (_map.TryGetValue(key, out entry))
                {
                    Trim(entry, now);
                    if (entry.Times.Count >= _limit)
                    {
                        entry.Last = now;
                        return false;
                    }
                }
                else if (_limit <= 0)
                    return false;
                RecordLocked(key, now);
                return true;
            }
        }

        public void Prune()
        {
            lock (_gate)
                PruneLocked(Now());
        }

        private void RecordLocked(string key, long now)
        {
            Entry entry;
            if (!_map.TryGetValue(key, out entry))
            {
                if (_map.Count >= _maxKeys || ++_ops % 512 == 0)
                    PruneLocked(now);
                if (_map.Count >= _maxKeys)
                {
                    foreach (string old in _map.OrderBy(item => item.Value.Last).Take(Math.Max(1, _maxKeys / 10)).Select(item => item.Key).ToList())
                        _map.Remove(old);
                }
                entry = new Entry();
                _map[key] = entry;
            }
            Trim(entry, now);
            entry.Times.Enqueue(now);
            entry.Last = now;
        }

        private void Trim(Entry entry, long now)
        {
            while (entry.Times.Count > 0 && entry.Times.Peek() <= now - _windowMs)
                entry.Times.Dequeue();
        }

        private void PruneLocked(long now)
        {
            List<string> dead = null;
            foreach (KeyValuePair<string, Entry> item in _map)
            {
                Trim(item.Value, now);
                if (item.Value.Times.Count == 0 && item.Value.Last <= now - _windowMs)
                    (dead ?? (dead = new List<string>())).Add(item.Key);
            }
            if (dead != null)
                foreach (string key in dead)
                    _map.Remove(key);
        }
    }
}
