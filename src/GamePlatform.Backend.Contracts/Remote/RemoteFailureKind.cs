namespace GamePlatform.Backend.Contracts.Remote
{

    public enum RemoteFailureKind
    {
        Cancelled, NotSent, OutcomeUncertain, Authentication, Authorization, Validation, Conflict, RateLimited, Dependency, Protocol, Server, Unavailable, InspectionExpired,

        /// <summary>The server requires a newer protocol than this build sends. Repeating the request cannot succeed.</summary>
        UpgradeRequired
    }
}
