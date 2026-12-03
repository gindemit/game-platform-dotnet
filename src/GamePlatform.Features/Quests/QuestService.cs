using System;
using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;
using GamePlatform.Features.Shared;
using GamePlatform.Storage.Abstractions.FeatureState;
using GamePlatform.Storage.Abstractions.Outbox;

namespace GamePlatform.Features.Quests
{
    /// <summary>
    /// Queues quest occurrence claims; it never evaluates objectives or grants rewards locally.
    /// </summary>
    public sealed class QuestService : IDisposable
    {
        private readonly ScopedOwnerContext owner;
        private readonly SourcedCommandAdmitter admitter;
        private readonly IQuestClaimCommandCodec codec;
        private readonly IQuestRemote? remote;
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private readonly object gate = new object();
        private bool disposed;

        public QuestService(ScopedOwnerContext owner, ClientStreamId streamId, IDurableFeatureStateStore state, IAtomicCommandStore commands,
            IQuestClaimCommandCodec codec, UuidV7Generator ids)
            : this(owner, streamId, state, commands, codec, ids, null)
        {
        }

        public QuestService(ScopedOwnerContext owner, ClientStreamId streamId, IDurableFeatureStateStore state, IAtomicCommandStore commands,
            IQuestClaimCommandCodec codec, UuidV7Generator ids, IQuestRemote? remote)
        {
            this.codec = codec ?? throw new ArgumentNullException(nameof(codec));
            if (remote != null && remote.Scope != owner.Owner)
                throw new ArgumentException("The quest remote belongs to another owner.", nameof(remote));
            this.owner = owner;
            this.remote = remote;
            admitter = new SourcedCommandAdmitter(owner, streamId, "quests", state, commands, ids);
        }

        /// <summary>
        /// Durably queues one quest.claim command for the occurrence; repeating it returns the original admission.
        /// </summary>
        public Task<CommandAdmission> ClaimAsync(string questId, string occurrenceKey, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(questId))
                throw new ArgumentException("A quest ID is required.", nameof(questId));
            if (string.IsNullOrWhiteSpace(occurrenceKey) || occurrenceKey.Length > 128)
                throw new ArgumentException("An occurrence key is required.", nameof(occurrenceKey));
            var body = codec.EncodeClaimCommand(questId, occurrenceKey);
            return admitter.AdmitAsync("quest.claim:" + occurrenceKey, "quest.claim", body, cancellationToken);
        }

        /// <summary>Reads the authenticated quest list without inventing claimability or local cache policy.</summary>
        public async Task<RemoteResult<QuestListResponse>> FetchAsync(ScopedOwnerContext requestedOwner, CancellationToken cancellationToken)
        {
            CancellationTokenSource linked;
            lock (gate)
            {
                EnsureCurrent(cancellationToken);
                if (owner != requestedOwner)
                    throw new ArgumentException("The quest service belongs to another owner.", nameof(requestedOwner));
                if (remote == null)
                    return RemoteResult<QuestListResponse>.Failed(new RemoteFailure(RemoteFailureKind.Unavailable));
                linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
            }

            using (linked)
            {
                RemoteResult<QuestListResponse> result;
                try
                {
                    linked.Token.ThrowIfCancellationRequested();
                    result = await remote.FetchAsync(linked.Token).ConfigureAwait(false);
                }
                catch
                {
                    lock (gate)
                        EnsureCurrent(cancellationToken);
                    throw;
                }

                lock (gate)
                {
                    EnsureCurrent(cancellationToken);
                    return result;
                }
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed)
                    return;
                disposed = true;
            }
            try
            {
                lifetime.Cancel();
            }
            finally
            {
                lifetime.Dispose();
                admitter.Dispose();
            }
        }

        private void EnsureCurrent(CancellationToken cancellationToken)
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(QuestService));
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
