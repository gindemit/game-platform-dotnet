using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;
using GamePlatform.Features.Teams;
using GamePlatform.Serialization.MessagePack;
using GamePlatform.Transport.Abstractions;
using GamePlatform.Transport.Http.Internal;
using GamePlatform.Wire.Contracts;
using W = GamePlatform.Wire.Contracts.Teams;

namespace GamePlatform.Transport.Http
{
    /// <summary>Authenticated Teams provider and closed durable codec. Requests never fall back to JSON.</summary>
    public sealed class TeamsHttpProvider : ITeamsRemote, ITeamsStateCodec
    {
        private readonly AppId appId;
        private readonly PlatformUserId accountId;
        private readonly FeatureHttpClient http;
        private readonly TeamsMessagePackCodec codec = new TeamsMessagePackCodec();

        public TeamsHttpProvider(AppId appId, PlatformUserId accountId, BackendHttpConfiguration configuration,
            IHttpExecutor executor, IAuthSession auth, AuthRefreshCoordinator refresh)
            : this(appId, accountId, new AuthenticatedHttpSender(configuration, executor, auth, refresh, accountId))
        {
        }

        internal TeamsHttpProvider(AppId appId, PlatformUserId accountId, AuthenticatedHttpSender sender)
        {
            if (!appId.IsValid || !accountId.IsValid)
                throw new ArgumentException("Valid authenticated app/account identities are required.");
            this.appId = appId;
            this.accountId = accountId;
            http = new FeatureHttpClient(appId, sender);
        }

        public Task<RemoteResult<TeamsResponse>> QueryAsync(TeamsQuery query, CancellationToken cancellationToken)
        {
            if (query == null)
                throw new ArgumentNullException(nameof(query));
            return SendAsync("query", codec.EncodeQuery(new W.TeamsQuery(query.View, query.TeamId, query.Search, query.Cursor, query.PageSize)), null, cancellationToken);
        }
        public Task<RemoteResult<TeamsResponse>> ExecuteAsync(TeamsCommand command, CancellationToken cancellationToken)
        {
            if (command == null)
                throw new ArgumentNullException(nameof(command));
            return SendAsync("commands", EncodeCommand(command), command.OperationId.Value, cancellationToken);
        }
        public byte[] EncodeResponse(TeamsResponse response) => codec.EncodeResponse(TeamsModelMapper.ToW(response));
        public TeamsResponse DecodeResponse(byte[] bytes) => TeamsModelMapper.ToD(codec.DecodeResponse(bytes));
        public byte[] EncodeCommand(TeamsCommand command)
        {
            var p = command.Payload;
            return codec.EncodeCommand(new W.TeamsCommand(command.OperationId.Value, command.Action, command.TeamId, command.ExpectedRevision,
                new W.TeamsCommandPayload(p.Name, p.Description, p.BadgeId, p.Language, p.JoinPolicy, p.RequiredLevel, p.Capacity, p.TargetPlayerId,
                    p.InviteId, p.MessageId, p.RequestId, p.Role, p.Text, p.Reason, p.DurationMinutes)));
        }
        public TeamsCommand DecodeCommand(byte[] bytes)
        {
            var value = codec.DecodeCommand(bytes);
            var p = value.Payload;
            return new TeamsCommand(new OperationId(value.OperationId), value.Action, value.TeamId, value.ExpectedRevision,
                new TeamsCommandPayload(p.Name, p.Description, p.BadgeId, p.Language, p.JoinPolicy, p.RequiredLevel, p.Capacity, p.TargetPlayerId,
                    p.InviteId, p.MessageId, p.RequestId, p.Role, p.Text, p.Reason, p.DurationMinutes));
        }

        private Task<RemoteResult<TeamsResponse>> SendAsync(string route, byte[] body, Guid? operationId, CancellationToken cancellationToken) =>
            http.PostAsync("/teams/" + route, body, operationId.HasValue, bytes =>
            {
                var value = DecodeResponse(bytes);
                if (value.AppId != appId.Value || value.AccountId != accountId.Value || value.OperationId != operationId ||
                    value.Membership != null && value.Membership.PlayerId != value.PlayerId)
                    throw new ArgumentException("Response teams context mismatch.");
                return value;
            }, Reject, cancellationToken);

        private TeamsOperationException Reject(HttpResponseData response)
        {
            var read = http.ReadFailure(response);
            return new TeamsOperationException(read.Failure, read.Error?.Code ?? "teams_protocol");
        }
    }
}
