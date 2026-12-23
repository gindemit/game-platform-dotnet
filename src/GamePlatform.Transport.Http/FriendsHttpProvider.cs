using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;
using GamePlatform.Features.Friends;
using GamePlatform.Serialization.MessagePack;
using GamePlatform.Transport.Abstractions;
using GamePlatform.Transport.Http.Internal;
using GamePlatform.Wire.Contracts;
using W = GamePlatform.Wire.Contracts.Friends;

namespace GamePlatform.Transport.Http
{
    /// <summary>Authenticated Friends provider and closed durable codec. Requests never fall back to JSON.</summary>
    public sealed class FriendsHttpProvider : IFriendsRemote, IFriendsStateCodec
    {
        private readonly AppId appId;
        private readonly PlatformUserId accountId;
        private readonly FeatureHttpClient http;
        private readonly FriendsMessagePackCodec codec = new FriendsMessagePackCodec();

        public FriendsHttpProvider(AppId appId, PlatformUserId accountId, BackendHttpConfiguration configuration,
            IHttpExecutor executor, IAuthSession auth, AuthRefreshCoordinator refresh)
            : this(appId, accountId, new AuthenticatedHttpSender(configuration, executor, auth, refresh, accountId))
        {
        }

        internal FriendsHttpProvider(AppId appId, PlatformUserId accountId, AuthenticatedHttpSender sender)
        {
            if (!appId.IsValid || !accountId.IsValid)
                throw new ArgumentException("Valid authenticated app/account identities are required.");
            this.appId = appId;
            this.accountId = accountId;
            http = new FeatureHttpClient(appId, sender);
        }

        public Task<RemoteResult<FriendsResponse>> QueryAsync(FriendsQuery query, CancellationToken cancellationToken)
        {
            if (query == null)
                throw new ArgumentNullException(nameof(query));
            return SendAsync("query", codec.EncodeQuery(new W.FriendsQuery(query.View, query.PublicCode, query.Cursor, query.PageSize)), null, query.View, cancellationToken);
        }
        public Task<RemoteResult<FriendsResponse>> ExecuteAsync(FriendsCommand command, CancellationToken cancellationToken)
        {
            if (command == null)
                throw new ArgumentNullException(nameof(command));
            return SendAsync("commands", EncodeCommand(command), command.OperationId.Value, null, cancellationToken);
        }
        private readonly FriendsStateCodec stateCodec = new FriendsStateCodec();
        public byte[] EncodeResponse(FriendsResponse response) => stateCodec.EncodeResponse(response);
        public FriendsResponse DecodeResponse(byte[] bytes) => stateCodec.DecodeResponse(bytes);
        public byte[] EncodeCommand(FriendsCommand command) => stateCodec.EncodeCommand(command);
        public FriendsCommand DecodeCommand(byte[] bytes) => stateCodec.DecodeCommand(bytes);

        private Task<RemoteResult<FriendsResponse>> SendAsync(string route, byte[] body, Guid? operationId, string? view, CancellationToken cancellationToken) =>
            http.PostAsync("/friends/" + route, body, operationId.HasValue, bytes =>
            {
                var value = DecodeResponse(bytes);
                if (value.AppId != appId.Value || value.AccountId != accountId.Value || value.OperationId != operationId || value.View != view)
                    throw new ArgumentException("Response friends context mismatch.");
                return value;
            }, Reject, cancellationToken);

        private FriendsOperationException Reject(HttpResponseData response)
        {
            var read = http.ReadFailure(response);
            var error = read.Error;
            if (error == null)
                return new FriendsOperationException(read.Failure, "friends.protocol");
            var details = error.Details;
            long? delay = null;
            if (details.IsPresent && details.Value.TryGetValue("retryAfterMilliseconds", out var retry) &&
                retry.Kind == ErrorDetailKind.Integer && retry.Integer >= 0)
                delay = retry.Integer;
            else if (error.RetryAfterMilliseconds.IsPresent)
                delay = error.RetryAfterMilliseconds.Value;
            if (delay > (long)TimeSpan.MaxValue.TotalMilliseconds)
                return new FriendsOperationException(new RemoteFailure(RemoteFailureKind.Protocol), "friends.protocol");
            var retryAfter = delay.HasValue ? TimeSpan.FromMilliseconds(delay.Value) : read.Failure.RetryAfter;
            return new FriendsOperationException(new RemoteFailure(read.Failure.Kind, read.Failure.StatusCode, retryAfter),
                error.Code, RetainedOperation(error), delay);
        }

        /// <summary>The operation the server says it finalized as a rejection, or null.</summary>
        private static Guid? RetainedOperation(CommonError error)
        {
            var details = error.Details;
            if (error.Retryable || !error.Code.StartsWith("friends.", StringComparison.Ordinal) ||
                error.Code == "friends.identity_conflict" || error.Code == "friends.operation_identity_conflict" ||
                (error.Category != "validation" && error.Category != "conflict" && error.Category != "rate_limit"))
                return null;
            if (!details.IsPresent || !details.Value.TryGetValue("receiptRetained", out var retained) ||
                retained.Kind != ErrorDetailKind.Boolean || !retained.Boolean ||
                !details.Value.TryGetValue("operationId", out var operation) || operation.Kind != ErrorDetailKind.String)
                return null;
            return Guid.TryParseExact(operation.Text, "D", out var id) && id != Guid.Empty && id.ToString("D")[14] == '7' ? id : (Guid?)null;
        }
    }
}
