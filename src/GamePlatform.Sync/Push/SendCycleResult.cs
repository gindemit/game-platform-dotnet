namespace GamePlatform.Sync.Push
{
    public enum SendCycleResult
    {
        Idle, Finalized, Retryable, OutcomeUncertain,

        /// <summary>
        /// The server refuses the head command in a way that repeating cannot change. The command stays durable and
        /// pending, and the stream waits behind it. Only <see cref="OrderedCommandSender.RunCycleAsync"/> reports this
        /// value; <see cref="OrderedCommandSender.RunOnceAsync"/> reports it as <see cref="Retryable"/>.
        /// </summary>
        Blocked
    }
}
