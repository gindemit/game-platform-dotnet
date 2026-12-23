using System;

namespace GamePlatform.Backend.Contracts.Remote
{

    public readonly struct RemoteFailure
    {
        public RemoteFailure(RemoteFailureKind kind, int? statusCode = null, TimeSpan? retryAfter = null)
            : this(kind, statusCode, retryAfter, null)
        {
        }
        public RemoteFailure(RemoteFailureKind kind, int? statusCode, TimeSpan? retryAfter, bool? retryable)
        {
            Kind = kind;
            StatusCode = statusCode;
            RetryAfter = retryAfter;
            Retryable = retryable;
        }
        public RemoteFailureKind Kind { get; }
        public int? StatusCode { get; }
        public TimeSpan? RetryAfter { get; }
        /// <summary>What the server's own error said about retrying; null when no valid protocol error arrived.</summary>
        public bool? Retryable { get; }
    }
}
