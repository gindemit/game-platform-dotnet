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
using GamePlatform.Transport.Http.Internal;
using GamePlatform.Wire.Contracts;

namespace GamePlatform.Transport.Http
{
    /// <summary>Authenticated quest list provider; a missing route is an unavailable capability, never a JSON fallback.</summary>
    public sealed class QuestHttpProvider : IQuestRemote
    {
        private readonly FeatureHttpClient http;
        private readonly int maximumResponseBytes;
        private readonly QuestMessagePackCodec codec = new QuestMessagePackCodec();

        public QuestHttpProvider(AppId appId, PlatformUserId accountId, BackendHttpConfiguration configuration,
            IHttpExecutor executor, IAuthSession auth, AuthRefreshCoordinator refresh)
            : this(appId, accountId, new AuthenticatedHttpSender(configuration, executor, auth, refresh, accountId))
        {
        }

        internal QuestHttpProvider(AppId appId, PlatformUserId accountId, AuthenticatedHttpSender sender)
        {
            if (!appId.IsValid || !accountId.IsValid)
                throw new ArgumentException("Valid authenticated app/account identities are required.");
            http = new FeatureHttpClient(appId, sender);
            maximumResponseBytes = sender.Configuration.MaximumResponseBytes;
            Scope = new OwnerScope(sender.Configuration.BackendNamespace, appId, accountId);
        }

        public OwnerScope Scope { get; }

        public async Task<RemoteResult<QuestListResponse>> FetchAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var result = await http.PostAsync("/quests/list", codec.EncodeRequest(), false,
                    bytes => codec.DecodeResponse(bytes), Reject, cancellationToken, InspectUnauthorized).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return result;
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                return RemoteResult<QuestListResponse>.Failed(new RemoteFailure(RemoteFailureKind.Cancelled));
            }
        }

        /// <summary>Only a genuine authentication rejection may renew the session.</summary>
        private void InspectUnauthorized(HttpResponseData response)
        {
            var rejection = Reject(response);
            if (rejection.Failure.Kind != RemoteFailureKind.Authentication)
                throw rejection;
        }

        private QuestOperationException Reject(HttpResponseData response)
        {
            if (response.BodyLength > maximumResponseBytes)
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
            var read = http.ReadFailure(response, notImplementedIsUnavailable: true);
            return read.Error == null ? ProtocolFailure(response) : new QuestOperationException(read.Failure, read.Error.Code);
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
    }
}
