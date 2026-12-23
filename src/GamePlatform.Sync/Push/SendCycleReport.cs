using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;

namespace GamePlatform.Sync.Push
{
    /// <summary>One push attempt: the result, the command it concerned and the failure the remote reported.</summary>
    public sealed class SendCycleReport
    {
        internal static readonly SendCycleReport Idle = new SendCycleReport(SendCycleResult.Idle, null, 0, null);

        internal SendCycleReport(SendCycleResult result, OperationId? operationId, long sequence, RemoteFailure? failure)
        {
            Result = result;
            OperationId = operationId;
            Sequence = sequence;
            Failure = failure;
        }

        public SendCycleResult Result { get; }

        /// <summary>
        /// Null when no command was due. An idle report names a command only while its earlier outcome is unknown and
        /// its lease has not ended; the same holds for the sequence and failure.
        /// </summary>
        public OperationId? OperationId { get; }

        /// <summary>Zero when no command was due.</summary>
        public long Sequence { get; }

        /// <summary>Null when no command was due or the command was finalized.</summary>
        public RemoteFailure? Failure { get; }
    }
}
