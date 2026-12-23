using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;
using GamePlatform.Transport.Abstractions;
using GamePlatform.Transport.Http.Internal;
using GamePlatform.Wire.Contracts;

namespace GamePlatform.Transport.Http
{
    public sealed class ProvisioningHttpProvider : IProvisioningRemote
    {
        public const string MediaType = "application/vnd.gindemit.platform.v1+msgpack";
        private readonly AuthenticatedHttpSender sender;
        private readonly IWireCodec codec;
        private readonly IAuthSession auth;

        public ProvisioningHttpProvider(BackendHttpConfiguration configuration, IHttpExecutor executor, IWireCodec codec, IAuthSession auth, AuthRefreshCoordinator refresh)
            : this(new AuthenticatedHttpSender(configuration, executor, auth, refresh, null), codec, auth)
        {
        }

        internal ProvisioningHttpProvider(AuthenticatedHttpSender sender, IWireCodec codec, IAuthSession auth)
        {
            this.sender = sender ?? throw new ArgumentNullException(nameof(sender));
            this.codec = codec ?? throw new ArgumentNullException(nameof(codec));
            this.auth = auth ?? throw new ArgumentNullException(nameof(auth));
        }

        public async Task<RemoteResult<ProvisioningSnapshot>> ProvisionAsync(AppId appId, Guid installationId, ClientStreamId streamId, CancellationToken cancellationToken)
        {
            if (!appId.IsValid)
                throw new ArgumentException("A valid app ID is required.", nameof(appId));
            if (installationId == Guid.Empty)
                throw new ArgumentException("A valid installation ID is required.", nameof(installationId));
            if (!streamId.IsValid)
                throw new ArgumentException("A valid stream ID is required.", nameof(streamId));
            var request = new ProvisionRequest(installationId, streamId.Value);
            byte[] body;
            try
            {
                body = codec.Encode(request);
            }
            catch { return RemoteResult<ProvisioningSnapshot>.Failed(new RemoteFailure(RemoteFailureKind.Protocol)); }
            if (body.Length == 0 || body.Length > 262_144)
                return RemoteResult<ProvisioningSnapshot>.Failed(new RemoteFailure(RemoteFailureKind.Protocol));

            AccessTokenSnapshot token;
            try
            {
                token = await auth.GetAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return RemoteResult<ProvisioningSnapshot>.Failed(new RemoteFailure(RemoteFailureKind.Cancelled)); }

            var attempt = await sender.SendWithTokenAsync("POST", "v1/apps/" + appId + "/provision", body, true, token, cancellationToken).ConfigureAwait(false);
            return attempt.Failure.HasValue
                ? RemoteResult<ProvisioningSnapshot>.Failed(attempt.Failure.Value)
                : Decode(appId, request, attempt.Response!);
        }

        private RemoteResult<ProvisioningSnapshot> Decode(AppId appId, ProvisionRequest request, HttpResponseData response)
        {
            if (response.StatusCode != 200)
                return RemoteResult<ProvisioningSnapshot>.Failed(MapStatus(response));
            if (!ProtocolResponse.IsValid(response, sender.Configuration.MaximumResponseBytes))
                return InvalidResponse(response, null);
            ProvisionResponse value;
            try
            {
                value = codec.Decode<ProvisionResponse>(response.CopyBody());
            }
            catch (Exception error) { return InvalidResponse(response, error); }
            if (value == null || value.ProtocolVersion != 1 || value.Membership.AppId != appId.Value || value.ClientStreamId != request.ClientStreamId || value.NextSequence <= 0)
                return RemoteResult<ProvisioningSnapshot>.Failed(new RemoteFailure(RemoteFailureKind.Protocol, response.StatusCode));
            try
            {
                return RemoteResult<ProvisioningSnapshot>.Success(new ProvisioningSnapshot(
                    new PlatformUserId(value.Account.PlatformUserId), appId, value.Membership.Status,
                    new ClientStreamId(value.ClientStreamId), value.NextSequence, value.ServerTime));
            }
            catch (Exception error) { return InvalidResponse(response, error); }
        }

        private RemoteResult<ProvisioningSnapshot> InvalidResponse(HttpResponseData response, Exception? error)
        {
            sender.LogInvalidResponse(response.StatusCode, error);
            return RemoteResult<ProvisioningSnapshot>.Failed(new RemoteFailure(RemoteFailureKind.Protocol, response.StatusCode));
        }

        private static RemoteFailure MapStatus(HttpResponseData response)
        {
            var kind = response.StatusCode == 401 ? RemoteFailureKind.Authentication : response.StatusCode == 403 ? RemoteFailureKind.Authorization :
                response.StatusCode == 400 || response.StatusCode == 413 || response.StatusCode == 415 || response.StatusCode == 406 ? RemoteFailureKind.Validation :
                response.StatusCode == 409 ? RemoteFailureKind.Conflict : response.StatusCode == 429 ? RemoteFailureKind.RateLimited :
                response.StatusCode == 502 || response.StatusCode == 503 || response.StatusCode == 504 ? RemoteFailureKind.Dependency :
                response.StatusCode >= 500 ? RemoteFailureKind.Server : RemoteFailureKind.Protocol;
            return new RemoteFailure(kind, response.StatusCode, ProtocolResponse.RetryAfter(response));
        }
    }
}
