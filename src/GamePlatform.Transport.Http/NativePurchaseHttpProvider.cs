using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;
using GamePlatform.Features.Purchases;
using GamePlatform.Transport.Abstractions;
using GamePlatform.Transport.Http.Internal;

namespace GamePlatform.Transport.Http
{
    /// <summary>Account-bound native purchase transport. It never falls back to a synthetic provider.</summary>
    public sealed class NativePurchaseHttpProvider : INativePurchaseRemote
    {
        private readonly AppId appId;
        private readonly AuthenticatedHttpSender sender;
        private readonly NativePurchaseMessagePackCodec codec = new NativePurchaseMessagePackCodec();
        public NativePurchaseHttpProvider(AppId appId, PlatformUserId accountId, BackendHttpConfiguration configuration,
            IHttpExecutor executor, IAuthSession auth, AuthRefreshCoordinator refresh)
            : this(appId, accountId, new AuthenticatedHttpSender(configuration, executor, auth, refresh, accountId))
        {
        }

        internal NativePurchaseHttpProvider(AppId appId, PlatformUserId accountId, AuthenticatedHttpSender sender)
        {
            if (!appId.IsValid || !accountId.IsValid)
                throw new ArgumentException("A valid app and account are required.");
            this.appId = appId;
            this.sender = sender ?? throw new ArgumentNullException(nameof(sender));
        }

        public async Task<IReadOnlyList<NativeProduct>> ProductsAsync(CancellationToken token) =>
            codec.Products(await PostAsync("products", codec.ProductsRequest(), token).ConfigureAwait(false));
        public async Task<NativeIntentState> CreateIntentAsync(Guid intentKey, string productId, int productVersion, CancellationToken token) =>
            codec.Intent(await PostAsync("intents", codec.IntentRequest(intentKey, productId, productVersion), token).ConfigureAwait(false));
        public async Task<NativeIntentState> SubmitProofAsync(Guid intentId, NativeProof proof, CancellationToken token) =>
            codec.Intent(await PostAsync("proofs", codec.ProofRequest(intentId, proof), token).ConfigureAwait(false));
        public async Task<NativeIntentState> RecoverProofAsync(Guid intentKey, NativeProof proof, CancellationToken token) =>
            codec.Intent(await PostAsync("recover-proof", codec.RecoverProofRequest(intentKey, proof), token).ConfigureAwait(false));
        public async Task<NativeIntentState> StatusAsync(Guid intentId, CancellationToken token) =>
            codec.Intent(await PostAsync("status", codec.StatusRequest(intentId), token).ConfigureAwait(false));
        public async Task<NativeRecoveryPage> RecoveryAsync(Guid? afterIntentId, int limit, CancellationToken token) =>
            codec.Recovery(await PostAsync("recovery", codec.RecoveryRequest(afterIntentId, limit), token).ConfigureAwait(false));
        private async Task<byte[]> PostAsync(string route, byte[] body, CancellationToken token)
        {
            if (body.Length > 65536)
                throw new FormatException("Native request exceeds its bound.");
            var attempt = await sender.SendAsync("POST", "v1/apps/" + appId + "/store/native/" + route, body, false, token).ConfigureAwait(false);
            if (attempt.Failure.HasValue)
            {
                if (attempt.Failure.Value.Kind == RemoteFailureKind.Cancelled)
                    throw new OperationCanceledException(token);
                throw new NativePurchaseRemoteException(attempt.Failure.Value.Kind == RemoteFailureKind.Authentication ? 401 : 0);
            }
            var response = attempt.Response!;
            if (response.StatusCode != 200 && response.StatusCode != 202)
                throw new NativePurchaseRemoteException(response.StatusCode);
            if (!ProtocolResponse.IsValid(response, sender.Configuration.MaximumResponseBytes))
            {
                sender.LogInvalidResponse(response.StatusCode, null);
                throw new FormatException("Invalid native purchase response.");
            }
            return response.CopyBody();
        }
    }
}
