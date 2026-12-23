using System;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Sync.Pull;
using GamePlatform.Sync.Push;

namespace GamePlatform.Sync
{
    /// <summary>What one push-then-pull cycle did and when the next one may start.</summary>
    public sealed class SyncCycleReport
    {
        internal SyncCycleReport(int finalizedCommands, SendCycleReport push, PrivateSyncResult pull, RemoteFailure? pullFailure, TimeSpan nextDelay)
        {
            FinalizedCommands = finalizedCommands;
            Push = push;
            Pull = pull;
            PullFailure = pullFailure;
            NextDelay = nextDelay;
        }

        public int FinalizedCommands { get; }

        /// <summary>The last push attempt of the cycle, which is the one that stopped it.</summary>
        public SendCycleReport Push { get; }

        public PrivateSyncResult Pull { get; }
        public RemoteFailure? PullFailure { get; }
        public TimeSpan NextDelay { get; }
    }
}
