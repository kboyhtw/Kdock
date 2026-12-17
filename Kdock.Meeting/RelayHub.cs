using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Kdock
{
    /// <summary>
    /// The join tokens the server issued and the relays behind them. A token is 32 random bytes in hex, belongs to one call, takes
    /// two sockets at most and is removed when it is unused after 60 seconds.
    ///
    /// Limits (so strangers cannot block calls to somebody):
    ///  - An unanswered token only counts against its CALLER (at most 20 open tokens per caller) and against the caller-target pair
    ///    (at most 3), never against the target.
    ///  - Only PAIRED relays (both sockets joined) count for both sides: at most 20 per ID. This is checked again at the moment the
    ///    second socket joins.
    /// </summary>
    public sealed class RelayHub
    {
        public sealed class Slot
        {
            internal string Token;
            internal string Caller;
            internal string Target;
            internal DateTime IssuedUtc;
            internal WebSocket First;
            internal bool Paired;
            internal bool Released;
            internal readonly TaskCompletionSource<bool> Done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly object _gate = new object();
        private readonly Func<DateTime> _clock;
        private readonly Dictionary<string, Slot> _tokens = new Dictionary<string, Slot>();
        private readonly Dictionary<string, int> _paired = new Dictionary<string, int>();
        private readonly Dictionary<string, int> _pendingByCaller = new Dictionary<string, int>();
        private readonly Dictionary<string, int> _pendingByPair = new Dictionary<string, int>();

        public RelayHub(Func<DateTime> clock)
        {
            _clock = clock;
        }

        /// <summary>Tokens waiting for sockets.</summary>
        public int PendingTokens
        {
            get { lock (_gate) return _tokens.Count; }
        }

        /// <summary>Paired (running) relays this ID is part of.</summary>
        public int LiveFor(string id)
        {
            lock (_gate)
                return Get(_paired, id);
        }

        /// <summary>Open unanswered tokens this ID has issued as a caller.</summary>
        public int PendingFor(string caller)
        {
            lock (_gate)
                return Get(_pendingByCaller, caller);
        }

        private static int Get(Dictionary<string, int> map, string key)
        {
            int n;
            return map.TryGetValue(key, out n) ? n : 0;
        }

        private static void Add(Dictionary<string, int> map, string key, int delta)
        {
            int n = Get(map, key) + delta;
            if (n <= 0) map.Remove(key);
            else map[key] = n;
        }

        private static string PairKey(string caller, string target) => caller + ">" + target;

        public static bool LooksLikeToken(string token)
        {
            if (token == null || token.Length != BrokerLimits.TokenBytes * 2)
                return false;
            foreach (char c in token)
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                    return false;
            return true;
        }

        /// <summary>Creates a token, or returns null when the caller has too many open tokens, the pair has 3, or either side has 20 running relays.</summary>
        public string TryIssue(string caller, string target)
        {
            lock (_gate)
            {
                if (Get(_pendingByCaller, caller) >= BrokerLimits.MaxRelaysPerId
                    || Get(_pendingByPair, PairKey(caller, target)) >= BrokerLimits.MaxPendingPerPair
                    || Get(_paired, caller) >= BrokerLimits.MaxRelaysPerId
                    || Get(_paired, target) >= BrokerLimits.MaxRelaysPerId)
                    return null;
                string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(BrokerLimits.TokenBytes)).ToLowerInvariant();
                Slot slot = new Slot { Token = token, Caller = caller, Target = target, IssuedUtc = _clock() };
                _tokens[token] = slot;
                Add(_pendingByCaller, caller, 1);
                Add(_pendingByPair, PairKey(caller, target), 1);
                return token;
            }
        }

        /// <summary>Forgets a token whose ring could not be delivered.</summary>
        public void Cancel(string token)
        {
            lock (_gate)
            {
                Slot slot;
                if (_tokens.TryGetValue(token, out slot))
                {
                    _tokens.Remove(token);
                    ReleaseLocked(slot);
                }
            }
        }

        /// <summary>True when the token exists and is still joinable (checked before a socket is accepted, so unknown tokens get 404).</summary>
        public bool CanJoin(string token)
        {
            if (!LooksLikeToken(token))
                return false;
            lock (_gate)
            {
                Slot slot;
                return _tokens.TryGetValue(token, out slot) && !Expired(slot);
            }
        }

        /// <summary>
        /// Attaches an accepted socket. Returns the slot; for the second socket <paramref name="other"/> is the first one.
        /// Returns null when the token vanished, already has two sockets, or either side already has 20 running relays.
        /// </summary>
        public Slot Attach(string token, WebSocket socket, out WebSocket other)
        {
            other = null;
            if (!LooksLikeToken(token))
                return null;
            Slot refused = null;
            lock (_gate)
            {
                Slot slot;
                if (!_tokens.TryGetValue(token, out slot) || Expired(slot))
                    return null;
                if (slot.First == null)
                {
                    slot.First = socket;
                    return slot;
                }
                _tokens.Remove(token); // two sockets: the token is used up
                if (Get(_paired, slot.Caller) >= BrokerLimits.MaxRelaysPerId || Get(_paired, slot.Target) >= BrokerLimits.MaxRelaysPerId)
                {
                    ReleaseLocked(slot);
                    refused = slot;
                }
                else
                {
                    // pending -> paired
                    Add(_pendingByCaller, slot.Caller, -1);
                    Add(_pendingByPair, PairKey(slot.Caller, slot.Target), -1);
                    slot.Paired = true;
                    Add(_paired, slot.Caller, 1);
                    Add(_paired, slot.Target, 1);
                    other = slot.First;
                    return slot;
                }
            }
            try { if (refused.First != null) refused.First.Abort(); } catch { }
            refused.Done.TrySetResult(false);
            return null;
        }

        /// <summary>Called when a relay ended (or its first socket gave up). Frees the counters once.</summary>
        public void Finish(Slot slot)
        {
            lock (_gate)
            {
                if (!slot.Paired)
                    _tokens.Remove(slot.Token);
                ReleaseLocked(slot);
            }
            slot.Done.TrySetResult(true);
        }

        private void ReleaseLocked(Slot slot)
        {
            if (slot.Released)
                return;
            slot.Released = true;
            if (slot.Paired)
            {
                Add(_paired, slot.Caller, -1);
                Add(_paired, slot.Target, -1);
            }
            else
            {
                Add(_pendingByCaller, slot.Caller, -1);
                Add(_pendingByPair, PairKey(slot.Caller, slot.Target), -1);
            }
        }

        private bool Expired(Slot slot) => !slot.Paired && (_clock() - slot.IssuedUtc).TotalSeconds >= BrokerLimits.JoinTokenSeconds;

        /// <summary>Removes tokens unused after 60 seconds and closes the socket that was waiting.</summary>
        public void Sweep()
        {
            List<Slot> dead = null;
            lock (_gate)
            {
                foreach (Slot slot in _tokens.Values)
                    if (Expired(slot))
                        (dead ?? (dead = new List<Slot>())).Add(slot);
                if (dead != null)
                    foreach (Slot slot in dead)
                    {
                        _tokens.Remove(slot.Token);
                        ReleaseLocked(slot);
                    }
            }
            if (dead == null)
                return;
            foreach (Slot slot in dead)
            {
                try { if (slot.First != null) slot.First.Abort(); } catch { }
                slot.Done.TrySetResult(false);
            }
        }

        /// <summary>
        /// <summary>
        /// Copies both directions at full speed. Each direction has one fixed buffer, so memory per relay is bounded and a slow side
        /// slows the sender down (no unbounded queues). Message type and fragment boundaries are passed through as they come.
        /// </summary>
        public static async Task Pump(WebSocket left, WebSocket right)
        {
            Task forward = Copy(left, right);
            Task backward = Copy(right, left);
            await Task.WhenAny(forward, backward).ConfigureAwait(false);
            try
            {
                await Task.WhenAny(Task.WhenAll(forward, backward), Task.Delay(TimeSpan.FromSeconds(BrokerLimits.RelayCloseGraceSeconds))).ConfigureAwait(false);
            }
            catch { }
            try { left.Abort(); } catch { }
            try { right.Abort(); } catch { }
        }

        private static async Task Copy(WebSocket from, WebSocket to)
        {
            byte[] buffer = new byte[BrokerLimits.RelayBufferBytes];
            try
            {
                while (from.State == WebSocketState.Open || from.State == WebSocketState.CloseSent)
                {
                    ValueWebSocketReceiveResult result = await from.ReceiveAsync(buffer.AsMemory(), CancellationToken.None).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        // Pass the close on so the other side sees every frame before the end.
                        try { await to.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).ConfigureAwait(false); } catch { }
                        break;
                    }
                    if (to.State != WebSocketState.Open)
                        break;
                    await to.SendAsync(buffer.AsMemory(0, result.Count), result.MessageType, result.EndOfMessage, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch
            {
                try { to.Abort(); } catch { }
            }
        }
    }
}
