using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;
using GamePlatform.Storage.Abstractions.Outbox;
using GamePlatform.Storage.Abstractions.Sync;
using GamePlatform.Sync;
using GamePlatform.Sync.Pull;
using GamePlatform.Sync.Push;

namespace GamePlatform.Tests.Sync
{
    public sealed class SyncCycleRunnerTests
    {
        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
        private static readonly ClientStreamId Stream = new ClientStreamId(Guid.Parse("0199f9a0-1111-7777-8888-999999999999"));

        [Fact]
        public void BackoffDoublesUpToItsMaximumAndResetsAfterSuccess()
        {
            var backoff = new SyncRetryBackoff(Interval, TimeSpan.FromSeconds(100), () => 0.5);

            Assert.Equal(TimeSpan.FromSeconds(30), backoff.NextAfterFailure(null));
            Assert.Equal(TimeSpan.FromSeconds(60), backoff.NextAfterFailure(null));
            Assert.Equal(TimeSpan.FromSeconds(100), backoff.NextAfterFailure(null));
            Assert.Equal(TimeSpan.FromSeconds(100), backoff.NextAfterFailure(null));
            Assert.Equal(Interval, backoff.NextAfterSuccess());
            Assert.Equal(TimeSpan.FromSeconds(30), backoff.NextAfterFailure(null));
        }

        [Theory]
        [InlineData(0.0, 24)]
        [InlineData(1.0, 36)]
        public void BackoffJitterStaysWithinTwentyPercent(double random, int seconds) =>
            Assert.Equal(TimeSpan.FromSeconds(seconds), new SyncRetryBackoff(Interval, Interval, () => random).NextAfterFailure(null));

        [Fact]
        public void BackoffNeverUndercutsTheServersRetryAfter()
        {
            var backoff = new SyncRetryBackoff(Interval, Interval, () => 0.5);
            Assert.Equal(TimeSpan.FromMinutes(10), backoff.NextAfterFailure(TimeSpan.FromMinutes(10)));
            Assert.Equal(Interval, backoff.NextAfterFailure(TimeSpan.FromSeconds(1)));
        }

        [Fact]
        public async Task CycleDrainsPushesThenPullsToTheBoundary()
        {
            var server = new Server { Pages = 3 };
            var report = await Runner(server, commands: 2).RunAsync(CancellationToken.None);

            Assert.Equal(2, report.FinalizedCommands);
            Assert.Equal(SendCycleResult.Idle, report.Push.Result);
            Assert.Equal(PrivateSyncResult.BoundaryComplete, report.Pull);
            Assert.Equal(3, server.Pulls);
            Assert.Equal(Interval, report.NextDelay);
        }

        [Fact]
        public async Task CycleStopsAtItsPushAndPageLimits()
        {
            var server = new Server { Pages = 100 };
            var report = await Runner(server, commands: 10, maximumPushes: 4, maximumPullPages: 5).RunAsync(CancellationToken.None);

            Assert.Equal(4, report.FinalizedCommands);
            Assert.Equal(PrivateSyncResult.PageApplied, report.Pull);
            Assert.Equal(5, server.Pulls);
        }

        [Fact]
        public async Task CycleWaitsForTheLongestRetryAfterAndReportsBothCauses()
        {
            var server = new Server
            {
                PushFailure = new RemoteFailure(RemoteFailureKind.RateLimited, 429, TimeSpan.FromMinutes(5)),
                PullFailure = new RemoteFailure(RemoteFailureKind.Dependency, 503, TimeSpan.FromMinutes(2))
            };
            var report = await Runner(server, commands: 1).RunAsync(CancellationToken.None);

            Assert.Equal(RemoteFailureKind.RateLimited, report.Push.Failure!.Value.Kind);
            Assert.Equal(PrivateSyncResult.RemoteFailure, report.Pull);
            Assert.Equal(503, report.PullFailure!.Value.StatusCode);
            Assert.Equal(TimeSpan.FromMinutes(5), report.NextDelay);
        }

        [Fact]
        public async Task BlockedCommandKeepsPullingAtTheNormalInterval()
        {
            var server = new Server { Pages = 1, PushFailure = new RemoteFailure(RemoteFailureKind.Validation, 400, null, false) };
            var runner = Runner(server, commands: 1);

            for (var cycle = 0; cycle < 3; cycle++)
            {
                var report = await runner.RunAsync(CancellationToken.None);
                Assert.Equal(SendCycleResult.Blocked, report.Push.Result);
                Assert.Equal(PrivateSyncResult.BoundaryComplete, report.Pull);
                Assert.Null(report.PullFailure);
                Assert.Equal(Interval, report.NextDelay);
            }
            Assert.Equal(1, server.Pushes);
            Assert.Equal(3, server.Pulls);
        }

        [Fact]
        public async Task BackoffGrowsAcrossTheIdleCyclesOfAnUncertainLease()
        {
            var server = new Server { Pages = 1, PushFailure = new RemoteFailure(RemoteFailureKind.Server, 500) };
            long now = 100;
            // The shortest jitter, 24 seconds, ends before the 30 second lease does.
            var runner = Runner(server, commands: 1, random: 0.0, now: () => now);
            var delays = new List<double>();
            var results = new List<SendCycleResult>();
            for (var cycle = 0; cycle < 4; cycle++)
            {
                var report = await runner.RunAsync(CancellationToken.None);
                results.Add(report.Push.Result);
                delays.Add(report.NextDelay.TotalSeconds);
                now += (long)report.NextDelay.TotalMilliseconds;
            }

            Assert.Equal(new[] { SendCycleResult.OutcomeUncertain, SendCycleResult.Idle, SendCycleResult.OutcomeUncertain, SendCycleResult.OutcomeUncertain }, results);
            Assert.Equal(new[] { 24.0, 24.0, 48.0, 96.0 }, delays);

            server.PushFailure = null;
            Assert.Equal(1, (await runner.RunAsync(CancellationToken.None)).FinalizedCommands);
            Assert.Equal(Interval, (await runner.RunAsync(CancellationToken.None)).NextDelay);
        }

        private static SyncCycleRunner Runner(Server server, int commands, int maximumPushes = 16, int maximumPullPages = 32,
            double random = 0.5, Func<long>? now = null) =>
            new SyncCycleRunner(new OrderedCommandSender(new Outbox(commands), server, now ?? (() => 100)),
                new PrivateSyncCoordinator(new PullStore(), server, () => 100),
                new SyncRetryBackoff(Interval, TimeSpan.FromMinutes(15), () => random), maximumPushes, maximumPullPages);

        private sealed class Outbox : ICommandDeliveryStore
        {
            private readonly int count;
            private int finalized;
            private long leasedUntil;
            public Outbox(int count)
            {
                this.count = count;
            }
            public Task<LeasedCommand?> LeaseNextAsync(long nowMilliseconds, long leaseMilliseconds, CancellationToken cancellationToken)
            {
                if (finalized == count || nowMilliseconds < leasedUntil)
                    return Task.FromResult<LeasedCommand?>(null);
                leasedUntil = nowMilliseconds + leaseMilliseconds;
                return Task.FromResult<LeasedCommand?>(new LeasedCommand(
                    new OperationId(Guid.Parse("0199f9a0-2222-7777-8888-" + finalized.ToString("D12"))), Stream,
                    Guid.Parse("0199f9a0-1212-7777-8888-999999999999"), finalized + 1, "profile.patch", 1, 1, 0, new byte[] { 1 }, new byte[32]));
            }
            public Task FinalizeAsync(OperationId operationId, long sequence, CommandTerminalOutcome outcome, byte[]? terminalResult, CancellationToken cancellationToken)
            {
                finalized++;
                leasedUntil = 0;
                return Task.CompletedTask;
            }
            public Task ReleaseAsync(OperationId operationId, long sequence, CancellationToken cancellationToken)
            {
                leasedUntil = 0;
                return Task.CompletedTask;
            }
        }

        private sealed class PullStore : IPrivateSyncStore
        {
            public Task<PullCheckpoint> GetPullCheckpointAsync(CancellationToken cancellationToken) =>
                Task.FromResult(new PullCheckpoint(Stream, new byte[12], 0, null));
            public Task ApplyPullPageAsync(StoredPullPage page, CancellationToken cancellationToken) => Task.CompletedTask;
            public Task<BootstrapProgress?> GetBootstrapProgressAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task BeginBootstrapAsync(BootstrapBoundary start, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task StageBootstrapPageAsync(StagedBootstrapPage page, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<IReadOnlyList<StoredTerminalCommand>> ReadTerminalCommandsAboveBootstrapBoundaryAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task DemoteTerminalCommandsAboveBootstrapBoundaryAsync(long localFinalizedThrough, CancellationToken cancellationToken) => throw new NotSupportedException();
        }

        private sealed class Server : ICommandRemote, IPrivateSyncRemote
        {
            public int Pages { get; set; }
            public RemoteFailure? PushFailure { get; set; }
            public RemoteFailure? PullFailure { get; set; }
            public int Pushes { get; private set; }
            public int Pulls { get; private set; }

            public Task<RemoteResult<RemoteCommandOutcome>> SendAsync(RemoteCommand command, CancellationToken cancellationToken)
            {
                Pushes++;
                return Task.FromResult(PushFailure.HasValue
                    ? RemoteResult<RemoteCommandOutcome>.Failed(PushFailure.Value)
                    : RemoteResult<RemoteCommandOutcome>.Success(new RemoteCommandOutcome(RemoteCommandStatus.Accepted, null)));
            }

            public Task<RemoteResult<RemotePullPage>> PullAsync(byte[] cursor, int maximumBytes, CancellationToken cancellationToken)
            {
                Pulls++;
                return Task.FromResult(PullFailure.HasValue
                    ? RemoteResult<RemotePullPage>.Failed(PullFailure.Value)
                    : RemoteResult<RemotePullPage>.Success(RemotePullPage.Page(0, Array.Empty<RemotePullGroup>(), new byte[12], Pulls < Pages, 0)));
            }

            public Task<RemoteResult<BootstrapStart>> StartBootstrapAsync(ClientStreamId streamId, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<RemoteResult<BootstrapPage>> GetBootstrapPageAsync(byte[] session, byte[] pageToken, int maximumBytes, CancellationToken cancellationToken) => throw new NotSupportedException();
        }
    }
}
