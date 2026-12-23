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
    /// MessagePack-only semantic transport for exactly one immutable command.
    /// The caller retains command identity and resolves uncertain delivery through
    /// the existing durable sender and receipt path.
    /// </summary>
    public sealed class CommandPushHttpProvider : ICommandRemote
    {
        private readonly AppId appId;
        private readonly AuthenticatedHttpSender sender;
        private readonly IWireCodec codec;
        private readonly StoreQuestMessagePackCodec? storeQuest;

        public CommandPushHttpProvider(
            AppId appId,
            PlatformUserId accountId,
            BackendHttpConfiguration configuration,
            IHttpExecutor executor,
            IWireCodec codec,
            IAuthSession auth,
            AuthRefreshCoordinator refresh)
            : this(appId, accountId, new AuthenticatedHttpSender(configuration, executor, auth, refresh, accountId), codec, new StoreQuestCapability(false))
        {
        }

        internal CommandPushHttpProvider(AppId appId, PlatformUserId accountId, AuthenticatedHttpSender sender, IWireCodec codec,
            StoreQuestCapability storeQuest)
        {
            if (!appId.IsValid)
                throw new ArgumentException("A valid app ID is required.", nameof(appId));
            if (!accountId.IsValid)
                throw new ArgumentException("A valid account ID is required.", nameof(accountId));
            this.sender = sender ?? throw new ArgumentNullException(nameof(sender));
            this.codec = codec ?? throw new ArgumentNullException(nameof(codec));
            this.appId = appId;
            this.storeQuest = (storeQuest ?? throw new ArgumentNullException(nameof(storeQuest))).Codec;
        }

        public async Task<RemoteResult<RemoteCommandOutcome>> SendAsync(RemoteCommand command, CancellationToken cancellationToken)
        {
            if (command == null)
                throw new ArgumentNullException(nameof(command));
            if (!TryCreateRequest(command, out var request))
                return ProtocolFailure();
            var storeQuestKind = IsStoreQuestKind(command.OperationKind);

            byte[] body;
            try
            {
                body = storeQuestKind ? storeQuest!.EncodePushRequest(request) : codec.Encode(request);
            }
            catch { return ProtocolFailure(); }
            if (body.Length == 0 || body.Length > 262_144)
                return ProtocolFailure();

            var attempt = await sender.SendAsync("POST", "v1/apps/" + appId + "/sync/push", body, true, cancellationToken).ConfigureAwait(false);
            if (attempt.Failure.HasValue)
                return RemoteResult<RemoteCommandOutcome>.Failed(attempt.Failure.Value);
            var response = attempt.Response!;
            if (response.StatusCode != 200)
                return RemoteResult<RemoteCommandOutcome>.Failed(DecodeFailure(response));
            if (!ProtocolResponse.IsValid(response, sender.Configuration.MaximumResponseBytes))
                return InvalidResponse(response, null);

            PushResponse value;
            try
            {
                value = storeQuestKind ? storeQuest!.DecodePushResponse(response.CopyBody()) : codec.Decode<PushResponse>(response.CopyBody());
            }
            catch (Exception error) { return InvalidResponse(response, error); }
            if (value == null || value.ProtocolVersion != 1 || value.ClientStreamId != command.StreamId.Value ||
                value.OperationResults == null || value.OperationResults.Count != 1 || value.FinalizedThrough < 0 ||
                value.ServerTime < 0 || value.ServerTime > 253_402_300_799_999L)
                return ProtocolFailure(response.StatusCode);

            try
            {
                return MapResult(command, value, response);
            }
            catch (Exception error) { return InvalidResponse(response, error); }
        }

        private bool TryCreateRequest(RemoteCommand command, out PushRequest request)
        {
            request = null!;
            if (command.SchemaVersion != 1 || command.FingerprintVersion != 1 || command.Fingerprint.Length != 32)
                return false;
            var semanticBody = command.SemanticBody;
            if (semanticBody.Length == 0 || semanticBody.Length > 262_144)
                return false;

            IPushPayload payload;
            try
            {
                switch (command.OperationKind)
                {
                    case "profile.patch":
                        payload = codec.Decode<ProfilePatchCommand>(semanticBody);
                        break;
                    case "gameplay.session.completed":
                        payload = codec.Decode<GameplayCompletionCommand>(semanticBody);
                        break;
                    case "store.offer.purchase" when storeQuest != null:
                        payload = storeQuest.DecodePurchaseCommand(semanticBody);
                        break;
                    case "quest.claim" when storeQuest != null:
                        payload = storeQuest.DecodeClaimCommand(semanticBody);
                        break;
                    case "daily.claim" when storeQuest != null:
                        payload = storeQuest.DecodeDailyClaimCommand(semanticBody);
                        break;
                    default:
                        return false;
                }
                if (payload == null)
                    return false;
                request = new PushRequest(command.StreamId.Value, new[]
                {
                    new PushOperation(command.OperationId.Value, command.InstallationId, command.Sequence,
                        command.OperationKind, command.ClientCreatedAt, payload)
                });
                return true;
            }
            catch { return false; }
        }

        private RemoteResult<RemoteCommandOutcome> MapResult(RemoteCommand command, PushResponse response, HttpResponseData httpResponse)
        {
            var result = response.OperationResults[0];
            if (result == null)
                return ProtocolFailure(httpResponse.StatusCode);
            switch (result)
            {
                case PushAccepted accepted when Matches(command, accepted.OperationId, accepted.Sequence) &&
                    response.FinalizedThrough >= command.Sequence && accepted.FeedRevision >= 0 &&
                    IsExpectedAcceptedResult(command, accepted.Result):
                    return Terminal(command, RemoteCommandStatus.Accepted, accepted, httpResponse.StatusCode);

                case PushTerminalRejected rejected when Matches(command, rejected.OperationId, rejected.Sequence) &&
                    response.FinalizedThrough >= command.Sequence && rejected.Error != null && !rejected.Error.Retryable:
                    return Terminal(command, RemoteCommandStatus.TerminalRejected, rejected, httpResponse.StatusCode);

                case PushRetryable retryable when Matches(command, retryable.OperationId, retryable.Sequence) &&
                    response.FinalizedThrough < command.Sequence && retryable.Error != null && retryable.Error.Retryable:
                    return Retryable(retryable.Error, httpResponse);

                case PushWaiting waiting when Matches(command, waiting.OperationId, waiting.Sequence) &&
                    response.FinalizedThrough < command.Sequence && waiting.ExpectedSequence > 0:
                    return RemoteResult<RemoteCommandOutcome>.Failed(new RemoteFailure(RemoteFailureKind.Conflict, httpResponse.StatusCode));

                case PushUpgradeRequired upgrade when Matches(command, upgrade.OperationId, upgrade.Sequence) &&
                    response.FinalizedThrough < command.Sequence && upgrade.MinimumProtocolVersion >= 2 &&
                    upgrade.Error != null && !upgrade.Error.Retryable:
                    return RemoteResult<RemoteCommandOutcome>.Failed(new RemoteFailure(RemoteFailureKind.UpgradeRequired, httpResponse.StatusCode));

                default:
                    return ProtocolFailure(httpResponse.StatusCode);
            }
        }

        private RemoteResult<RemoteCommandOutcome> Terminal(RemoteCommand command, RemoteCommandStatus status, IPushResult result, int statusCode)
        {
            byte[] terminal;
            try
            {
                terminal = IsStoreQuestKind(command.OperationKind) ? storeQuest!.EncodeResult(result) : codec.Encode(result);
            }
            catch { return ProtocolFailure(statusCode); }
            if (terminal.Length == 0 || terminal.Length > 65_536)
                return ProtocolFailure(statusCode);
            return RemoteResult<RemoteCommandOutcome>.Success(new RemoteCommandOutcome(status, terminal));
        }

        private RemoteResult<RemoteCommandOutcome> Retryable(CommonError error, HttpResponseData response)
        {
            if (!TryRetryAfter(error, response, out var retryAfter))
                return ProtocolFailure(response.StatusCode);
            return RemoteResult<RemoteCommandOutcome>.Failed(new RemoteFailure(ProtocolResponse.FromCategory(error.Category), response.StatusCode, retryAfter, error.Retryable));
        }

        private RemoteResult<RemoteCommandOutcome> InvalidResponse(HttpResponseData response, Exception? error)
        {
            sender.LogInvalidResponse(response.StatusCode, error);
            return ProtocolFailure(response.StatusCode);
        }

        /// <summary>A retry delay that contradicts its header makes the whole error untrustworthy.</summary>
        private RemoteFailure DecodeFailure(HttpResponseData response) =>
            ProtocolResponse.ReadSyncFailure(response, sender.Configuration.MaximumResponseBytes, codec, special: error =>
                TryRetryAfter(error, response, out var retryAfter)
                    ? new RemoteFailure(ProtocolResponse.FromCategory(error.Category), response.StatusCode, retryAfter, error.Retryable)
                    : new RemoteFailure(RemoteFailureKind.Protocol, response.StatusCode));

        private static bool Matches(RemoteCommand command, Guid operationId, long sequence) =>
            operationId == command.OperationId.Value && sequence == command.Sequence;

        private bool IsExpectedAcceptedResult(RemoteCommand command, IPushAcceptedResult result)
        {
            var operationKind = command.OperationKind;
            if (IsStoreQuestKind(operationKind))
                return StoreQuestResultBinding.Matches(storeQuest!, command, result);
            return (operationKind == "profile.patch" && result is PushProfileUpdatedResult profile && profile.ProfileRevision >= 0) ||
                (operationKind == "gameplay.session.completed" && result is PushGameplayCompletionRecordedResult);
        }

        private bool IsStoreQuestKind(string operationKind) =>
            storeQuest != null && (operationKind == "store.offer.purchase" || operationKind == "quest.claim" || operationKind == "daily.claim");

        private static bool TryRetryAfter(CommonError error, HttpResponseData response, out TimeSpan? retryAfter)
        {
            retryAfter = null;
            var hasHeader = response.TryGetHeader("Retry-After", out var retryAfterHeader);
            long? headerMilliseconds = null;
            if (hasHeader)
            {
                if (!int.TryParse(retryAfterHeader, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds < 0 || seconds > 86_400)
                    return false;
                headerMilliseconds = checked((long)seconds * 1000);
            }

            if (error.RetryAfterMilliseconds.IsPresent)
            {
                var milliseconds = error.RetryAfterMilliseconds.Value;
                if (milliseconds < 0 || milliseconds > 86_400_000)
                    return false;
                if (headerMilliseconds.HasValue && headerMilliseconds.Value != checked(((long)milliseconds + 999) / 1000 * 1000))
                    return false;
                retryAfter = TimeSpan.FromMilliseconds(milliseconds);
            }
            else if (headerMilliseconds.HasValue)
            {
                retryAfter = TimeSpan.FromMilliseconds(headerMilliseconds.Value);
            }

            return error.Category != "rate_limit" || hasHeader;
        }

        private static RemoteResult<RemoteCommandOutcome> ProtocolFailure(int? status = null) =>
            RemoteResult<RemoteCommandOutcome>.Failed(new RemoteFailure(RemoteFailureKind.Protocol, status));
    }
}
