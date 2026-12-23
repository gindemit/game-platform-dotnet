using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Wire.Contracts;

namespace GamePlatform.Transport.Http.Internal
{
    /// <summary>A rejected feature request. <see cref="Error"/> is null unless the body was a valid error envelope.</summary>
    internal readonly struct FeatureFailure
    {
        public FeatureFailure(RemoteFailure failure, CommonError? error)
        {
            Failure = failure;
            Error = error;
        }

        public RemoteFailure Failure { get; }
        public CommonError? Error { get; }
    }
}
