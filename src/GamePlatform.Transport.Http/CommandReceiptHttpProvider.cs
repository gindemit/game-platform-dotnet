using System;
using System.Collections.Generic;
using System.Globalization;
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
    /// <summary>
    /// Portable semantic lookup for a retained terminal command receipt. This
    /// provider is read-only and does not register a production transport.
    /// </summary>
    public sealed class CommandReceiptHttpProvider : ICommandReceiptRemote
    {
        private readonly AppId appId;
        private readonly Guid installationId;
        private readonly AuthenticatedHttpSender sender;
        private readonly IWireCodec codec;
        private readonly string mediaType;
        private readonly StoreQuestMessagePackCodec? storeQuest;

        public CommandReceiptHttpProvider(
            AppId appId,
            PlatformUserId accountId,
            Guid installationId,
            BackendHttpConfiguration configuration,
            IHttpExecutor executor,
            IWireCodec codec,
            IAuthSession auth,
            AuthRefreshCoordinator refresh,
            BackendWireRepresentation representation = BackendWireRepresentation.MessagePack)
            : this(appId, accountId, installationId,
                new AuthenticatedHttpSender(configuration, executor, auth, refresh, accountId, null, PrivateSyncHttpProvider.MediaTypeOf(representation)),
                codec, representation, new StoreQuestCapability(false))
        {
        }

        internal CommandReceiptHttpProvider(AppId appId, PlatformUserId accountId, Guid installationId, AuthenticatedHttpSender sender, IWireCodec codec,
            BackendWireRepresentation representation,
            StoreQuestCapability storeQuest)
        {
            if (!appId.IsValid)
                throw new ArgumentException("A valid app ID is required.", nameof(appId));
            if (!accountId.IsValid)
                throw new ArgumentException("A valid account ID is required.", nameof(accountId));
            if (installationId == Guid.Empty)
                throw new ArgumentException("A valid installation ID is required.", nameof(installationId));
            this.sender = sender ?? throw new ArgumentNullException(nameof(sender));
            this.codec = codec ?? throw new ArgumentNullException(nameof(codec));
            this.appId = appId;
            this.installationId = installationId;
            if (storeQuest == null)
                throw new ArgumentNullException(nameof(storeQuest));
            if (storeQuest.Enabled && representation != BackendWireRepresentation.MessagePack)
                throw new ArgumentException("The store/quest receipt superset is MessagePack only.", nameof(representation));
            this.storeQuest = storeQuest.Codec;
            mediaType = PrivateSyncHttpProvider.MediaTypeOf(representation);
        }

        public async Task<RemoteResult<RemoteCommandReceipt>> LookupAsync(RemoteCommand command, CancellationToken cancellationToken)
        {
            if (command == null)
                throw new ArgumentNullException(nameof(command));
            var fingerprint = command.Fingerprint;
            if (command.FingerprintVersion != 1 || fingerprint.Length != 32)
                return ProtocolFailure();

            byte[] body;
            try
            {
                body = codec.Encode(new RecoveryReceiptRequest(
                    command.StreamId.Value,
                    command.OperationId.Value,
                    installationId,
                    command.Sequence,
                    Hex(fingerprint)));
            }
            catch { return ProtocolFailure(); }
            if (body.Length == 0 || body.Length > 262_144)
                return ProtocolFailure();

            var attempt = await sender.SendAsync("POST", "v1/apps/" + appId + "/sync/receipts/lookup", body, false, cancellationToken).ConfigureAwait(false);
            if (attempt.Failure.HasValue)
                return RemoteResult<RemoteCommandReceipt>.Failed(attempt.Failure.Value);
            var response = attempt.Response!;
            if (response.StatusCode != 200)
                return RemoteResult<RemoteCommandReceipt>.Failed(ProtocolResponse.ReadSyncFailure(response, sender.Configuration.MaximumResponseBytes, codec, mediaType));
            if (!ProtocolResponse.IsValid(response, sender.Configuration.MaximumResponseBytes, mediaType))
                return InvalidResponse(response, null);

            RecoveryReceiptResponse value;
            try
            {
                value = storeQuest != null ? storeQuest.DecodeReceiptResponse(response.CopyBody()) : codec.Decode<RecoveryReceiptResponse>(response.CopyBody());
            }
            catch (Exception error) { return InvalidResponse(response, error); }
            try
            {
                if (value == null || value.ProtocolVersion != 1 || value.ClientStreamId != command.StreamId.Value ||
                    value.OperationId != command.OperationId.Value || value.ServerTime < 0 || value.ServerTime > 253_402_300_799_999L ||
                    value.ObservedFinalizedThrough < 0)
                    return ProtocolFailure(response.StatusCode);

                if (!value.Found)
                {
                    if (value.Result != null || value.ObservedFinalizedThrough >= command.Sequence)
                        return ProtocolFailure(response.StatusCode);
                    return RemoteResult<RemoteCommandReceipt>.Success(new RemoteCommandReceipt(false, null, value.ObservedFinalizedThrough));
                }

                if (value.Result == null || value.ObservedFinalizedThrough < command.Sequence)
                    return ProtocolFailure(response.StatusCode);
                RemoteCommandStatus status;
                switch (value.Result)
                {
                    case PushAccepted accepted when accepted.OperationId == command.OperationId.Value && accepted.Sequence == command.Sequence && accepted.FeedRevision >= 0 &&
                        (IsStoreQuestKind(command.OperationKind) ? StoreQuestResultBinding.Matches(storeQuest!, command, accepted.Result) : !StoreQuestResultBinding.IsStoreQuestResult(accepted.Result)):
                        status = RemoteCommandStatus.Accepted;
                        break;
                    case PushTerminalRejected rejected when rejected.OperationId == command.OperationId.Value && rejected.Sequence == command.Sequence && !rejected.Error.Retryable:
                        status = RemoteCommandStatus.TerminalRejected;
                        break;
                    default:
                        return ProtocolFailure(response.StatusCode);
                }

                byte[] terminalResult;
                try
                {
                    terminalResult = EncodeTerminal(command, value.Result);
                }
                catch (Exception error) { return InvalidResponse(response, error); }
                if (terminalResult.Length == 0 || terminalResult.Length > 65_536)
                    return ProtocolFailure(response.StatusCode);
                var outcome = new RemoteCommandOutcome(status, terminalResult);
                return RemoteResult<RemoteCommandReceipt>.Success(new RemoteCommandReceipt(true, outcome, value.ObservedFinalizedThrough));
            }
            catch (Exception error) { return InvalidResponse(response, error); }
        }

        private byte[] EncodeTerminal(RemoteCommand command, IPushFinalResult result)
        {
            if (IsStoreQuestKind(command.OperationKind))
                return storeQuest!.EncodeResult((IPushResult)result);
            return result is PushAccepted accepted ? codec.Encode(accepted) : codec.Encode((PushTerminalRejected)result);
        }

        private bool IsStoreQuestKind(string operationKind) =>
            storeQuest != null && (operationKind == "store.offer.purchase" || operationKind == "quest.claim" || operationKind == "daily.claim");

        private RemoteResult<RemoteCommandReceipt> InvalidResponse(HttpResponseData response, Exception? error)
        {
            sender.LogInvalidResponse(response.StatusCode, error);
            return ProtocolFailure(response.StatusCode);
        }

        private static string Hex(byte[] bytes)
        {
            var chars = new char[bytes.Length * 2];
            const string alphabet = "0123456789abcdef";
            for (var i = 0; i < bytes.Length; i++)
            {
                chars[i * 2] = alphabet[bytes[i] >> 4];
                chars[i * 2 + 1] = alphabet[bytes[i] & 15];
            }
            return new string(chars);
        }

        private static RemoteResult<RemoteCommandReceipt> ProtocolFailure(int? status = null) =>
            RemoteResult<RemoteCommandReceipt>.Failed(new RemoteFailure(RemoteFailureKind.Protocol, status));
    }
}
