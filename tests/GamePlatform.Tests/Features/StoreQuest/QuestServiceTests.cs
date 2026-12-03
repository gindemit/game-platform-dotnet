using System;
using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;
using GamePlatform.Features.Quests;
using GamePlatform.Storage.Abstractions;
using GamePlatform.Storage.Abstractions.FeatureState;
using GamePlatform.Storage.Abstractions.Outbox;

namespace GamePlatform.Tests.Features.StoreQuest
{
    public sealed class QuestServiceTests
    {
        private static readonly ScopedOwnerContext Owner = new ScopedOwnerContext(new OwnerScope(new BackendNamespace("test"),
            new AppId(Guid.Parse("0199f9a0-0000-7000-8000-000000000001")),
            new PlatformUserId(Guid.Parse("0199f9a0-0000-7000-8000-000000000002"))), new SemanticId("private"), 1);
        private static readonly ClientStreamId Stream = new ClientStreamId(Guid.Parse("0199f9a0-0000-7000-8000-000000000003"));

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RetiredServiceFencesLateResultsAndFaults(bool faults)
        {
            var remote = new DelayedRemote(Owner.Owner);
            using var service = Service(remote);
            var pending = service.FetchAsync(Owner, CancellationToken.None);
            service.Dispose();
            Assert.True(remote.Token.IsCancellationRequested);
            remote.Complete(faults);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => pending);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CallerCancellationFencesLateResultsAndFaults(bool faults)
        {
            var remote = new DelayedRemote(Owner.Owner);
            using var service = Service(remote);
            using var cancellation = new CancellationTokenSource();
            var pending = service.FetchAsync(Owner, cancellation.Token);
            cancellation.Cancel();
            Assert.True(remote.Token.IsCancellationRequested);
            remote.Complete(faults);
            var error = await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
            Assert.Equal(cancellation.Token, error.CancellationToken);
        }

        [Fact]
        public async Task LegacyConstructorRemainsPublicAndMissingRemoteHonorsCancellation()
        {
            var signature = new[] { typeof(ScopedOwnerContext), typeof(ClientStreamId), typeof(IDurableFeatureStateStore),
                typeof(IAtomicCommandStore), typeof(IQuestClaimCommandCodec), typeof(UuidV7Generator) };
            Assert.NotNull(typeof(QuestService).GetConstructor(signature));
            using var service = new QuestService(Owner, Stream, new EmptyState(), new EmptyCommands(), new NoopCodec(), Generator());
            var unavailable = await service.FetchAsync(Owner, CancellationToken.None);
            Assert.Equal(RemoteFailureKind.Unavailable, unavailable.Failure.Kind);
            await Assert.ThrowsAsync<OperationCanceledException>(() => service.FetchAsync(Owner, new CancellationToken(true)));
        }

        [Theory]
        [InlineData("backend")]
        [InlineData("app")]
        [InlineData("account")]
        public void ForeignRemoteScopeIsRejectedAtConstruction(string dimension)
        {
            var remote = new DelayedRemote(OtherScope(dimension));
            var error = Assert.Throws<ArgumentException>(() => Service(remote));
            Assert.Equal("remote", error.ParamName);
            Assert.Equal(0, remote.FetchCount);
        }

        [Theory]
        [InlineData("backend")]
        [InlineData("app")]
        [InlineData("account")]
        [InlineData("view")]
        [InlineData("generation")]
        public async Task ForeignContextIsRejectedBeforeFetching(string dimension)
        {
            var requested = new ScopedOwnerContext(OtherScope(dimension),
                dimension == "view" ? new SemanticId("other") : Owner.ViewKey,
                dimension == "generation" ? Owner.Generation + 1 : Owner.Generation);
            var remote = new DelayedRemote(Owner.Owner);
            using var service = Service(remote);

            var error = await Assert.ThrowsAsync<ArgumentException>(() => service.FetchAsync(requested, CancellationToken.None));
            Assert.Equal("requestedOwner", error.ParamName);
            Assert.Equal(0, remote.FetchCount);
        }

        private static OwnerScope OtherScope(string dimension) => new OwnerScope(
            dimension == "backend" ? new BackendNamespace("other") : Owner.Owner.Backend,
            dimension == "app" ? new AppId(Stream.Value) : Owner.Owner.AppId,
            dimension == "account" ? new PlatformUserId(Stream.Value) : Owner.Owner.UserId);

        private static UuidV7Generator Generator() => new UuidV7Generator(new FixedClock(), new CryptographicUuidRandomSource());

        private static QuestService Service(IQuestRemote remote) =>
            new QuestService(Owner, Stream, new EmptyState(), new EmptyCommands(), new NoopCodec(), Generator(), remote);

        private sealed class DelayedRemote : IQuestRemote
        {
            private readonly TaskCompletionSource<RemoteResult<QuestListResponse>> result =
                new TaskCompletionSource<RemoteResult<QuestListResponse>>(TaskCreationOptions.RunContinuationsAsynchronously);

            public DelayedRemote(OwnerScope scope) => Scope = scope;

            public OwnerScope Scope { get; }
            public int FetchCount { get; private set; }
            public CancellationToken Token { get; private set; }

            public Task<RemoteResult<QuestListResponse>> FetchAsync(CancellationToken cancellationToken)
            {
                FetchCount++;
                Token = cancellationToken;
                return result.Task;
            }

            public void Complete(bool faults)
            {
                if (faults)
                    result.SetException(new QuestOperationException(new RemoteFailure(RemoteFailureKind.Authorization, 403), "quests.owner_unavailable"));
                else
                    result.SetResult(RemoteResult<QuestListResponse>.Success(new QuestListResponse(1, 1, Array.Empty<QuestOccurrence>())));
            }
        }

        private sealed class NoopCodec : IQuestClaimCommandCodec
        {
            public byte[] EncodeClaimCommand(string questId, string occurrenceKey) => new byte[] { 0x80 };
        }

        private sealed class EmptyState : IDurableFeatureStateStore
        {
            public DurableFeatureState? Read(ILocalStorageTransaction transaction, ScopedOwnerContext owner, string featureNamespace, string key) => null;
            public Task<DurableFeatureState?> ReadAsync(ScopedOwnerContext owner, string featureNamespace, string key, CancellationToken cancellationToken) => Task.FromResult<DurableFeatureState?>(null);
            public void Upsert(ILocalStorageTransaction transaction, DurableFeatureMutation mutation) { }
            public void Delete(ILocalStorageTransaction transaction, ScopedOwnerContext owner, string featureNamespace, string key) { }
        }

        private sealed class EmptyCommands : IAtomicCommandStore
        {
            public Task<CommandAdmission> CommitAsync(string businessSource, CommandDraft draft, Action<ILocalStorageTransaction, long> commit, CancellationToken cancellationToken) =>
                throw new NotSupportedException();
        }

        private sealed class FixedClock : IUnixMillisecondClock
        {
            public long GetUnixMilliseconds() => 1;
        }
    }
}
