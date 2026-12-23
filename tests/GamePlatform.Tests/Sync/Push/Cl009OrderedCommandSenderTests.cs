using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;
using GamePlatform.Diagnostics.Abstractions;
using GamePlatform.Serialization.MessagePack;
using GamePlatform.Storage.Abstractions;
using GamePlatform.Storage.Abstractions.Outbox;
using GamePlatform.Storage.Sqlite.Executor;
using GamePlatform.Storage.Sqlite.Migrations;
using GamePlatform.Storage.Sqlite.Outbox;
using GamePlatform.Sync.Push;
using GamePlatform.Transport.Abstractions;
using GamePlatform.Transport.Http;
using GamePlatform.Wire.Contracts;

namespace GamePlatform.Tests.Sync.Push
{
    public sealed class Cl009OrderedCommandSenderTests
    {
        private static readonly AppId App = new AppId(Guid.Parse("01890f3e-7a6b-7c8d-9e0f-102030405060"));
        private static readonly PlatformUserId User = new PlatformUserId(Guid.Parse("00112233-4455-4677-8899-aabbccddeeff"));
        private static readonly OwnerScope Owner = new OwnerScope(new BackendNamespace("test-backend"), App, User);
        private static readonly StorageScope Scope = new StorageScope("test-backend", new PlatformId(App.ToString()), new PlatformId(User.ToString()));
        private static readonly ClientStreamId Stream = new ClientStreamId(Guid.Parse("0199f9a0-1111-7777-8888-999999999999"));
        private static readonly Guid Installation = Guid.Parse("0199f9a0-1212-7777-8888-999999999999");
        private static readonly IReadOnlyList<SqliteMigration> Migrations = SqlitePlatformMigrationRegistry.Migrations.Concat(new[] { new SqliteMigration(8, "test-projection", new[] { "CREATE TABLE test_projection (name TEXT PRIMARY KEY, value INTEGER NOT NULL)" }) }).ToArray();

        [Fact]
        public async Task AcceptedOutcomeIsDurableBeforeLaterSequenceRuns()
        {
            using var files = new TemporaryDatabase();
            var db = await Open(files.Path);
            await Admit(db, "0199f9a0-2222-7777-8888-999999999999", "one");
            var remote = new ScriptedRemote(RemoteResult<RemoteCommandOutcome>.Success(new RemoteCommandOutcome(RemoteCommandStatus.Accepted, new byte[] { 4, 5 })));
            var sender = Sender(db, remote, () => 100);
            Assert.Equal(SendCycleResult.Finalized, await sender.RunOnceAsync(CancellationToken.None));
            Assert.Equal(SendCycleResult.Idle, await sender.RunOnceAsync(CancellationToken.None));
            var state = await Inspect(db);
            Assert.Equal(1, state.Item1);
            Assert.Equal("accepted", state.Item2);
            Assert.Equal(new byte[] { 4, 5 }, state.Item3);
            Assert.Single(remote.Commands);
            Assert.True(await db.DisposeAsync(TimeSpan.FromSeconds(5)));
        }

        [Fact]
        public async Task TerminalRejectionFinalizesSequenceAndUnblocksNext()
        {
            using var files = new TemporaryDatabase();
            var db = await Open(files.Path);
            await Admit(db, "0199f9a0-3333-7777-8888-999999999999", "one");
            await Admit(db, "0199f9a0-4444-7777-8888-999999999999", "two");
            var remote = new ScriptedRemote(RemoteResult<RemoteCommandOutcome>.Success(new RemoteCommandOutcome(RemoteCommandStatus.TerminalRejected, null)), RemoteResult<RemoteCommandOutcome>.Success(new RemoteCommandOutcome(RemoteCommandStatus.Accepted, null)));
            var sender = Sender(db, remote, () => 100);
            Assert.Equal(SendCycleResult.Finalized, await sender.RunOnceAsync(CancellationToken.None));
            Assert.Equal(SendCycleResult.Finalized, await sender.RunOnceAsync(CancellationToken.None));
            Assert.Equal(new long[] { 1, 2 }, remote.Commands.ConvertAll(value => value.Sequence));
            var finalized = await db.ExecuteAsync(Scope, t => ((SqliteTransactionSession)t).ExecuteScalar<long>("SELECT finalized_through FROM gp_stream_state WHERE singleton=1"), CancellationToken.None);
            Assert.Equal(2, finalized);
            Assert.True(await db.DisposeAsync(TimeSpan.FromSeconds(5)));
        }

        [Fact]
        public async Task KnownRetryableFailureReleasesTheSameImmutableCommand()
        {
            using var files = new TemporaryDatabase();
            var db = await Open(files.Path);
            await Admit(db, "0199f9a0-5555-7777-8888-999999999999", "one");
            var remote = new ScriptedRemote(RemoteResult<RemoteCommandOutcome>.Failed(new RemoteFailure(RemoteFailureKind.Dependency, 503)), RemoteResult<RemoteCommandOutcome>.Success(new RemoteCommandOutcome(RemoteCommandStatus.Accepted, null)));
            var sender = Sender(db, remote, () => 100);
            Assert.Equal(SendCycleResult.Retryable, await sender.RunOnceAsync(CancellationToken.None));
            Assert.Equal(SendCycleResult.Finalized, await sender.RunOnceAsync(CancellationToken.None));
            Assert.Equal(remote.Commands[0].OperationId, remote.Commands[1].OperationId);
            Assert.Equal(remote.Commands[0].SemanticBody, remote.Commands[1].SemanticBody);
            Assert.Equal(Installation, remote.Commands[0].InstallationId);
            Assert.Equal(remote.Commands[0].InstallationId, remote.Commands[1].InstallationId);
            Assert.Equal(1_789_555_200_000, remote.Commands[0].ClientCreatedAt);
            Assert.Equal(remote.Commands[0].ClientCreatedAt, remote.Commands[1].ClientCreatedAt);
            Assert.True(await db.DisposeAsync(TimeSpan.FromSeconds(5)));
        }

        [Fact]
        public async Task UncertainOutcomeKeepsLeaseAndRetriesOnlyAfterExpiry()
        {
            using var files = new TemporaryDatabase();
            var db = await Open(files.Path);
            await Admit(db, "0199f9a0-6666-7777-8888-999999999999", "one");
            long now = 100;
            var remote = new ScriptedRemote(RemoteResult<RemoteCommandOutcome>.Failed(new RemoteFailure(RemoteFailureKind.OutcomeUncertain)), RemoteResult<RemoteCommandOutcome>.Success(new RemoteCommandOutcome(RemoteCommandStatus.Accepted, null)));
            var sender = Sender(db, remote, () => now);
            Assert.Equal(SendCycleResult.OutcomeUncertain, await sender.RunOnceAsync(CancellationToken.None));
            Assert.Equal(SendCycleResult.Idle, await sender.RunOnceAsync(CancellationToken.None));
            now = 30_100;
            Assert.Equal(SendCycleResult.Finalized, await sender.RunOnceAsync(CancellationToken.None));
            Assert.Equal(2, remote.Commands.Count);
            Assert.True(await db.DisposeAsync(TimeSpan.FromSeconds(5)));
        }

        [Fact]
        public async Task CompetingSendersCannotLeaseOneSequenceTwice()
        {
            using var files = new TemporaryDatabase();
            var db = await Open(files.Path);
            await Admit(db, "0199f9a0-7777-7777-8888-999999999999", "one");
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var remote = new BlockingRemote(entered, release);
            var first = Sender(db, remote, () => 100).RunOnceAsync(CancellationToken.None);
            await entered.Task;
            var second = await Sender(db, remote, () => 100).RunOnceAsync(CancellationToken.None);
            Assert.Equal(SendCycleResult.Idle, second);
            release.SetResult(true);
            Assert.Equal(SendCycleResult.Finalized, await first);
            Assert.Equal(1, remote.Calls);
            Assert.True(await db.DisposeAsync(TimeSpan.FromSeconds(5)));
        }

        [Theory]
        [InlineData(RemoteFailureKind.Validation, 400, false, SendCycleResult.Retryable)]
        [InlineData(RemoteFailureKind.Protocol, 400, false, SendCycleResult.OutcomeUncertain)]
        [InlineData(RemoteFailureKind.Conflict, 409, false, SendCycleResult.OutcomeUncertain)]
        [InlineData(RemoteFailureKind.UpgradeRequired, 200, null, SendCycleResult.OutcomeUncertain)]
        [InlineData(RemoteFailureKind.Protocol, null, null, SendCycleResult.OutcomeUncertain)]
        public async Task PermanentRefusalStopsSendingAndKeepsTheCommandPending(RemoteFailureKind kind, int? status, bool? retryable,
            SendCycleResult original)
        {
            using var files = new TemporaryDatabase();
            var db = await Open(files.Path);
            await Admit(db, "0199f9a0-8888-7777-8888-999999999999", "one");
            await Admit(db, "0199f9a0-9999-7777-8888-999999999999", "two");
            var store = new SqliteCommandDeliveryStore(db, Scope);
            var operation = new OperationId(Guid.Parse("0199f9a0-8888-7777-8888-999999999999"));
            var remote = new ScriptedRemote(RemoteResult<RemoteCommandOutcome>.Failed(new RemoteFailure(kind, status, null, retryable)));
            var log = new RecordingLog();
            var sender = new OrderedCommandSender(store, remote, () => 100, log);

            var first = await sender.RunCycleAsync(CancellationToken.None);
            var second = await sender.RunCycleAsync(CancellationToken.None);

            foreach (var report in new[] { first, second })
            {
                Assert.Equal(SendCycleResult.Blocked, report.Result);
                Assert.Equal(kind, report.Failure!.Value.Kind);
                Assert.Equal(status, report.Failure.Value.StatusCode);
                Assert.Equal(operation, report.OperationId);
                Assert.Equal(1, report.Sequence);
            }
            Assert.Equal(original, await sender.RunOnceAsync(CancellationToken.None));
            Assert.Single(remote.Commands);
            Assert.Equal(CommandDeliveryState.Pending, await store.ReadDeliveryStateAsync(operation, CancellationToken.None));
            var written = Assert.Single(log.Records);
            Assert.Equal("sync.push.blocked", written.Name);
            Assert.Equal(new[] { "errorCode", "exceptionType", "retryable", "sequence", "statusCode" }, written.Fields.Keys.OrderBy(value => value, StringComparer.Ordinal));
            Assert.True(await db.DisposeAsync(TimeSpan.FromSeconds(5)));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task BlockedCommandIsSentAgainByANewSenderOrOnRequest(bool restart)
        {
            using var files = new TemporaryDatabase();
            var db = await Open(files.Path);
            await Admit(db, "0199f9a0-8888-7777-8888-999999999999", "one");
            await Admit(db, "0199f9a0-9999-7777-8888-999999999999", "two");
            var accepted = RemoteResult<RemoteCommandOutcome>.Success(new RemoteCommandOutcome(RemoteCommandStatus.Accepted, null));
            var remote = new ScriptedRemote(RemoteResult<RemoteCommandOutcome>.Failed(new RemoteFailure(RemoteFailureKind.Validation, 400, null, false)), accepted, accepted);
            var sender = Sender(db, remote, () => 100);
            Assert.Equal(SendCycleResult.Blocked, (await sender.RunCycleAsync(CancellationToken.None)).Result);

            if (restart)
                sender = Sender(db, remote, () => 100);
            else
                sender.AllowBlockedRetry();

            Assert.Equal(SendCycleResult.Finalized, await sender.RunOnceAsync(CancellationToken.None));
            Assert.Equal(SendCycleResult.Finalized, await sender.RunOnceAsync(CancellationToken.None));
            Assert.Equal(new long[] { 1, 1, 2 }, remote.Commands.ConvertAll(value => value.Sequence));
            Assert.Equal(remote.Commands[0].SemanticBody, remote.Commands[1].SemanticBody);
            Assert.True(await db.DisposeAsync(TimeSpan.FromSeconds(5)));
        }

        [Theory]
        [InlineData(RemoteFailureKind.RateLimited, 429, SendCycleResult.Retryable, CommandDeliveryState.Pending)]
        [InlineData(RemoteFailureKind.Validation, 200, SendCycleResult.Retryable, CommandDeliveryState.Pending)]
        [InlineData(RemoteFailureKind.Cancelled, null, SendCycleResult.Retryable, CommandDeliveryState.Pending)]
        [InlineData(RemoteFailureKind.Conflict, 200, SendCycleResult.OutcomeUncertain, CommandDeliveryState.InFlight)]
        [InlineData(RemoteFailureKind.Protocol, 200, SendCycleResult.OutcomeUncertain, CommandDeliveryState.InFlight)]
        [InlineData(RemoteFailureKind.Server, 500, SendCycleResult.OutcomeUncertain, CommandDeliveryState.InFlight)]
        public async Task TemporaryAndUncertainFailuresReportTheirCauseAndRemainSendable(RemoteFailureKind kind, int? status,
            SendCycleResult expected, CommandDeliveryState state)
        {
            using var files = new TemporaryDatabase();
            var db = await Open(files.Path);
            await Admit(db, "0199f9a0-8888-7777-8888-999999999999", "one");
            var store = new SqliteCommandDeliveryStore(db, Scope);
            var remote = new ScriptedRemote(RemoteResult<RemoteCommandOutcome>.Failed(new RemoteFailure(kind, status, TimeSpan.FromSeconds(7))),
                RemoteResult<RemoteCommandOutcome>.Success(new RemoteCommandOutcome(RemoteCommandStatus.Accepted, null)));
            long now = 100;
            var sender = new OrderedCommandSender(store, remote, () => now);

            var report = await sender.RunCycleAsync(CancellationToken.None);

            Assert.Equal(expected, report.Result);
            Assert.Equal(kind, report.Failure!.Value.Kind);
            Assert.Equal(TimeSpan.FromSeconds(7), report.Failure.Value.RetryAfter);
            Assert.Equal(state, await store.ReadDeliveryStateAsync(report.OperationId!.Value, CancellationToken.None));
            now = 30_100;
            Assert.Equal(SendCycleResult.Finalized, await sender.RunOnceAsync(CancellationToken.None));
            Assert.Equal(CommandDeliveryState.Accepted, await store.ReadDeliveryStateAsync(report.OperationId.Value, CancellationToken.None));
            Assert.True(await db.DisposeAsync(TimeSpan.FromSeconds(5)));
        }

        [Fact]
        public async Task RefusedPushOverHttpIsSentOnceAndStaysDurable()
        {
            using var files = new TemporaryDatabase();
            var db = await Open(files.Path);
            var codec = new MessagePackWireCodec();
            var body = codec.Encode(new ProfilePatchCommand(5, WireOptional<string>.Present("Ari"), default, default));
            await Admit(db, "0199f9a0-8888-7777-8888-999999999999", "one", body);
            var store = new SqliteCommandDeliveryStore(db, Scope);
            var executor = new RefusingExecutor(400, PrivateSyncHttpProvider.MessagePackMediaType, Envelope(codec, "protocol", false));
            using var refresh = new AuthRefreshCoordinator();
            var provider = new CommandPushHttpProvider(App, User,
                new BackendHttpConfiguration(new Uri("https://api.example.test/platform"), new BackendNamespace("test-backend")),
                executor, codec, new StaticAuth(), refresh);
            var sender = new OrderedCommandSender(store, provider, () => 100);

            for (var cycle = 0; cycle < 5; cycle++)
            {
                var report = await sender.RunCycleAsync(CancellationToken.None);
                Assert.Equal(SendCycleResult.Blocked, report.Result);
                Assert.Equal(400, report.Failure!.Value.StatusCode);
            }

            Assert.Equal(1, executor.Calls);
            var state = await Inspect(db);
            Assert.Equal(0, state.Item1);
            Assert.Equal("pending", state.Item2);
            Assert.True(await db.DisposeAsync(TimeSpan.FromSeconds(5)));
        }

        /// <summary>None of these is the backend's final word on the command, so each cycle sends it again.</summary>
        [Theory]
        [InlineData(400, null, false, SendCycleResult.Retryable)]
        [InlineData(409, null, false, SendCycleResult.OutcomeUncertain)]
        [InlineData(405, null, false, SendCycleResult.Retryable)]
        [InlineData(406, null, false, SendCycleResult.Retryable)]
        [InlineData(413, null, false, SendCycleResult.Retryable)]
        [InlineData(415, null, false, SendCycleResult.Retryable)]
        [InlineData(400, "validation", true, SendCycleResult.Retryable)]
        [InlineData(409, "conflict", true, SendCycleResult.OutcomeUncertain)]
        [InlineData(404, "validation", false, SendCycleResult.Retryable)]
        public async Task GatewayPagesAndRetryableErrorsNeverBlockTheStream(int status, string? category, bool retryable, SendCycleResult original)
        {
            using var files = new TemporaryDatabase();
            var db = await Open(files.Path);
            var codec = new MessagePackWireCodec();
            await Admit(db, "0199f9a0-8888-7777-8888-999999999999", "one",
                codec.Encode(new ProfilePatchCommand(5, WireOptional<string>.Present("Ari"), default, default)));
            var executor = category == null
                ? new RefusingExecutor(status, "text/html", Encoding.UTF8.GetBytes("<html>refused</html>"))
                : new RefusingExecutor(status, PrivateSyncHttpProvider.MessagePackMediaType, Envelope(codec, category, retryable));
            using var refresh = new AuthRefreshCoordinator();
            var sender = Sender(db, new CommandPushHttpProvider(App, User,
                new BackendHttpConfiguration(new Uri("https://api.example.test/platform"), new BackendNamespace("test-backend")),
                executor, codec, new StaticAuth(), refresh), () => 100);

            for (var cycle = 1; cycle <= 3; cycle++)
            {
                Assert.Equal(SendCycleResult.Retryable, (await sender.RunCycleAsync(CancellationToken.None)).Result);
                Assert.Equal(cycle, executor.Calls);
            }
            Assert.Equal(original, await sender.RunOnceAsync(CancellationToken.None));
            Assert.True(await db.DisposeAsync(TimeSpan.FromSeconds(5)));
        }

        [Theory]
        [InlineData(RemoteFailureKind.Unavailable, SendCycleResult.OutcomeUncertain)]
        [InlineData(RemoteFailureKind.NotSent, SendCycleResult.Retryable)]
        [InlineData(RemoteFailureKind.Authentication, SendCycleResult.Retryable)]
        [InlineData(RemoteFailureKind.Authorization, SendCycleResult.Retryable)]
        [InlineData(RemoteFailureKind.Validation, SendCycleResult.Retryable)]
        [InlineData(RemoteFailureKind.RateLimited, SendCycleResult.Retryable)]
        [InlineData(RemoteFailureKind.Dependency, SendCycleResult.Retryable)]
        [InlineData(RemoteFailureKind.Cancelled, SendCycleResult.OutcomeUncertain)]
        [InlineData(RemoteFailureKind.Conflict, SendCycleResult.OutcomeUncertain)]
        [InlineData(RemoteFailureKind.Protocol, SendCycleResult.OutcomeUncertain)]
        [InlineData(RemoteFailureKind.Server, SendCycleResult.OutcomeUncertain)]
        [InlineData(RemoteFailureKind.UpgradeRequired, SendCycleResult.OutcomeUncertain)]
        public async Task RunOnceKeepsItsOriginalResultForEveryFailureKind(RemoteFailureKind kind, SendCycleResult expected)
        {
            foreach (var status in new int?[] { null, 200, 400, 409, 500 })
            {
                using var files = new TemporaryDatabase();
                var db = await Open(files.Path);
                await Admit(db, "0199f9a0-8888-7777-8888-999999999999", "one");
                var remote = new ScriptedRemote(RemoteResult<RemoteCommandOutcome>.Failed(new RemoteFailure(kind, status, null, false)));
                Assert.Equal(expected, await Sender(db, remote, () => 100).RunOnceAsync(CancellationToken.None));
                Assert.True(await db.DisposeAsync(TimeSpan.FromSeconds(5)));
            }
        }

        [Fact]
        public async Task ThrownFailureIsLoggedByTypeOnly()
        {
            using var files = new TemporaryDatabase();
            var db = await Open(files.Path);
            await Admit(db, "0199f9a0-8888-7777-8888-999999999999", "one");
            var log = new RecordingLog();
            var sender = new OrderedCommandSender(new SqliteCommandDeliveryStore(db, Scope), new ScriptedRemote(), () => 100, log);

            Assert.Equal(SendCycleResult.OutcomeUncertain, (await sender.RunCycleAsync(CancellationToken.None)).Result);

            var record = Assert.Single(log.Records);
            Assert.Equal(typeof(InvalidOperationException), record.Fields["exceptionType"]);
            Assert.False(record.HasException);
            Assert.True(await db.DisposeAsync(TimeSpan.FromSeconds(5)));
        }

        [Fact]
        public async Task AnotherStreamsCommandIsNeverLeased()
        {
            using var files = new TemporaryDatabase();
            var db = await Open(files.Path);
            await Admit(db, "0199f9a0-8888-7777-8888-999999999999", "one");
            await db.ExecuteAsync(Scope, t => ((SqliteTransactionSession)t).Execute(
                "UPDATE gp_stream_state SET client_stream_id = '0199f9a0-1313-7777-8888-999999999999'"), CancellationToken.None);
            var store = new SqliteCommandDeliveryStore(db, Scope);

            Assert.Null(await store.LeaseNextAsync(100, 1_000, CancellationToken.None));

            Assert.Equal(CommandDeliveryState.Pending, await store.ReadDeliveryStateAsync(
                new OperationId(Guid.Parse("0199f9a0-8888-7777-8888-999999999999")), CancellationToken.None));
            Assert.Equal(CommandDeliveryState.NotFound, await store.ReadDeliveryStateAsync(
                new OperationId(Guid.Parse("0199f9a0-9999-7777-8888-999999999999")), CancellationToken.None));
            Assert.True(await db.DisposeAsync(TimeSpan.FromSeconds(5)));
        }

        private static byte[] Envelope(MessagePackWireCodec codec, string category, bool retryable) => codec.Encode(new ErrorResponse("correlation",
            new CommonError("test.refused", category, "Refused", retryable, default, default), 1_789_555_201_000));
        private static OrderedCommandSender Sender(SqliteDatabase db, ICommandRemote remote, Func<long> now) => new OrderedCommandSender(new SqliteCommandDeliveryStore(db, Scope), remote, now);
        private static async Task<SqliteDatabase> Open(string path)
        {
            var db = await SqliteDatabase.OpenAsync(path, Scope, Migrations, CancellationToken.None);
            await db.ExecuteAsync(Scope, t => { ((SqliteTransactionSession)t).Execute("INSERT INTO gp_stream_state VALUES (1,?,?,?,?,?,1,1,0,0)", Owner.Backend.Value, Owner.AppId.ToString(), Owner.UserId.ToString(), Stream.ToString(), Installation.ToString("D")); return true; }, CancellationToken.None);
            return db;
        }
        private static Task<CommandAdmission> Admit(SqliteDatabase db, string id, string name, byte[]? body = null) => new SqliteAtomicCommandStore(db, Scope, Owner, new Fingerprint(), new FixedClock()).CommitAsync(name, new CommandDraft(Owner, new OperationId(Guid.Parse(id)), Stream, "profile.patch", 1, 1, body ?? new byte[] { 1, 2, 3 }), (t, r) => ((SqliteTransactionSession)t).Execute("INSERT INTO test_projection VALUES (?,?)", name, r), CancellationToken.None);
        private static Task<(long, string, byte[])> Inspect(SqliteDatabase db) => db.ExecuteAsync(Scope, t => { var s = (SqliteTransactionSession)t; return (s.ExecuteScalar<long>("SELECT finalized_through FROM gp_stream_state WHERE singleton=1"), s.ExecuteScalar<string>("SELECT delivery_state FROM gp_outbox WHERE sequence=1"), s.ExecuteScalar<byte[]>("SELECT terminal_result FROM gp_outbox WHERE sequence=1")); }, CancellationToken.None);
        private sealed class ScriptedRemote : ICommandRemote
        {
            private readonly Queue<RemoteResult<RemoteCommandOutcome>> results; public ScriptedRemote(params RemoteResult<RemoteCommandOutcome>[] values)
            {
                results = new Queue<RemoteResult<RemoteCommandOutcome>>(values);
            }
            public List<RemoteCommand> Commands { get; } = new List<RemoteCommand>(); public Task<RemoteResult<RemoteCommandOutcome>> SendAsync(RemoteCommand command, CancellationToken token)
            {
                Commands.Add(command);
                return Task.FromResult(results.Dequeue());
            }
        }
        private sealed class RecordingLog : IAppLog
        {
            public List<(string Name, IReadOnlyDictionary<string, object?> Fields, bool HasException)> Records { get; } = new List<(string, IReadOnlyDictionary<string, object?>, bool)>();
            public void Write(AppLogLevel level, string eventName, IReadOnlyDictionary<string, object?> fields, Exception? exception = null) =>
                Records.Add((eventName, fields, exception != null));
        }
        private sealed class RefusingExecutor : IHttpExecutor
        {
            private readonly int status;
            private readonly string mediaType;
            private readonly byte[] body;
            public RefusingExecutor(int status, string mediaType, byte[] body)
            {
                this.status = status;
                this.mediaType = mediaType;
                this.body = body;
            }
            public int Calls { get; private set; }
            public Task<HttpResponseData> SendAsync(HttpRequestData request, CancellationToken cancellationToken)
            {
                Calls++;
                return Task.FromResult(new HttpResponseData(status, new Dictionary<string, string>
                {
                    ["Content-Type"] = mediaType,
                    ["X-Correlation-Id"] = "correlation"
                }, body));
            }
        }
        private sealed class StaticAuth : IAuthSession
        {
            public string SessionKey => "sender-test";
            public Task<AccessTokenSnapshot> GetAsync(CancellationToken cancellationToken) => Task.FromResult(new AccessTokenSnapshot("token", 0));
            public Task<AccessTokenSnapshot> RefreshAsync(long rejectedGeneration, CancellationToken cancellationToken) => GetAsync(cancellationToken);
        }
        private sealed class BlockingRemote : ICommandRemote
        {
            private readonly TaskCompletionSource<bool> entered, release; public BlockingRemote(TaskCompletionSource<bool> entered, TaskCompletionSource<bool> release)
            {
                this.entered = entered;
                this.release = release;
            }
            public int Calls { get; private set; }
            public async Task<RemoteResult<RemoteCommandOutcome>> SendAsync(RemoteCommand command, CancellationToken token)
            {
                Calls++;
                entered.SetResult(true);
                await release.Task;
                return RemoteResult<RemoteCommandOutcome>.Success(new RemoteCommandOutcome(RemoteCommandStatus.Accepted, null));
            }
        }
        private sealed class Fingerprint : ICommandFingerprint
        {
            public int GetFingerprintLength(int version) => 32; public void Compute(OwnerScope owner, OperationId operation, ClientStreamId stream, Guid installation, long sequence, string kind, int schema, int version, long clientCreatedAt, ReadOnlySpan<byte> body, Span<byte> destination)
            {
                SHA256.HashData(Encoding.UTF8.GetBytes(operation + "|" + sequence)).CopyTo(destination);
            }
        }
        private sealed class FixedClock : IUnixMillisecondClock
        {
            public long GetUnixMilliseconds() => 1_789_555_200_000;
        }
        private sealed class TemporaryDatabase : IDisposable
        {
            private readonly string directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "game-platform-cl009", Guid.NewGuid().ToString("N")); public TemporaryDatabase()
            {
                Directory.CreateDirectory(directory);
                Path = System.IO.Path.Combine(directory, "platform.sqlite3");
            }
            public string Path { get; }
            public void Dispose()
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, true);
            }
        }
    }
}
