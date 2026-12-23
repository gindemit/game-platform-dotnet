using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;
using GamePlatform.Diagnostics.Abstractions;
using GamePlatform.Serialization.MessagePack;
using GamePlatform.Transport.Abstractions;
using GamePlatform.Transport.Http;

namespace GamePlatform.Tests.Transport
{
    /// <summary>Every swallowed transport failure leaves one bounded record, and none of them carries request data.</summary>
    public sealed class ProviderDiagnosticsTests
    {
        private const string Secret = "secret-access-token";
        private static readonly AppId App = new AppId(Guid.Parse("01890f3e-7a6b-7c8d-9e0f-102030405060"));
        private static readonly PlatformUserId Account = new PlatformUserId(Guid.Parse("019952d1-0000-7000-8000-000000000004"));
        private static readonly Guid Installation = Guid.Parse("00112233-4455-4677-8899-aabbccddeeff");
        private static readonly ClientStreamId Stream = new ClientStreamId(Guid.Parse("019952d1-0000-7000-8000-000000000003"));

        [Theory]
        [InlineData("token", new[] { "http.auth.token_failed" })]
        [InlineData("send", new[] { "http.request.failed" })]
        [InlineData("unavailable", new[] { "http.request.rejected" })]
        [InlineData("refresh", new[] { "http.request.rejected", "http.auth.refresh_failed" })]
        [InlineData("garbage", new[] { "http.response.invalid" })]
        public async Task FailedRequestIsRecordedWithoutRequestData(string fault, string[] expected)
        {
            var log = new RecordingLog();
            using var refresh = new AuthRefreshCoordinator();
            var providers = new ProductionBackendHttpProviders(
                new BackendHttpConfiguration(new Uri("https://api.example.test/platform"), new BackendNamespace("test")),
                new FaultyExecutor(fault), new FaultyAuth(fault), refresh, new StoreQuestCapability(false), log);

            var result = await providers.ForAccount(App, Account, Installation).PrivateSync.StartBootstrapAsync(Stream, CancellationToken.None);

            Assert.False(result.IsSuccess);
            Assert.Equal(expected, log.Records.Select(record => record.Name));
            var allowed = new[] { "attempt", "errorCode", "exceptionType", "statusCode" };
            foreach (var record in log.Records)
            {
                Assert.All(record.Fields, field =>
                {
                    Assert.Contains(field.Key, allowed);
                    Assert.True(field.Value == null || field.Value is int || field.Value is Type);
                });
            }
        }

        [Fact]
        public async Task SuccessfulAndCancelledRequestsAreNotRecorded()
        {
            var log = new RecordingLog();
            using var refresh = new AuthRefreshCoordinator();
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            var providers = new ProductionBackendHttpProviders(
                new BackendHttpConfiguration(new Uri("https://api.example.test/platform"), new BackendNamespace("test")),
                new FaultyExecutor("none"), new FaultyAuth("none"), refresh, new StoreQuestCapability(false), log);

            var result = await providers.ForAccount(App, Account, Installation).PrivateSync.StartBootstrapAsync(Stream, cancelled.Token);

            Assert.Equal(RemoteFailureKind.Cancelled, result.Failure.Kind);
            Assert.Empty(log.Records);
        }

        private sealed class RecordingLog : IAppLog
        {
            public List<(string Name, IReadOnlyDictionary<string, object?> Fields)> Records { get; } = new List<(string, IReadOnlyDictionary<string, object?>)>();
            public void Write(AppLogLevel level, string eventName, IReadOnlyDictionary<string, object?> fields, Exception? exception = null)
            {
                Assert.Null(exception);
                Records.Add((eventName, fields));
            }
        }

        private sealed class FaultyExecutor : IHttpExecutor
        {
            private readonly string fault;
            public FaultyExecutor(string fault)
            {
                this.fault = fault;
            }
            public Task<HttpResponseData> SendAsync(HttpRequestData request, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (fault == "send")
                    throw new HttpExecutionException(HttpDeliveryCertainty.Uncertain, "connection lost");
                var status = fault == "unavailable" ? 503 : fault == "refresh" ? 401 : 200;
                return Task.FromResult(new HttpResponseData(status, new Dictionary<string, string>
                {
                    ["Content-Type"] = status == 200 ? PrivateSyncHttpProvider.MessagePackMediaType : "text/plain",
                    ["X-Correlation-Id"] = "correlation"
                }, new byte[] { 0xc1 }));
            }
        }

        private sealed class FaultyAuth : IAuthSession
        {
            private readonly string fault;
            public FaultyAuth(string fault)
            {
                this.fault = fault;
            }
            public string SessionKey => "diagnostics-test";
            public Task<AccessTokenSnapshot> GetAsync(CancellationToken cancellationToken) => fault == "token"
                ? throw new InvalidOperationException("no session")
                : Task.FromResult(new AccessTokenSnapshot(Secret, 0));
            public Task<AccessTokenSnapshot> RefreshAsync(long rejectedGeneration, CancellationToken cancellationToken) =>
                throw new InvalidOperationException("refresh rejected");
        }
    }
}
