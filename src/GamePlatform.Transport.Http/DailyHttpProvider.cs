using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;
using GamePlatform.Features.Daily;
using GamePlatform.Serialization.MessagePack;
using GamePlatform.Transport.Abstractions;
using GamePlatform.Transport.Http.Internal;
using GamePlatform.Wire.Contracts;

namespace GamePlatform.Transport.Http
{
    /// <summary>Authenticated daily status provider; a missing route is an unavailable capability, never a JSON fallback.</summary>
    public sealed class DailyHttpProvider : IDailyRemote
    {
        private readonly FeatureHttpClient http;
        private readonly DailyMessagePackCodec codec = new DailyMessagePackCodec();

        public DailyHttpProvider(AppId appId, PlatformUserId accountId, BackendHttpConfiguration configuration,
            IHttpExecutor executor, IAuthSession auth, AuthRefreshCoordinator refresh)
            : this(appId, accountId, new AuthenticatedHttpSender(configuration, executor, auth, refresh, accountId))
        {
        }

        internal DailyHttpProvider(AppId appId, PlatformUserId accountId, AuthenticatedHttpSender sender)
        {
            if (!appId.IsValid || !accountId.IsValid)
                throw new ArgumentException("Valid authenticated app/account identities are required.");
            http = new FeatureHttpClient(appId, sender);
        }

        public Task<RemoteResult<DailyStatus>> StatusAsync(CancellationToken cancellationToken) =>
            http.PostAsync("/daily/status", codec.EncodeStatusRequest(), false,
                bytes => DailyModelMapper.ToDomain(codec.DecodeStatusResponse(bytes)), Reject, cancellationToken);

        private DailyOperationException Reject(HttpResponseData response)
        {
            if (response.StatusCode == 404 && !http.IsValid(response))
                return new DailyOperationException(new RemoteFailure(RemoteFailureKind.Unavailable, 404), "daily_unavailable");
            var read = http.ReadFailure(response);
            return new DailyOperationException(read.Failure, read.Error?.Code ?? "daily_protocol");
        }
    }
}
