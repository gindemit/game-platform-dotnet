using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;
using GamePlatform.Serialization.MessagePack;
using GamePlatform.Transport.Abstractions;
using GamePlatform.Transport.Http.Internal;
using GamePlatform.Wire.Contracts;

namespace GamePlatform.Transport.Http
{
    /// <summary>Read-only production transport for the approved G3 reward-receipt v2 carrier.</summary>
    public sealed class G3RewardReceiptHttpProvider
    {
        private readonly AppId appId;
        private readonly AuthenticatedHttpSender sender;
        private readonly G3RewardReceiptMessagePackCodec codec;
        private readonly IWireCodec errorCodec;

        public G3RewardReceiptHttpProvider(AppId appId, PlatformUserId accountId, BackendHttpConfiguration configuration, IHttpExecutor executor,
            G3RewardReceiptMessagePackCodec codec, IWireCodec errorCodec, IAuthSession auth, AuthRefreshCoordinator refresh)
            : this(appId, accountId, new AuthenticatedHttpSender(configuration, executor, auth, refresh, accountId), codec, errorCodec)
        {
        }

        internal G3RewardReceiptHttpProvider(AppId appId, PlatformUserId accountId, AuthenticatedHttpSender sender,
            G3RewardReceiptMessagePackCodec codec, IWireCodec errorCodec)
        {
            if (!appId.IsValid)
                throw new ArgumentException("A valid app ID is required.", nameof(appId));
            if (!accountId.IsValid)
                throw new ArgumentException("A valid account ID is required.", nameof(accountId));
            this.appId = appId;
            this.sender = sender ?? throw new ArgumentNullException(nameof(sender));
            this.codec = codec ?? throw new ArgumentNullException(nameof(codec));
            this.errorCodec = errorCodec ?? throw new ArgumentNullException(nameof(errorCodec));
        }

        public async Task<RemoteResult<IG3RewardReceiptResponse>> LookupAsync(OperationId operationId, CancellationToken cancellationToken)
        {
            if (!operationId.IsValid)
                throw new ArgumentException("A valid operation is required.", nameof(operationId));
            var attempt = await sender.SendAsync("GET", "v1/apps/" + appId + "/gameplay/reward-receipts/" + operationId,
                Array.Empty<byte>(), false, cancellationToken).ConfigureAwait(false);
            if (attempt.Failure.HasValue)
                return RemoteResult<IG3RewardReceiptResponse>.Failed(attempt.Failure.Value);
            var response = attempt.Response!;
            if (response.StatusCode != 200)
                return RemoteResult<IG3RewardReceiptResponse>.Failed(DecodeFailure(response));
            if (!Valid(response))
                return Protocol(response.StatusCode);
            try
            {
                var value = codec.DecodeResponse(response.CopyBody());
                var returned = value is G3RewardReceiptNotFoundResponse missing ? missing.OperationId : value is G3RewardReceiptCompletionResponse completed ? completed.OperationId : Guid.Empty;
                if (returned != operationId.Value)
                    return Protocol(response.StatusCode);
                return RemoteResult<IG3RewardReceiptResponse>.Success(value);
            }
            catch (Exception error)
            {
                sender.LogInvalidResponse(response.StatusCode, error);
                return Protocol(response.StatusCode);
            }
        }
        private bool Valid(HttpResponseData response) => ProtocolResponse.IsValid(response, sender.Configuration.MaximumResponseBytes);

        private RemoteFailure DecodeFailure(HttpResponseData response)
        {
            var mapped = MapFailure(response.StatusCode);
            if (!Valid(response))
                return new RemoteFailure(RemoteFailureKind.Protocol, response.StatusCode);
            try
            {
                var error = errorCodec.Decode<ErrorResponse>(response.CopyBody());
                if (error == null || error.ProtocolVersion != 1 || !ProtocolResponse.Correlates(response, error))
                    return new RemoteFailure(RemoteFailureKind.Protocol, response.StatusCode);
                return mapped;
            }
            catch { return new RemoteFailure(RemoteFailureKind.Protocol, response.StatusCode); }
        }
        private static RemoteFailure MapFailure(int status) => new RemoteFailure(status == 401 ? RemoteFailureKind.Authentication : status == 403 ? RemoteFailureKind.Authorization : status == 404 ? RemoteFailureKind.Protocol : status == 409 ? RemoteFailureKind.Conflict : status == 429 ? RemoteFailureKind.RateLimited : status >= 500 ? RemoteFailureKind.Server : RemoteFailureKind.Validation, status);
        private static RemoteResult<IG3RewardReceiptResponse> Protocol(int? status = null) => RemoteResult<IG3RewardReceiptResponse>.Failed(new RemoteFailure(RemoteFailureKind.Protocol, status));
    }
}
