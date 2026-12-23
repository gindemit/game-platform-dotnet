using System;
using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Core;
using GamePlatform.Storage.Abstractions;
using GamePlatform.Storage.Abstractions.Outbox;
using GamePlatform.Storage.Sqlite.Executor;

namespace GamePlatform.Storage.Sqlite.Outbox
{
    public sealed class SqliteCommandDeliveryStore : ICommandDeliveryStore, ICommandDeliveryStateReader
    {
        private const long MaximumUnixMilliseconds = 253_402_300_799_999L;
        private readonly SqliteDatabase database;
        private readonly StorageScope scope;

        public SqliteCommandDeliveryStore(SqliteDatabase database, StorageScope scope)
        {
            this.database = database ?? throw new ArgumentNullException(nameof(database));
            this.scope = scope;
            if (!database.Scope.Equals(scope))
                throw new StorageException(StorageFailure.InvalidOwner, "The delivery scope does not match the database.");
        }

        public Task<LeasedCommand?> LeaseNextAsync(long nowMilliseconds, long leaseMilliseconds, CancellationToken cancellationToken)
        {
            if (nowMilliseconds < 0 || nowMilliseconds > MaximumUnixMilliseconds)
                throw new ArgumentOutOfRangeException(nameof(nowMilliseconds));
            if (leaseMilliseconds < 1 || leaseMilliseconds > 86_400_000 || nowMilliseconds > MaximumUnixMilliseconds - leaseMilliseconds)
                throw new ArgumentOutOfRangeException(nameof(leaseMilliseconds));
            return database.ExecuteAsync(scope,
                transaction => LeaseNext((SqliteTransactionSession)transaction, nowMilliseconds, nowMilliseconds + leaseMilliseconds),
                cancellationToken);
        }

        public Task FinalizeAsync(OperationId operationId, long sequence, CommandTerminalOutcome outcome, byte[]? terminalResult, CancellationToken cancellationToken)
        {
            if (!operationId.IsValid || sequence <= 0 || (terminalResult?.Length ?? 0) > 65_536)
                throw new ArgumentException("Invalid terminal outcome.");
            var copy = terminalResult == null ? null : (byte[])terminalResult.Clone();
            return database.ExecuteAsync(scope, transaction =>
            {
                var session = (SqliteTransactionSession)transaction;
                var operation = operationId.ToString();
                var expected = session.ExecuteScalar<long>("SELECT finalized_through + 1 FROM gp_stream_state WHERE singleton = 1");
                var leased = session.ExecuteScalar<int>(
                    "SELECT COUNT(*) FROM gp_outbox WHERE operation_id = ? AND sequence = ? AND delivery_state = 'in_flight'",
                    operation, sequence);
                if (expected != sequence || leased != 1)
                    throw new StorageException(StorageFailure.StreamRecoveryRequired, "The terminal outcome is not the next leased command.");
                session.Execute(
                    "UPDATE gp_outbox SET delivery_state = ?, leased_until = NULL, terminal_result = ? WHERE operation_id = ?",
                    outcome == CommandTerminalOutcome.Accepted ? "accepted" : "terminal_rejected", copy, operation);
                session.Execute("UPDATE gp_stream_state SET finalized_through = ? WHERE singleton = 1", sequence);
                return true;
            }, cancellationToken);
        }

        public Task ReleaseAsync(OperationId operationId, long sequence, CancellationToken cancellationToken)
        {
            if (!operationId.IsValid || sequence <= 0)
                throw new ArgumentException("Invalid command identity.");
            return database.ExecuteAsync(scope, transaction =>
            {
                ((SqliteTransactionSession)transaction).Execute(
                    "UPDATE gp_outbox SET delivery_state = 'pending', leased_until = NULL " +
                    "WHERE operation_id = ? AND sequence = ? AND delivery_state = 'in_flight'",
                    operationId.ToString(), sequence);
                return true;
            }, cancellationToken);
        }

        public Task<CommandDeliveryState> ReadDeliveryStateAsync(OperationId operationId, CancellationToken cancellationToken)
        {
            if (!operationId.IsValid)
                throw new ArgumentException("A valid operation ID is required.", nameof(operationId));
            return database.ExecuteAsync(scope, transaction => ParseState(((SqliteTransactionSession)transaction).ExecuteScalar<string>(
                "SELECT COALESCE((SELECT delivery_state FROM gp_outbox WHERE operation_id = ?), '')", operationId.ToString())), cancellationToken);
        }

        private static LeasedCommand? LeaseNext(SqliteTransactionSession session, long now, long until)
        {
            // Sequences are unique only within a stream, and the (client_stream_id, sequence) index needs both columns.
            var rows = session.Query<CommandRow>(
                "SELECT o.operation_id AS OperationId, o.client_stream_id AS StreamId, o.installation_id AS InstallationId, " +
                "o.sequence AS Sequence, o.operation_kind AS OperationKind, o.schema_version AS SchemaVersion, " +
                "o.fingerprint_version AS FingerprintVersion, o.client_created_at AS ClientCreatedAt, " +
                "o.semantic_body AS Body, o.fingerprint AS Fingerprint " +
                "FROM gp_stream_state s JOIN gp_outbox o ON o.client_stream_id = s.client_stream_id AND o.sequence = s.finalized_through + 1 " +
                "WHERE s.singleton = 1 AND s.ready = 1 AND s.finalized_through < 9223372036854775807 " +
                "AND (o.delivery_state = 'pending' OR (o.delivery_state = 'in_flight' AND o.leased_until <= ?))", now);
            if (rows.Count == 0)
                return null;
            var row = rows[0];
            session.Execute("UPDATE gp_outbox SET delivery_state = 'in_flight', leased_until = ? WHERE operation_id = ?", until, row.OperationId);
            return new LeasedCommand(new OperationId(Guid.Parse(row.OperationId)), new ClientStreamId(Guid.Parse(row.StreamId)),
                Guid.Parse(row.InstallationId), row.Sequence, row.OperationKind, row.SchemaVersion, row.FingerprintVersion,
                row.ClientCreatedAt, row.Body, row.Fingerprint);
        }

        private static CommandDeliveryState ParseState(string value)
        {
            switch (value)
            {
                case "":
                    return CommandDeliveryState.NotFound;
                case "pending":
                    return CommandDeliveryState.Pending;
                case "in_flight":
                    return CommandDeliveryState.InFlight;
                case "accepted":
                    return CommandDeliveryState.Accepted;
                case "terminal_rejected":
                    return CommandDeliveryState.TerminalRejected;
                default:
                    throw new StorageException(StorageFailure.Constraint, "The outbox holds an unknown delivery state.");
            }
        }

        private sealed class CommandRow
        {
            public string OperationId { get; set; } = "";
            public string StreamId { get; set; } = "";
            public string InstallationId { get; set; } = "";
            public long Sequence { get; set; }
            public string OperationKind { get; set; } = "";
            public int SchemaVersion { get; set; }
            public int FingerprintVersion { get; set; }
            public long ClientCreatedAt { get; set; }
            public byte[] Body { get; set; } = Array.Empty<byte>();
            public byte[] Fingerprint { get; set; } = Array.Empty<byte>();
        }
    }
}
