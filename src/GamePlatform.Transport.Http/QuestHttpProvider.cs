using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;
using GamePlatform.Features.Quests;
using GamePlatform.Serialization.MessagePack;
using GamePlatform.Transport.Abstractions;
using GamePlatform.Wire.Contracts;

namespace GamePlatform.Transport.Http
{
    /// <summary>Authenticated quest list provider; a missing route is an unavailable capability, never a JSON fallback.</summary>
    public sealed class QuestHttpProvider : IQuestRemote
    {
        private readonly BackendHttpConfiguration configuration;
        private readonly IHttpExecutor executor;
        private readonly IAuthSession auth;
        private readonly AuthRefreshCoordinator refresh;
        private readonly QuestMessagePackCodec codec = new QuestMessagePackCodec();
        private readonly MessagePackWireCodec errors = new MessagePackWireCodec();

        public QuestHttpProvider(AppId appId, PlatformUserId accountId, BackendHttpConfiguration configuration,
            IHttpExecutor executor, IAuthSession auth, AuthRefreshCoordinator refresh)
        {
            if (!appId.IsValid || !accountId.IsValid)
                throw new ArgumentException("Valid authenticated app/account identities are required.");
            this.configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
            Scope = new OwnerScope(configuration.BackendNamespace, appId, accountId);
            this.executor = executor ?? throw new ArgumentNullException(nameof(executor));
            this.auth = auth ?? throw new ArgumentNullException(nameof(auth));
            this.refresh = refresh ?? throw new ArgumentNullException(nameof(refresh));
            if (string.IsNullOrWhiteSpace(auth.SessionKey) || auth.SessionKey.Length > 256)
                throw new ArgumentException("Invalid auth session key.", nameof(auth));
        }

        public OwnerScope Scope { get; }

        public async Task<RemoteResult<QuestListResponse>> FetchAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var result = await FetchCoreAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return result;
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                return Failure(RemoteFailureKind.Cancelled);
            }
        }

        private async Task<RemoteResult<QuestListResponse>> FetchCoreAsync(CancellationToken cancellationToken)
        {
            AccessTokenSnapshot token;
            try
            {
                token = await auth.GetAsync(cancellationToken).ConfigureAwait(false);
            }
            catch { return Failure(RemoteFailureKind.Authentication); }
            var body = codec.EncodeRequest();
            var attempt = await SendOnceAsync(body, token, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (attempt.Failure.HasValue)
                return RemoteResult<QuestListResponse>.Failed(attempt.Failure.Value);
            if (attempt.Response!.StatusCode == 401)
            {
                var rejection = DecodeFailure(attempt.Response);
                if (rejection.Failure.Kind != RemoteFailureKind.Authentication)
                    throw rejection;
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    token = await refresh.RefreshAsync(auth, Scope.UserId, token.Generation, cancellationToken).ConfigureAwait(false);
                }
                catch { return Failure(RemoteFailureKind.Authentication, 401); }
                attempt = await SendOnceAsync(body, token, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (attempt.Failure.HasValue)
                    return RemoteResult<QuestListResponse>.Failed(attempt.Failure.Value);
            }
            var response = attempt.Response!;
            if (response.StatusCode != 200)
                throw DecodeFailure(response);
            if (!ValidResponse(response))
                return Failure(RemoteFailureKind.Protocol, response.StatusCode);
            try
            {
                return RemoteResult<QuestListResponse>.Success(codec.DecodeResponse(response.CopyBody()));
            }
            catch
            {
                return Failure(RemoteFailureKind.Protocol, response.StatusCode);
            }
        }

        private async Task<Attempt> SendOnceAsync(byte[] body, AccessTokenSnapshot token, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Authorization"] = "Bearer " + token.Value,
                ["Accept"] = PrivateSyncHttpProvider.MessagePackMediaType,
                ["Content-Type"] = PrivateSyncHttpProvider.MessagePackMediaType
            };
            try
            {
                var request = new HttpRequestData("POST", configuration.Resolve("v1/apps/" + Scope.AppId + "/quests/list").AbsoluteUri, headers, body);
                cancellationToken.ThrowIfCancellationRequested();
                var response = await executor.SendAsync(request, cancellationToken).ConfigureAwait(false);
                return new Attempt(response);
            }
            catch (HttpExecutionException error)
            {
                return new Attempt(new RemoteFailure(error.Certainty == HttpDeliveryCertainty.NotSent ? RemoteFailureKind.NotSent : RemoteFailureKind.Dependency));
            }
            catch
            {
                return new Attempt(new RemoteFailure(RemoteFailureKind.Dependency));
            }
        }

        private bool WithinResponseBudget(HttpResponseData response) =>
            response.BodyLength <= 262144 && response.BodyLength <= configuration.MaximumResponseBytes;

        private bool ValidResponse(HttpResponseData response) => response.BodyLength > 0 && WithinResponseBudget(response) &&
            response.TryGetHeader("Content-Type", out var media) && string.Equals(media, PrivateSyncHttpProvider.MessagePackMediaType, StringComparison.OrdinalIgnoreCase) &&
            (!response.TryGetHeader("Content-Encoding", out var encoding) || string.Equals(encoding, "identity", StringComparison.OrdinalIgnoreCase)) &&
            response.TryGetHeader("X-Correlation-Id", out var correlation) && correlation.Length > 0 && correlation.Length <= 128;

        private QuestOperationException DecodeFailure(HttpResponseData response)
        {
            if (!WithinResponseBudget(response))
                return ProtocolFailure(response);
            if (!AdvertisesMessagePack(response))
            {
                // The router can reject a request before negotiating a protocol envelope.
                // Use HTTP status without interpreting its diagnostic body.
                return response.StatusCode switch
                {
                    404 or 501 => new QuestOperationException(new RemoteFailure(RemoteFailureKind.Unavailable, response.StatusCode), "quests_unavailable"),
                    401 => new QuestOperationException(new RemoteFailure(RemoteFailureKind.Authentication, 401), "quests_authentication"),
                    502 => new QuestOperationException(new RemoteFailure(RemoteFailureKind.Dependency, 502), "quests_dependency"),
                    _ => ProtocolFailure(response)
                };
            }
            if (!ValidResponse(response))
                return ProtocolFailure(response);
            var kind = response.StatusCode == 401 ? RemoteFailureKind.Authentication : response.StatusCode == 403 ? RemoteFailureKind.Authorization :
                response.StatusCode == 409 ? RemoteFailureKind.Conflict : response.StatusCode == 429 ? RemoteFailureKind.RateLimited :
                response.StatusCode == 404 || response.StatusCode == 501 ? RemoteFailureKind.Unavailable : response.StatusCode >= 500 ? RemoteFailureKind.Dependency : RemoteFailureKind.Validation;
            TimeSpan? retry = null;
            if (response.TryGetHeader("Retry-After", out var retryText) && int.TryParse(retryText, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0 && seconds <= 86400)
                retry = TimeSpan.FromSeconds(seconds);
            string code;
            try
            {
                var error = errors.Decode<ErrorResponse>(response.CopyBody());
                if (error.ProtocolVersion != 1 || error.CorrelationId != response.Headers["X-Correlation-Id"])
                    return ProtocolFailure(response);
                code = error.Error.Code;
            }
            catch
            {
                return ProtocolFailure(response);
            }
            return new QuestOperationException(new RemoteFailure(kind, response.StatusCode, retry), code);
        }

        private static bool AdvertisesMessagePack(HttpResponseData response)
        {
            if (!response.TryGetHeader("Content-Type", out var media))
                return false;
            int parameters = media.IndexOf(';');
            string mediaType = parameters < 0 ? media : media.Substring(0, parameters);
            return string.Equals(mediaType.Trim(), PrivateSyncHttpProvider.MessagePackMediaType, StringComparison.OrdinalIgnoreCase);
        }

        private static QuestOperationException ProtocolFailure(HttpResponseData response) =>
            new QuestOperationException(new RemoteFailure(RemoteFailureKind.Protocol, response.StatusCode), "quests_protocol");

        private static RemoteResult<QuestListResponse> Failure(RemoteFailureKind kind, int? status = null) => RemoteResult<QuestListResponse>.Failed(new RemoteFailure(kind, status));

        private readonly struct Attempt
        {
            public Attempt(HttpResponseData response)
            {
                Response = response;
                Failure = null;
            }

            public Attempt(RemoteFailure failure)
            {
                Response = null;
                Failure = failure;
            }

            public HttpResponseData? Response { get; }

            public RemoteFailure? Failure { get; }
        }
    }
}
