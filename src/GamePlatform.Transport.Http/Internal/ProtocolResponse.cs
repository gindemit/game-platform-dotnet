using System;
using System.Globalization;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Transport.Abstractions;
using GamePlatform.Wire.Contracts;

namespace GamePlatform.Transport.Http.Internal
{
    /// <summary>Envelope checks and failure mapping shared by every provider.</summary>
    internal static class ProtocolResponse
    {
        public static bool IsValid(HttpResponseData response, int maximumBytes, string mediaType = PrivateSyncHttpProvider.MessagePackMediaType) =>
            response.BodyLength > 0 && response.BodyLength <= maximumBytes && HasMediaType(response, mediaType) &&
            (!response.TryGetHeader("Content-Encoding", out var encoding) || string.Equals(encoding, "identity", StringComparison.OrdinalIgnoreCase)) &&
            response.TryGetHeader("X-Correlation-Id", out var correlation) && !string.IsNullOrWhiteSpace(correlation) && correlation.Length <= 128;

        public static bool HasMediaType(HttpResponseData response, string mediaType) =>
            response.TryGetHeader("Content-Type", out var value) && string.Equals(value, mediaType, StringComparison.OrdinalIgnoreCase);

        public static bool Correlates(HttpResponseData response, ErrorResponse error) =>
            response.TryGetHeader("X-Correlation-Id", out var correlation) &&
            string.Equals(error.CorrelationId, correlation, StringComparison.Ordinal);

        public static TimeSpan? RetryAfter(HttpResponseData response)
        {
            if (response.TryGetHeader("Retry-After", out var value) &&
                int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0 && seconds <= 86_400)
                return TimeSpan.FromSeconds(seconds);
            return null;
        }

        /// <summary>
        /// Reads a rejected sync request. A body that is not protocol data leaves only the HTTP status to go by.
        /// </summary>
        public static RemoteFailure ReadSyncFailure(HttpResponseData response, int maximumBytes, IWireCodec codec,
            string mediaType = PrivateSyncHttpProvider.MessagePackMediaType, Func<CommonError, RemoteFailure?>? special = null)
        {
            var invalid = new RemoteFailure(RemoteFailureKind.Protocol, response.StatusCode);
            if (response.BodyLength > maximumBytes)
                return invalid;
            if (!HasMediaType(response, mediaType))
                return FromSyncStatus(response);
            if (!IsValid(response, maximumBytes, mediaType))
                return invalid;
            try
            {
                var error = codec.Decode<ErrorResponse>(response.CopyBody());
                if (error == null || error.ProtocolVersion != 1 || error.Error == null || !Correlates(response, error))
                    return invalid;
                return special?.Invoke(error.Error) ??
                    new RemoteFailure(FromCategory(error.Error.Category), response.StatusCode, RetryAfter(response), error.Error.Retryable);
            }
            catch { return invalid; }
        }

        public static RemoteFailureKind FromCategory(string category)
        {
            switch (category)
            {
                case "authentication":
                    return RemoteFailureKind.Authentication;
                case "authorization":
                    return RemoteFailureKind.Authorization;
                case "validation":
                    return RemoteFailureKind.Validation;
                case "conflict":
                    return RemoteFailureKind.Conflict;
                case "rate_limit":
                    return RemoteFailureKind.RateLimited;
                case "dependency":
                    return RemoteFailureKind.Dependency;
                case "internal":
                    return RemoteFailureKind.Server;
                default:
                    return RemoteFailureKind.Protocol;
            }
        }

        private static RemoteFailure FromSyncStatus(HttpResponseData response) =>
            new RemoteFailure(SyncKind(response.StatusCode), response.StatusCode, RetryAfter(response));

        private static RemoteFailureKind SyncKind(int status)
        {
            switch (status)
            {
                case 401:
                    return RemoteFailureKind.Authentication;
                case 403:
                    return RemoteFailureKind.Authorization;
                case 400:
                case 405:
                case 406:
                case 413:
                case 415:
                    return RemoteFailureKind.Validation;
                case 409:
                    return RemoteFailureKind.Conflict;
                case 429:
                    return RemoteFailureKind.RateLimited;
                case 502:
                case 503:
                case 504:
                    return RemoteFailureKind.Dependency;
                default:
                    return status >= 500 ? RemoteFailureKind.Server : RemoteFailureKind.Protocol;
            }
        }
    }
}
