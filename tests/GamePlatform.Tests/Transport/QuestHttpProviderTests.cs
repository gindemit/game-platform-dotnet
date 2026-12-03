using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GamePlatform.Backend.Contracts.Remote;
using GamePlatform.Core;
using GamePlatform.Serialization.MessagePack;
using GamePlatform.Transport.Abstractions;
using GamePlatform.Transport.Http;
using GamePlatform.Wire.Contracts;
using GamePlatform.Features.Quests;

namespace GamePlatform.Tests.Transport
{
    public sealed class QuestHttpProviderTests
    {
        private static readonly AppId App = new AppId(Guid.Parse("01890f3e-7a6b-7c8d-9e0f-102030405060"));
        private static readonly PlatformUserId Account = new PlatformUserId(Guid.Parse("0199f9a0-3000-7777-8888-999999999999"));
        private readonly QuestMessagePackCodec codec = new QuestMessagePackCodec();
        private readonly MessagePackWireCodec wire = new MessagePackWireCodec();
        private readonly AuthRefreshCoordinator refresh = new AuthRefreshCoordinator();

        [Fact]
        public async Task FetchAsyncSendsAnEmptyMapAndDecodesTheQuestList()
        {
            var executor = new RoutedExecutor(() => Response(codec.EncodeResponse(ResponseFixture())));
            var configuration = Configuration();
            var provider = new ProductionBackendHttpProviders(configuration, executor, new AuthSession(), refresh)
                .ForAccount(App, Account, Account.Value).Quest;

            var result = await provider.FetchAsync(CancellationToken.None);

            Assert.Equal(new OwnerScope(configuration.BackendNamespace, App, Account), provider.Scope);
            Assert.True(result.IsSuccess);
            Assert.Equal(1, result.Value!.ProtocolVersion);
            Assert.Equal("test.quest.first-clear:occ-1", result.Value.Quests[0].OccurrenceKey);
            Assert.Equal(new byte[] { 0x80 }, executor.Requests[0].CopyBody());
            Assert.Equal("POST", executor.Requests[0].Method);
            Assert.Equal("Bearer token-0", executor.Requests[0].Headers["Authorization"]);
            Assert.EndsWith("/v1/apps/01890f3e-7a6b-7c8d-9e0f-102030405060/quests/list", executor.Requests[0].Uri, StringComparison.Ordinal);
            Assert.Equal(PrivateSyncHttpProvider.MessagePackMediaType, executor.Requests[0].Headers["Accept"]);
            Assert.Equal(PrivateSyncHttpProvider.MessagePackMediaType, executor.Requests[0].Headers["Content-Type"]);
        }

        [Theory]
        [InlineData(403, "quests.owner_unavailable", RemoteFailureKind.Authorization)]
        [InlineData(404, "quests_unavailable", RemoteFailureKind.Unavailable)]
        public async Task FetchAsyncMapsTypedHTTPFailures(int statusCode, string code, RemoteFailureKind kind)
        {
            var executor = new RoutedExecutor(() => Error(statusCode, code));
            var provider = new QuestHttpProvider(App, Account, Configuration(), executor, new AuthSession(), refresh);

            var error = await Assert.ThrowsAsync<QuestOperationException>(() => provider.FetchAsync(CancellationToken.None));

            Assert.Equal(kind, error.Failure.Kind);
            Assert.Equal(code, error.ResultCode);
        }

        [Theory]
        [InlineData(501, "application/json; charset=utf-8", "{\"error\":{\"code\":\"feature_unavailable\",\"message\":\"Platform operations are not implemented\"}}", RemoteFailureKind.Unavailable, 1)]
        [InlineData(401, "text/plain; charset=utf-8", "authentication_required", RemoteFailureKind.Authentication, 2)]
        [InlineData(401, "text/plain; charset=utf-8", "authentication_failed", RemoteFailureKind.Authentication, 2)]
        [InlineData(502, "text/plain; charset=utf-8", "authentication_unavailable", RemoteFailureKind.Dependency, 1)]
        public async Task MapsRouterResponsesWithoutMessagePackEnvelopes(int status, string media, string body, RemoteFailureKind kind, int requestCount)
        {
            var executor = new RoutedExecutor(() => Unframed(status, media, body));
            var auth = new AuthSession();
            var provider = new QuestHttpProvider(App, Account, Configuration(), executor, auth, refresh);

            var error = await Assert.ThrowsAsync<QuestOperationException>(() => provider.FetchAsync(CancellationToken.None));

            Assert.Equal(kind, error.Failure.Kind);
            Assert.Equal(status, error.Failure.StatusCode);
            Assert.Equal(requestCount, executor.Requests.Count);
            Assert.Equal(requestCount - 1, auth.RefreshCount);
            if (requestCount == 2)
                Assert.Equal("Bearer token-1", executor.Requests[1].Headers["Authorization"]);
        }

        [Theory]
        [InlineData(401)]
        [InlineData(404)]
        [InlineData(501)]
        [InlineData(502)]
        public async Task MalformedAdvertisedErrorsRemainProtocolFailures(int status)
        {
            var auth = new AuthSession();
            var executor = new RoutedExecutor(() => Unframed(status, PrivateSyncHttpProvider.MessagePackMediaType, "unexpected"));
            var provider = new QuestHttpProvider(App, Account, Configuration(), executor, auth, refresh);

            var error = await Assert.ThrowsAsync<QuestOperationException>(() => provider.FetchAsync(CancellationToken.None));

            Assert.Equal(RemoteFailureKind.Protocol, error.Failure.Kind);
            Assert.Equal(status, error.Failure.StatusCode);
            Assert.Equal(0, auth.RefreshCount);
            Assert.Single(executor.Requests);
        }

        [Fact]
        public async Task RejectsErrorEnvelopeWithMismatchedCorrelation()
        {
            var executor = new RoutedExecutor(() => Error(403, "quests.owner_unavailable", "different-correlation"));
            var provider = new QuestHttpProvider(App, Account, Configuration(), executor, new AuthSession(), refresh);
            var error = await Assert.ThrowsAsync<QuestOperationException>(() => provider.FetchAsync(CancellationToken.None));
            Assert.Equal(RemoteFailureKind.Protocol, error.Failure.Kind);
        }

        [Theory]
        [InlineData("credentials", 0, 0)]
        [InlineData("first rejection", 1, 0)]
        [InlineData("refresh", 1, 1)]
        [InlineData("late success", 1, 0)]
        [InlineData("late fault", 1, 0)]
        public async Task CancelledFetchDoesNotRetryOrPublishLateResponses(string phase, int requests, int refreshes)
        {
            using var cancellation = new CancellationTokenSource();
            var auth = new AuthSession(phase == "credentials" ? cancellation.Cancel : null,
                phase == "refresh" ? cancellation.Cancel : null);
            var executor = new RoutedExecutor(() =>
            {
                if (phase != "refresh")
                    cancellation.Cancel();
                return phase switch
                {
                    "late success" => Response(codec.EncodeResponse(ResponseFixture())),
                    "late fault" => Error(403, "quests.owner_unavailable"),
                    _ => Unframed(401, "text/plain; charset=utf-8", "authentication_failed")
                };
            });
            var provider = new QuestHttpProvider(App, Account, Configuration(), executor, auth, refresh);

            var result = await provider.FetchAsync(cancellation.Token);

            Assert.Equal(RemoteFailureKind.Cancelled, result.Failure.Kind);
            Assert.Equal(requests, executor.Requests.Count);
            Assert.Equal(refreshes, auth.RefreshCount);
        }

        [Fact]
        public async Task CancellationDuringCredentialRecheckDoesNotRefresh()
        {
            using var cancellation = new CancellationTokenSource();
            int reads = 0;
            var auth = new AuthSession(() =>
            {
                if (++reads == 2)
                    cancellation.Cancel();
            });
            var executor = new RoutedExecutor(() => Unframed(401, "text/plain; charset=utf-8", "authentication_failed"));
            var provider = new QuestHttpProvider(App, Account, Configuration(), executor, auth, refresh);

            var result = await provider.FetchAsync(cancellation.Token);

            Assert.Equal(RemoteFailureKind.Cancelled, result.Failure.Kind);
            Assert.Equal(2, reads);
            Assert.Equal(0, auth.RefreshCount);
            Assert.Single(executor.Requests);
        }

        [Theory]
        [InlineData(HttpDeliveryCertainty.NotSent, RemoteFailureKind.NotSent)]
        [InlineData(HttpDeliveryCertainty.Uncertain, RemoteFailureKind.Dependency)]
        public async Task PreservesNetworkFailureCertainty(HttpDeliveryCertainty certainty, RemoteFailureKind kind)
        {
            var executor = new RoutedExecutor(() => throw new HttpExecutionException(certainty, "Connection closed."));
            var provider = new QuestHttpProvider(App, Account, Configuration(), executor, new AuthSession(), refresh);
            var result = await provider.FetchAsync(CancellationToken.None);
            Assert.Equal(kind, result.Failure.Kind);
        }

        [Fact]
        public async Task FetchAsyncReturnsAProtocolFailureForMalformedSuccessBodies()
        {
            var executor = new RoutedExecutor(() => new HttpResponseData(200,
                new Dictionary<string, string> { ["Content-Type"] = PrivateSyncHttpProvider.MessagePackMediaType, ["X-Correlation-Id"] = "correlation" },
                new byte[] { 0x81, 0xa6, (byte)'f', (byte)'o', (byte)'o', 0x01 }));
            var provider = new QuestHttpProvider(App, Account, Configuration(), executor, new AuthSession(), refresh);

            var result = await provider.FetchAsync(CancellationToken.None);

            Assert.False(result.IsSuccess);
            Assert.Equal(RemoteFailureKind.Protocol, result.Failure.Kind);
        }

        private static QuestListResponse ResponseFixture() => new QuestListResponse(1, 1_789_555_200_000L, new[]
        {
            new QuestOccurrence("test.quest.first-clear:occ-1", "test.quest.first-clear", "active", null, "unclaimed"),
            new QuestOccurrence("test.quest.daily:2026-12-03", "test.quest.daily", "completed", 1_789_641_600_000L, "claimed")
        });

        private static BackendHttpConfiguration Configuration() => new BackendHttpConfiguration(new Uri("https://api.example.test/platform"), new BackendNamespace("test"));

        private HttpResponseData Response(byte[] body) => new HttpResponseData(200,
            new Dictionary<string, string> { ["Content-Type"] = PrivateSyncHttpProvider.MessagePackMediaType, ["X-Correlation-Id"] = "correlation" }, body);

        private static HttpResponseData Unframed(int status, string media, string body) => new HttpResponseData(status,
            new Dictionary<string, string> { ["Content-Type"] = media }, Encoding.UTF8.GetBytes(body));

        private HttpResponseData Error(int statusCode, string code, string correlationHeader = "correlation") => new HttpResponseData(statusCode,
            new Dictionary<string, string> { ["Content-Type"] = PrivateSyncHttpProvider.MessagePackMediaType, ["X-Correlation-Id"] = correlationHeader },
            wire.Encode(new ErrorResponse("correlation", new CommonError(code, statusCode == 403 ? "authorization" : "validation", "error", false, default, default), 1_789_555_201_000L)));

        private sealed class RoutedExecutor : IHttpExecutor
        {
            private readonly Func<HttpResponseData> response;

            public RoutedExecutor(Func<HttpResponseData> response)
            {
                this.response = response;
            }

            public List<HttpRequestData> Requests { get; } = new List<HttpRequestData>();

            public Task<HttpResponseData> SendAsync(HttpRequestData request, CancellationToken cancellationToken)
            {
                Requests.Add(request);
                return Task.FromResult(response());
            }
        }

        private sealed class AuthSession : IAuthSession
        {
            private readonly Action? onGet;
            private readonly Action? onRefresh;

            public AuthSession(Action? onGet = null, Action? onRefresh = null)
            {
                this.onGet = onGet;
                this.onRefresh = onRefresh;
            }

            public string SessionKey => "quest-test";
            public int RefreshCount { get; private set; }

            public Task<AccessTokenSnapshot> GetAsync(CancellationToken cancellationToken)
            {
                onGet?.Invoke();
                return Task.FromResult(new AccessTokenSnapshot("token-0", 0));
            }

            public Task<AccessTokenSnapshot> RefreshAsync(long rejectedGeneration, CancellationToken cancellationToken)
            {
                RefreshCount++;
                onRefresh?.Invoke();
                return Task.FromResult(new AccessTokenSnapshot("token-1", 1));
            }
        }
    }
}
