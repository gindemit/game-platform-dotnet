using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Transport.Abstractions;

namespace GamePlatform.Transport.Http.Internal
{
    /// <summary>Exactly one of the two: the response the server sent, or why there is none.</summary>
    internal readonly struct HttpAttempt
    {
        public HttpAttempt(HttpResponseData response)
        {
            Response = response;
            Failure = null;
        }

        public HttpAttempt(RemoteFailureKind kind, int? statusCode = null)
        {
            Response = null;
            Failure = new RemoteFailure(kind, statusCode);
        }

        public HttpResponseData? Response { get; }
        public RemoteFailure? Failure { get; }
    }
}
