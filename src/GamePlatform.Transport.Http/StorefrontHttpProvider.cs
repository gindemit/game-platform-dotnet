using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;
using GamePlatform.Features.Store;
using GamePlatform.Serialization.MessagePack;
using GamePlatform.Transport.Abstractions;
using GamePlatform.Transport.Http.Internal;
using GamePlatform.Wire.Contracts;

namespace GamePlatform.Transport.Http
{
    /// <summary>Authenticated storefront provider; a missing route is an unavailable capability, never a JSON fallback.</summary>
    public sealed class StorefrontHttpProvider : IStorefrontRemote
    {
        private readonly FeatureHttpClient http;
        private readonly StorefrontMessagePackCodec codec = new StorefrontMessagePackCodec();

        public StorefrontHttpProvider(AppId appId, PlatformUserId accountId, BackendHttpConfiguration configuration,
            IHttpExecutor executor, IAuthSession auth, AuthRefreshCoordinator refresh)
            : this(appId, accountId, new AuthenticatedHttpSender(configuration, executor, auth, refresh, accountId))
        {
        }

        internal StorefrontHttpProvider(AppId appId, PlatformUserId accountId, AuthenticatedHttpSender sender)
        {
            if (!appId.IsValid || !accountId.IsValid)
                throw new ArgumentException("Valid authenticated app/account identities are required.");
            http = new FeatureHttpClient(appId, sender);
        }

        public Task<RemoteResult<IReadOnlyList<StorefrontOffer>>> FetchAsync(CancellationToken cancellationToken) =>
            http.PostAsync("/store/offers", codec.EncodeRequest(), false, bytes => codec.DecodeResponse(bytes), Reject, cancellationToken);

        private StorefrontOperationException Reject(HttpResponseData response)
        {
            if (response.StatusCode == 404 && !http.IsValid(response))
                return new StorefrontOperationException(new RemoteFailure(RemoteFailureKind.Unavailable, 404), "store_unavailable");
            var read = http.ReadFailure(response, notImplementedIsUnavailable: true);
            return new StorefrontOperationException(read.Failure, read.Error?.Code ?? "store_protocol");
        }
    }
}
