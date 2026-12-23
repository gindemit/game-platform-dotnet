using System;
using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;
using GamePlatform.Serialization.MessagePack;
using GamePlatform.Transport.Abstractions;
using GamePlatform.Wire.Contracts;

namespace GamePlatform.Transport.Http.Internal
{
    /// <summary>One authenticated MessagePack feature call: send, check the envelope, then decode or throw.</summary>
    internal sealed class FeatureHttpClient
    {
        private readonly AuthenticatedHttpSender sender;
        private readonly string basePath;
        private readonly int maximumBytes;
        private readonly MessagePackWireCodec errors = new MessagePackWireCodec();

        public FeatureHttpClient(AppId appId, AuthenticatedHttpSender sender)
        {
            this.sender = sender ?? throw new ArgumentNullException(nameof(sender));
            basePath = "v1/apps/" + appId;
            maximumBytes = sender.Configuration.MaximumResponseBytes;
        }

        /// <param name="route">Path below the app, with its leading slash; scripts/evals/contract_parity.py reads these literals.</param>
        /// <param name="body">Encoded request.</param>
        /// <param name="changesState">Whether an unknown result leaves server state unknown.</param>
        /// <param name="decode">Decodes and checks the response; any exception is a protocol failure.</param>
        /// <param name="reject">Builds the feature's exception for a non-200 response.</param>
        /// <param name="cancellationToken">Caller cancellation.</param>
        /// <param name="inspectUnauthorized">Runs before a 401 renews the session and may throw to refuse it.</param>
        public async Task<RemoteResult<T>> PostAsync<T>(string route, byte[] body, bool changesState, Func<byte[], T> decode,
            Func<HttpResponseData, Exception> reject, CancellationToken cancellationToken,
            Action<HttpResponseData>? inspectUnauthorized = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attempt = await sender.SendAsync("POST", basePath + route, body, changesState, cancellationToken, inspectUnauthorized).ConfigureAwait(false);
            if (attempt.Failure.HasValue)
                return RemoteResult<T>.Failed(attempt.Failure.Value);
            var response = attempt.Response!;
            if (response.StatusCode != 200)
                throw reject(response);
            if (!IsValid(response))
            {
                sender.LogInvalidResponse(response.StatusCode, null);
                return RemoteResult<T>.Failed(new RemoteFailure(RemoteFailureKind.Protocol, response.StatusCode));
            }
            try
            {
                return RemoteResult<T>.Success(decode(response.CopyBody()));
            }
            catch (Exception error)
            {
                sender.LogInvalidResponse(response.StatusCode, error);
                return RemoteResult<T>.Failed(new RemoteFailure(RemoteFailureKind.Protocol, response.StatusCode));
            }
        }

        public bool IsValid(HttpResponseData response) => ProtocolResponse.IsValid(response, maximumBytes);

        /// <summary>Maps a rejected response by status. An invalid envelope is a protocol failure without an error.</summary>
        public FeatureFailure ReadFailure(HttpResponseData response, bool notImplementedIsUnavailable = false)
        {
            if (!IsValid(response))
                return new FeatureFailure(new RemoteFailure(RemoteFailureKind.Protocol, response.StatusCode), null);
            try
            {
                var error = errors.Decode<ErrorResponse>(response.CopyBody());
                if (error.ProtocolVersion == 1 && ProtocolResponse.Correlates(response, error))
                    return new FeatureFailure(new RemoteFailure(Kind(response.StatusCode, notImplementedIsUnavailable), response.StatusCode,
                        ProtocolResponse.RetryAfter(response)), error.Error);
            }
            catch (Exception error) { sender.LogInvalidResponse(response.StatusCode, error); }
            return new FeatureFailure(new RemoteFailure(RemoteFailureKind.Protocol), null);
        }

        private static RemoteFailureKind Kind(int status, bool notImplementedIsUnavailable)
        {
            switch (status)
            {
                case 401:
                    return RemoteFailureKind.Authentication;
                case 403:
                    return RemoteFailureKind.Authorization;
                case 404:
                    return RemoteFailureKind.Unavailable;
                case 409:
                    return RemoteFailureKind.Conflict;
                case 429:
                    return RemoteFailureKind.RateLimited;
                case 501 when notImplementedIsUnavailable:
                    return RemoteFailureKind.Unavailable;
                default:
                    return status >= 500 ? RemoteFailureKind.Dependency : RemoteFailureKind.Validation;
            }
        }
    }
}
