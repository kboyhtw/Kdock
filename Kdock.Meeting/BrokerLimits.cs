namespace Kdock
{
    /// <summary>Every limit of the meeting server in one place (spec section 4).</summary>
    public static class BrokerLimits
    {
        public const int AuthTimeoutSeconds = 10;
        public const int EventMessageMaxBytes = 8 * 1024;
        public const int CallsPerMinutePerId = 30;
        public const int CallsPerMinutePerPair = 12;
        public const int OnlineQueriesPerMinutePerId = 60;
        public const int NewIdsPerHourPerAddress = 10;
        public const int NewIdsPerHourTotal = 200;
        public const int EventConnectsPerMinutePerAddress = 60;
        public const int MaxRelaysPerId = 20;
        /// <summary>Unanswered tokens (ring sent, nobody joined yet) one caller may have open to the same target.</summary>
        public const int MaxPendingPerPair = 3;
        public const int OnlineIdsMax = 100;
        public const int JoinTokenSeconds = 60;
        public const int TokenBytes = 32;
        /// <summary>Most keys one limiter remembers; when full the oldest tenth is dropped.</summary>
        public const int MaxTrackedKeys = 50000;
        /// <summary>Most queued outgoing messages per event socket.</summary>
        public const int OutboxMessages = 256;
        /// <summary>Buffer of the relay pump, per direction.</summary>
        public const int RelayBufferBytes = 64 * 1024;
        public const int RelayCloseGraceSeconds = 5;
    }
}
