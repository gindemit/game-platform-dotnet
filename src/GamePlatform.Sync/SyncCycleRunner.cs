using System;
using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Sync.Pull;
using GamePlatform.Sync.Push;

namespace GamePlatform.Sync
{
    /// <summary>
    /// Runs one bounded cycle: push due commands, then pull to the feed boundary. The host owns the loop, its lifetime
    /// and any stream recovery, and waits <see cref="SyncCycleReport.NextDelay"/> between calls. Calls must not overlap.
    /// </summary>
    public sealed class SyncCycleRunner
    {
        private readonly OrderedCommandSender sender;
        private readonly PrivateSyncCoordinator coordinator;
        private readonly SyncRetryBackoff backoff;
        private readonly int maximumPushes;
        private readonly int maximumPullPages;

        public SyncCycleRunner(OrderedCommandSender sender, PrivateSyncCoordinator coordinator, SyncRetryBackoff backoff,
            int maximumPushes = 16, int maximumPullPages = 32)
        {
            this.sender = sender ?? throw new ArgumentNullException(nameof(sender));
            this.coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
            this.backoff = backoff ?? throw new ArgumentNullException(nameof(backoff));
            if (maximumPushes < 1)
                throw new ArgumentOutOfRangeException(nameof(maximumPushes));
            if (maximumPullPages < 1)
                throw new ArgumentOutOfRangeException(nameof(maximumPullPages));
            this.maximumPushes = maximumPushes;
            this.maximumPullPages = maximumPullPages;
        }

        /// <remarks>
        /// A blocked command does not slow the cycle down: it is no longer sent, and pulls still succeed.
        /// A command with an unknown outcome does: the cycles that wait for its lease keep the current backoff step.
        /// </remarks>
        public async Task<SyncCycleReport> RunAsync(CancellationToken cancellationToken)
        {
            var finalized = 0;
            SendCycleReport push;
            do
            {
                push = await sender.RunCycleAsync(cancellationToken).ConfigureAwait(false);
                if (push.Result == SendCycleResult.Finalized)
                    finalized++;
            }
            while (push.Result == SendCycleResult.Finalized && finalized < maximumPushes);

            var pull = PrivateSyncResult.PageApplied;
            for (var page = 0; page < maximumPullPages && pull == PrivateSyncResult.PageApplied; page++)
                pull = await coordinator.PullOnceAsync(cancellationToken).ConfigureAwait(false);

            var pushFailed = push.Result == SendCycleResult.Retryable || push.Result == SendCycleResult.OutcomeUncertain;
            var pullFailure = coordinator.LastFailure;
            var delay = pushFailed || pull == PrivateSyncResult.RemoteFailure
                ? backoff.NextAfterFailure(Longest(pushFailed ? push.Failure : null, pullFailure))
                : push.Result == SendCycleResult.Idle && push.Failure.HasValue ? backoff.NextWithoutProgress() : backoff.NextAfterSuccess();
            return new SyncCycleReport(finalized, push, pull, pullFailure, delay);
        }

        private static TimeSpan? Longest(RemoteFailure? first, RemoteFailure? second)
        {
            var left = first?.RetryAfter;
            var right = second?.RetryAfter;
            return !left.HasValue || right > left ? right : left;
        }
    }
}
