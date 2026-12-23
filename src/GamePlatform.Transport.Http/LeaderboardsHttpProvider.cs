using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;
using GamePlatform.Features.Leaderboards;
using GamePlatform.Serialization.MessagePack;
using GamePlatform.Transport.Abstractions;
using GamePlatform.Transport.Http.Internal;
using GamePlatform.Wire.Contracts;

namespace GamePlatform.Transport.Http
{
    /// <summary>Authenticated Leaderboards provider and closed durable codec. Requests never fall back to JSON.</summary>
    public sealed class LeaderboardsHttpProvider : ILeaderboardsRemote
    {
        private readonly AppId appId;
        private readonly PlatformUserId accountId;
        private readonly FeatureHttpClient http;
        private readonly LeaderboardsMessagePackCodec codec = new LeaderboardsMessagePackCodec();
        private readonly FriendsMessagePackCodec friendsCodec = new FriendsMessagePackCodec();

        public LeaderboardsHttpProvider(AppId appId, PlatformUserId accountId, BackendHttpConfiguration configuration,
            IHttpExecutor executor, IAuthSession auth, AuthRefreshCoordinator refresh)
            : this(appId, accountId, new AuthenticatedHttpSender(configuration, executor, auth, refresh, accountId))
        {
        }

        internal LeaderboardsHttpProvider(AppId appId, PlatformUserId accountId, AuthenticatedHttpSender sender)
        {
            if (!appId.IsValid || !accountId.IsValid)
                throw new ArgumentException("Valid authenticated app/account identities are required.");
            this.appId = appId;
            this.accountId = accountId;
            http = new FeatureHttpClient(appId, sender);
        }

        public Task<RemoteResult<LeaderboardsResponse>> QueryAsync(LeaderboardsQuery query, CancellationToken cancellationToken)
        {
            if (query == null)
                throw new ArgumentNullException(nameof(query));
            if (query.Scope == "friends")
                return SendAsync("friends/query", friendsCodec.EncodeRankingQuery(query.BoardId, query.Limit, query.Cursor), false,
                bytes =>
                {
                    var value = LeaderboardsModelMapper.ToDomain(friendsCodec.DecodeRankingResponse(bytes));
                    if (value.AppId != appId.Value || value.AccountId != accountId.Value || value.BoardId != query.BoardId || value.Entries.Count > query.Limit)
                        throw new ArgumentException("Response friends context mismatch.");
                    return value;
                }, cancellationToken);
            return SendAsync("query", codec.EncodeQuery(LeaderboardsModelMapper.ToWire(query)), false,
                bytes =>
                {
                    var value = LeaderboardsModelMapper.ToDomain(codec.DecodeResponse(bytes));
                    if (value.BoardId != query.BoardId || value.Scope != query.Scope || value.CountryCode != query.CountryCode || value.Entries.Count > query.Limit)
                        throw new ArgumentException("Response query mismatch.");
                    return value;
                }, cancellationToken);
        }
        public Task<RemoteResult<LeaderboardsCountryResponse>> SetCountryAsync(LeaderboardsCountryCommand command, CancellationToken cancellationToken)
        {
            if (command == null)
                throw new ArgumentNullException(nameof(command));
            return SendAsync("country", codec.EncodeCountry(LeaderboardsModelMapper.ToWire(command)), true,
                bytes =>
                {
                    var value = LeaderboardsModelMapper.ToDomain(codec.DecodeCountryResponse(bytes));
                    if (value.OperationId != command.OperationId.Value || value.BoardId != command.BoardId || value.ParticipantKind != command.ParticipantKind ||
                        value.CountryCode != command.CountryCode || command.TeamId.HasValue && command.TeamId.Value != value.ParticipantId)
                        throw new ArgumentException("Response country mismatch.");
                    return value;
                }, cancellationToken);
        }

        private Task<RemoteResult<T>> SendAsync<T>(string route, byte[] body, bool mutation, Func<byte[], T> decode, CancellationToken cancellationToken) =>
            http.PostAsync("/leaderboards/" + route, body, mutation, decode, Reject, cancellationToken);

        private LeaderboardsOperationException Reject(HttpResponseData response)
        {
            var read = http.ReadFailure(response);
            return new LeaderboardsOperationException(read.Failure, read.Error?.Code ?? "leaderboards_protocol");
        }
    }
}
