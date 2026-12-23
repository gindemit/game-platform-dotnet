namespace GamePlatform.Storage.Abstractions.Outbox
{
    public enum CommandDeliveryState
    {
        /// <summary>This database never admitted the operation.</summary>
        NotFound,
        Pending,
        InFlight,
        Accepted,
        TerminalRejected
    }
}
