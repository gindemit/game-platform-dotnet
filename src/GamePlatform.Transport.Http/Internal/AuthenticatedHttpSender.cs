using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;
using GamePlatform.Diagnostics.Abstractions;
using GamePlatform.Transport.Abstractions;

namespace GamePlatform.Transport.Http.Internal
{
    /// <summary>
    /// The request path every provider shares: token, headers, one send, and one coordinated renewal after a 401.
    /// A request that changes state reports an unknown result as uncertain; a read reports it as a dependency failure.
    /// </summary>
    /// <remarks>Diagnostics carry only status, failure kind, attempt number and exception type. Exception messages can name the backend host.</remarks>
    internal sealed class AuthenticatedHttpSender
    {
        private readonly BackendHttpConfiguration configuration;
        private readonly IHttpExecutor executor;
        private readonly IAuthSession auth;
        private readonly AuthRefreshCoordinator refresh;
        private readonly PlatformUserId? accountId;
        private readonly IAppLog log;
        private readonly string mediaType;

        public AuthenticatedHttpSender(BackendHttpConfiguration configuration, IHttpExecutor executor, IAuthSession auth,
            AuthRefreshCoordinator refresh, PlatformUserId? accountId, IAppLog? log = null,
            string mediaType = PrivateSyncHttpProvider.MessagePackMediaType)
        {
            this.configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            this.executor = executor ?? throw new ArgumentNullException(nameof(executor));
            this.auth = auth ?? throw new ArgumentNullException(nameof(auth));
            this.refresh = refresh ?? throw new ArgumentNullException(nameof(refresh));
            if (string.IsNullOrWhiteSpace(auth.SessionKey) || auth.SessionKey.Length > 256)
                throw new ArgumentException("The auth session key is invalid.", nameof(auth));
            this.accountId = accountId;
            this.log = log ?? NullAppLog.Instance;
            this.mediaType = mediaType;
        }

        public BackendHttpConfiguration Configuration => configuration;

        /// <param name="method">GET without a body, or POST.</param>
        /// <param name="path">Path relative to the configured base URI.</param>
        /// <param name="body">Request body; empty for GET.</param>
        /// <param name="changesState">Whether an unknown result leaves server state unknown.</param>
        /// <param name="cancellationToken">Caller cancellation.</param>
        /// <param name="inspectUnauthorized">Runs before a 401 renews the session and may throw to refuse it.</param>
        public async Task<HttpAttempt> SendAsync(string method, string path, byte[] body, bool changesState,
            CancellationToken cancellationToken, Action<HttpResponseData>? inspectUnauthorized = null)
        {
            AccessTokenSnapshot token;
            try
            {
                token = await auth.GetAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new HttpAttempt(RemoteFailureKind.Cancelled);
            }
            catch (Exception error)
            {
                Log("http.auth.token_failed", 1, null, RemoteFailureKind.Authentication, error);
                return new HttpAttempt(RemoteFailureKind.Authentication);
            }
            return await SendWithTokenAsync(method, path, body, changesState, token, cancellationToken, inspectUnauthorized).ConfigureAwait(false);
        }

        public async Task<HttpAttempt> SendWithTokenAsync(string method, string path, byte[] body, bool changesState,
            AccessTokenSnapshot token, CancellationToken cancellationToken, Action<HttpResponseData>? inspectUnauthorized = null)
        {
            var first = await SendOnceAsync(method, path, body, changesState, token, 1, cancellationToken).ConfigureAwait(false);
            if (first.Failure.HasValue || first.Response!.StatusCode != 401)
                return first;
            inspectUnauthorized?.Invoke(first.Response);
            try
            {
                token = await refresh.RefreshAsync(auth, accountId, token.Generation, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new HttpAttempt(RemoteFailureKind.Cancelled);
            }
            catch (Exception error)
            {
                Log("http.auth.refresh_failed", 1, 401, RemoteFailureKind.Authentication, error);
                return new HttpAttempt(RemoteFailureKind.Authentication, 401);
            }
            return await SendOnceAsync(method, path, body, changesState, token, 2, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>Records a response that arrived but could not be accepted as protocol data.</summary>
        public void LogInvalidResponse(int statusCode, Exception? error) =>
            Log("http.response.invalid", null, statusCode, RemoteFailureKind.Protocol, error);

        private async Task<HttpAttempt> SendOnceAsync(string method, string path, byte[] body, bool changesState,
            AccessTokenSnapshot token, int attempt, CancellationToken cancellationToken)
        {
            // Nothing has been sent yet, so this is certain even for a request that changes state.
            if (cancellationToken.IsCancellationRequested)
                return new HttpAttempt(RemoteFailureKind.Cancelled);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Authorization"] = "Bearer " + token.Value,
                ["Accept"] = mediaType
            };
            if (method != "GET")
                headers["Content-Type"] = mediaType;
            var request = new HttpRequestData(method, configuration.Resolve(path).AbsoluteUri, headers, body);
            RemoteFailureKind kind;
            try
            {
                var response = await executor.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode >= 400)
                    Log("http.request.rejected", attempt, response.StatusCode, null, null);
                return new HttpAttempt(response);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new HttpAttempt(changesState ? RemoteFailureKind.OutcomeUncertain : RemoteFailureKind.Cancelled);
            }
            catch (Exception error)
            {
                kind = error is HttpExecutionException { Certainty: HttpDeliveryCertainty.NotSent } ? RemoteFailureKind.NotSent :
                    changesState ? RemoteFailureKind.OutcomeUncertain : RemoteFailureKind.Dependency;
                Log("http.request.failed", attempt, null, kind, error);
            }
            return new HttpAttempt(kind);
        }

        private void Log(string eventName, int? attempt, int? statusCode, RemoteFailureKind? kind, Exception? error) =>
            log.Write(AppLogLevel.Warning, eventName, new Dictionary<string, object?>
            {
                ["attempt"] = attempt,
                ["statusCode"] = statusCode,
                ["errorCode"] = kind.HasValue ? (int)kind.Value : (int?)null,
                ["exceptionType"] = error?.GetType()
            });
    }
}
