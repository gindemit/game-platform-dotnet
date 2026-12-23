using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;
using GamePlatform.Diagnostics.Abstractions;
using GamePlatform.Storage.Abstractions.Outbox;

namespace GamePlatform.Sync.Push
{
    /// <summary>Sends the next contiguous durable command and records only outcomes the server confirmed.</summary>
    /// <remarks>
    /// A command the server refuses permanently cannot be finalized or skipped locally: the server still expects its
    /// sequence, so later commands would wait forever. It therefore stays pending in the outbox, where stream recovery
    /// can still read it, and this instance stops sending it. A new instance, or <see cref="AllowBlockedRetry"/>,
    /// gives it another attempt.
    /// </remarks>
    public sealed class OrderedCommandSender
    {
        private const long LeaseMilliseconds = 30_000;
        private readonly ICommandDeliveryStore store;
        private readonly ICommandRemote remote;
        private readonly Func<long> now;
        private readonly IAppLog log;
        private readonly SemaphoreSlim single = new SemaphoreSlim(1, 1);
        private BlockedCommand? blocked;
        // The last unknown outcome; its command cannot be leased again before the lease ends.
        private SendCycleReport? uncertain;
        private long uncertainUntil;

        public OrderedCommandSender(ICommandDeliveryStore store, ICommandRemote remote, Func<long> nowMilliseconds)
            : this(store, remote, nowMilliseconds, NullAppLog.Instance)
        {
        }

        public OrderedCommandSender(ICommandDeliveryStore store, ICommandRemote remote, Func<long> nowMilliseconds, IAppLog log)
        {
            this.store = store ?? throw new ArgumentNullException(nameof(store));
            this.remote = remote ?? throw new ArgumentNullException(nameof(remote));
            now = nowMilliseconds ?? throw new ArgumentNullException(nameof(nowMilliseconds));
            this.log = log ?? throw new ArgumentNullException(nameof(log));
        }

        /// <summary>Runs one cycle and reports only its result, never <see cref="SendCycleResult.Blocked"/>.</summary>
        public async Task<SendCycleResult> RunOnceAsync(CancellationToken cancellationToken)
        {
            var report = await RunCycleAsync(cancellationToken).ConfigureAwait(false);
            return report.Result == SendCycleResult.Finalized || report.Result == SendCycleResult.Idle
                ? report.Result : OriginalResult(report.Failure!.Value.Kind);
        }

        /// <summary>Runs one cycle and reports the command and the remote failure behind its result.</summary>
        public async Task<SendCycleReport> RunCycleAsync(CancellationToken cancellationToken)
        {
            await single.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var time = now();
                var leased = await store.LeaseNextAsync(time, LeaseMilliseconds, cancellationToken).ConfigureAwait(false);
                if (leased == null)
                    return uncertain != null && time < uncertainUntil
                        ? new SendCycleReport(SendCycleResult.Idle, uncertain.OperationId, uncertain.Sequence, uncertain.Failure)
                        : SendCycleReport.Idle;
                uncertain = null;
                uncertainUntil = time + LeaseMilliseconds;
                var known = Volatile.Read(ref blocked);
                if (known != null && known.Matches(leased))
                    return await ReleaseAsync(leased, SendCycleResult.Blocked, known.Failure).ConfigureAwait(false);

                RemoteResult<RemoteCommandOutcome> sent;
                try
                {
                    sent = await remote.SendAsync(ToRemote(leased), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    var unknown = new RemoteFailure(RemoteFailureKind.OutcomeUncertain);
                    LogFailure(leased, SendCycleResult.OutcomeUncertain, unknown, error);
                    return uncertain = Report(leased, SendCycleResult.OutcomeUncertain, unknown);
                }
                if (sent.IsSuccess)
                {
                    var outcome = sent.Value!;
                    await store.FinalizeAsync(
                        leased.OperationId,
                        leased.Sequence,
                        outcome.Status == RemoteCommandStatus.Accepted ? CommandTerminalOutcome.Accepted : CommandTerminalOutcome.Rejected,
                        outcome.Result,
                        CancellationToken.None).ConfigureAwait(false);
                    return Report(leased, SendCycleResult.Finalized, null);
                }

                var result = Classify(sent.Failure);
                LogFailure(leased, result, sent.Failure, null);
                if (result == SendCycleResult.OutcomeUncertain)
                    return uncertain = Report(leased, result, sent.Failure);
                if (result == SendCycleResult.Blocked)
                    Volatile.Write(ref blocked, new BlockedCommand(leased, sent.Failure));
                return await ReleaseAsync(leased, result, sent.Failure).ConfigureAwait(false);
            }
            finally
            {
                single.Release();
            }
        }

        /// <summary>Lets the next cycle send a blocked command again, for example after an account or server change.</summary>
        public void AllowBlockedRetry() => Volatile.Write(ref blocked, null);

        private static SendCycleResult Classify(RemoteFailure failure)
        {
            switch (failure.Kind)
            {
                case RemoteFailureKind.Cancelled:
                case RemoteFailureKind.NotSent:
                case RemoteFailureKind.Authentication:
                case RemoteFailureKind.Authorization:
                case RemoteFailureKind.RateLimited:
                case RemoteFailureKind.Dependency:
                    return SendCycleResult.Retryable;
                case RemoteFailureKind.UpgradeRequired:
                    return SendCycleResult.Blocked;
                case RemoteFailureKind.Server:
                case RemoteFailureKind.OutcomeUncertain:
                    return SendCycleResult.OutcomeUncertain;
                case RemoteFailureKind.Protocol when !failure.StatusCode.HasValue:
                    // The command could not be encoded, so nothing was sent and nothing ever will be.
                    return SendCycleResult.Blocked;
            }
            // Only the backend's own final word on this request blocks the stream. A gateway page has no protocol
            // error; 405, 406 and 415 concern the route and headers every command shares; 413 cannot come from the
            // backend, whose limit equals the one enforced before sending.
            if (failure.StatusCode == 400 || failure.StatusCode == 409)
                return failure.Retryable == false ? SendCycleResult.Blocked : SendCycleResult.Retryable;
            return failure.Retryable == true || failure.Kind == RemoteFailureKind.Validation
                ? SendCycleResult.Retryable : SendCycleResult.OutcomeUncertain;
        }

        /// <summary>The results RunOnceAsync has always given, by failure kind alone.</summary>
        private static SendCycleResult OriginalResult(RemoteFailureKind kind)
        {
            switch (kind)
            {
                case RemoteFailureKind.NotSent:
                case RemoteFailureKind.Authentication:
                case RemoteFailureKind.Authorization:
                case RemoteFailureKind.Validation:
                case RemoteFailureKind.RateLimited:
                case RemoteFailureKind.Dependency:
                    return SendCycleResult.Retryable;
                default:
                    return SendCycleResult.OutcomeUncertain;
            }
        }

        private async Task<SendCycleReport> ReleaseAsync(LeasedCommand leased, SendCycleResult result, RemoteFailure failure)
        {
            await store.ReleaseAsync(leased.OperationId, leased.Sequence, CancellationToken.None).ConfigureAwait(false);
            return Report(leased, result, failure);
        }

        private static SendCycleReport Report(LeasedCommand leased, SendCycleResult result, RemoteFailure? failure) =>
            new SendCycleReport(result, leased.OperationId, leased.Sequence, failure);

        private void LogFailure(LeasedCommand leased, SendCycleResult result, RemoteFailure failure, Exception? error) =>
            log.Write(result == SendCycleResult.Blocked ? AppLogLevel.Error : AppLogLevel.Warning,
                result == SendCycleResult.Blocked ? "sync.push.blocked" : "sync.push.failed",
                new Dictionary<string, object?>
                {
                    ["sequence"] = leased.Sequence,
                    ["errorCode"] = (int)failure.Kind,
                    ["statusCode"] = failure.StatusCode,
                    ["retryable"] = result != SendCycleResult.Blocked,
                    ["exceptionType"] = error?.GetType()
                });

        private static RemoteCommand ToRemote(LeasedCommand leased) => new RemoteCommand(
            leased.OperationId,
            leased.StreamId,
            leased.InstallationId,
            leased.Sequence,
            leased.OperationKind,
            leased.SchemaVersion,
            leased.FingerprintVersion,
            leased.ClientCreatedAt,
            leased.CopyBody(),
            leased.CopyFingerprint());

        /// <summary>Stream and sequence are part of the identity, so a command replayed after recovery is sent again.</summary>
        private sealed class BlockedCommand
        {
            private readonly OperationId operationId;
            private readonly ClientStreamId streamId;
            private readonly long sequence;

            public BlockedCommand(LeasedCommand command, RemoteFailure failure)
            {
                operationId = command.OperationId;
                streamId = command.StreamId;
                sequence = command.Sequence;
                Failure = failure;
            }

            public RemoteFailure Failure { get; }

            public bool Matches(LeasedCommand command) =>
                command.OperationId == operationId && command.StreamId == streamId && command.Sequence == sequence;
        }
    }
}
