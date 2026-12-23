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
    /// <summary>Account and installation-bound MessagePack stream inspection and recovery.</summary>
    public sealed class CommandStreamRecoveryHttpProvider : ICommandStreamRecoveryRemote
    {
        private readonly AppId appId;
        private readonly Guid installationId;
        private readonly AuthenticatedHttpSender sender;
        private readonly IWireCodec codec;

        public CommandStreamRecoveryHttpProvider(AppId appId, PlatformUserId accountId, Guid installationId,
            BackendHttpConfiguration configuration, IHttpExecutor executor, IWireCodec codec,
            IAuthSession auth, AuthRefreshCoordinator refresh)
            : this(appId, accountId, installationId, new AuthenticatedHttpSender(configuration, executor, auth, refresh, accountId), codec)
        {
        }

        internal CommandStreamRecoveryHttpProvider(AppId appId, PlatformUserId accountId, Guid installationId,
            AuthenticatedHttpSender sender, IWireCodec codec)
        {
            if (!appId.IsValid || !accountId.IsValid || !UuidIdentity.IsValid(installationId))
                throw new ArgumentException("Valid account and installation identities are required.");
            this.sender = sender ?? throw new ArgumentNullException(nameof(sender));
            this.codec = codec ?? throw new ArgumentNullException(nameof(codec));
            this.appId = appId;
            this.installationId = installationId;
        }

        public async Task<RemoteResult<CommandStreamInspection>> InspectAsync(ClientStreamId streamId, CancellationToken cancellationToken)
        {
            if (!streamId.IsValid)
                throw new ArgumentException("A valid stream ID is required.", nameof(streamId));
            byte[] body;
            try
            {
                body = codec.Encode(new RecoveryInspectRequest(streamId.Value, installationId));
            }
            catch { return Failure<CommandStreamInspection>(RemoteFailureKind.Protocol); }
            if (body.Length == 0 || body.Length > 262_144)
                return Failure<CommandStreamInspection>(RemoteFailureKind.Protocol);
            var attempt = await sender.SendAsync("POST", "v1/apps/" + appId + "/sync/streams/" + "inspect", body, false, cancellationToken).ConfigureAwait(false);
            if (attempt.Failure.HasValue)
                return RemoteResult<CommandStreamInspection>.Failed(attempt.Failure.Value);
            var response = attempt.Response!;
            if (response.StatusCode != 200)
                return RemoteResult<CommandStreamInspection>.Failed(DecodeFailure(response, false));
            if (!ProtocolResponse.IsValid(response, sender.Configuration.MaximumResponseBytes))
                return InvalidResponse<CommandStreamInspection>(response, null);
            try
            {
                var value = codec.Decode<RecoveryInspectResponse>(response.CopyBody());
                var state = value.StreamState;
                if (value.ProtocolVersion != 1 || state.ClientStreamId != streamId.Value || state.InstallationId != installationId ||
                    state.FinalizedThrough < 0 || (state.NextSequence.HasValue && state.NextSequence.Value <= 0))
                    return Failure<CommandStreamInspection>(RemoteFailureKind.Protocol, response.StatusCode);
                var status = state.State == "active" ? CommandStreamState.Active :
                    state.State == "retired" ? CommandStreamState.Retired : (CommandStreamState)(-1);
                return RemoteResult<CommandStreamInspection>.Success(new CommandStreamInspection(streamId, installationId,
                    state.FinalizedThrough, state.NextSequence, status, value.InspectionToken, value.ExpiresAt, value.ServerTime));
            }
            catch (Exception error) { return InvalidResponse<CommandStreamInspection>(response, error); }
        }

        public async Task<RemoteResult<CommandStreamRecoveryResult>> RecoverAsync(CommandStreamRecoveryRequest request, CancellationToken cancellationToken)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));
            byte[] body;
            try
            {
                body = codec.Encode(new RecoveryStreamRequest(installationId, request.PriorStreamId.Value,
                    request.NewStreamId.Value, ReasonWireValue(request.Reason), request.RecoveryId,
                    request.InspectionToken, request.ExpectedFinalizedThrough));
            }
            catch { return Failure<CommandStreamRecoveryResult>(RemoteFailureKind.Protocol); }
            if (body.Length == 0 || body.Length > 262_144)
                return Failure<CommandStreamRecoveryResult>(RemoteFailureKind.Protocol);
            var attempt = await sender.SendAsync("POST", "v1/apps/" + appId + "/sync/streams/" + "recover", body, true, cancellationToken).ConfigureAwait(false);
            if (attempt.Failure.HasValue)
                return RemoteResult<CommandStreamRecoveryResult>.Failed(attempt.Failure.Value);
            var response = attempt.Response!;
            if (response.StatusCode != 200)
                return RemoteResult<CommandStreamRecoveryResult>.Failed(DecodeFailure(response, true));
            if (!ProtocolResponse.IsValid(response, sender.Configuration.MaximumResponseBytes))
                return InvalidResponse<CommandStreamRecoveryResult>(response, null);
            try
            {
                var value = codec.Decode<RecoveryStreamResponse>(response.CopyBody());
                if (value.ProtocolVersion != 1 || value.PriorClientStreamId != request.PriorStreamId.Value ||
                    value.NewClientStreamId != request.NewStreamId.Value || value.RecoveryId != request.RecoveryId ||
                    value.NextSequence != 1 || value.PriorFinalizedThrough != request.ExpectedFinalizedThrough)
                    return Failure<CommandStreamRecoveryResult>(RemoteFailureKind.Protocol, response.StatusCode);
                return RemoteResult<CommandStreamRecoveryResult>.Success(new CommandStreamRecoveryResult(
                    request.PriorStreamId, request.NewStreamId, request.RecoveryId, value.PriorFinalizedThrough,
                    value.NextSequence, value.ServerTime));
            }
            catch (Exception error) { return InvalidResponse<CommandStreamRecoveryResult>(response, error); }
        }

        private RemoteFailure DecodeFailure(HttpResponseData response, bool recovery) =>
            ProtocolResponse.ReadSyncFailure(response, sender.Configuration.MaximumResponseBytes, codec, special: error =>
                recovery && response.StatusCode == 409 && error.Category == "conflict" && error.Code == "inspection_expired"
                    ? new RemoteFailure(RemoteFailureKind.InspectionExpired, response.StatusCode)
                    : (RemoteFailure?)null);

        private RemoteResult<T> InvalidResponse<T>(HttpResponseData response, Exception? error)
        {
            sender.LogInvalidResponse(response.StatusCode, error);
            return Failure<T>(RemoteFailureKind.Protocol, response.StatusCode);
        }

        private static string ReasonWireValue(CommandStreamRecoveryReason reason) => reason switch
        {
            CommandStreamRecoveryReason.LocalDatabaseRecreated => "local_database_recreated",
            CommandStreamRecoveryReason.BackupRestored => "backup_restored",
            CommandStreamRecoveryReason.StreamIdentityConflict => "stream_identity_conflict",
            _ => throw new ArgumentOutOfRangeException(nameof(reason))
        };

        private static RemoteResult<T> Failure<T>(RemoteFailureKind kind, int? status = null) =>
            RemoteResult<T>.Failed(new RemoteFailure(kind, status));
    }
}
