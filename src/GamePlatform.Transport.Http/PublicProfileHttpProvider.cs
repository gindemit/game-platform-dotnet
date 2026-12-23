using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;
using GamePlatform.Features.Profiles;
using GamePlatform.Serialization.MessagePack;
using GamePlatform.Transport.Abstractions;
using GamePlatform.Transport.Http.Internal;
using GamePlatform.Wire.Contracts;

namespace GamePlatform.Transport.Http
{
    /// <summary>
    /// Authenticated MessagePack provider for the public profile query.
    /// </summary>
    public sealed class PublicProfileHttpProvider : IPublicProfileRemote
    {
        private readonly AppId appId;
        private readonly FeatureHttpClient http;
        private readonly PublicProfileMessagePackCodec codec = new PublicProfileMessagePackCodec();

        public PublicProfileHttpProvider(AppId appId, PlatformUserId accountId, BackendHttpConfiguration configuration,
            IHttpExecutor executor, IAuthSession auth, AuthRefreshCoordinator refresh)
            : this(appId, accountId, new AuthenticatedHttpSender(configuration, executor, auth, refresh, accountId))
        {
        }

        internal PublicProfileHttpProvider(AppId appId, PlatformUserId accountId, AuthenticatedHttpSender sender)
        {
            if (!appId.IsValid || !accountId.IsValid)
                throw new ArgumentException("Valid authenticated app/account identities are required.");
            this.appId = appId;
            http = new FeatureHttpClient(appId, sender);
        }

        public Task<RemoteResult<PublicProfileResponse>> QueryAsync(PublicProfileQuery query, CancellationToken cancellationToken)
        {
            if (query == null)
                throw new ArgumentNullException(nameof(query));
            return http.PostAsync("/profiles/public/query", codec.EncodeQuery(query.SubjectPlayerId), false, bytes =>
            {
                var value = PublicProfileModelMapper.ToDomain(codec.DecodeResponse(bytes));
                if (value.AppId != appId.Value || value.PlayerId != query.SubjectPlayerId)
                    throw new ArgumentException("Response subject mismatch.");
                return value;
            }, Reject, cancellationToken);
        }

        private PublicProfileOperationException Reject(HttpResponseData response)
        {
            var read = http.ReadFailure(response);
            return new PublicProfileOperationException(read.Failure, read.Error?.Code ?? "profiles_public_protocol");
        }
    }
}
