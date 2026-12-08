#nullable enable
using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Shiro.Http;
using Shiro.Services;
using Shiro.Tests.TestInfrastructure;
using Xunit;

namespace Shiro.Tests.Network
{
    public partial class RobloxServerQueryServiceBehaviorTests
    {
        [Fact]
        public async Task QueryServerRegionAndPingAsync_SendsRobloxWinInetUserAgent_NotAccountBrowserUserAgent()
        {
            string? capturedUa = null;
            string? capturedBody = null;
            var handler = new FakeHttpHandler(req =>
            {
                capturedUa = req.Headers.UserAgent.ToString();
                capturedBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"joinScript\":{\"MachineAddress\":\"198.51.113.22\",\"DataCenterId\":999999}}")
                };
            });

            RobloxAccountSessionClient.TestHttpClientFactory = _ => new HttpClient(handler);
            RobloxServerQueryService.TestPingProbe = _ => Task.FromResult<int?>(22);
            RobloxServerQueryService.TestGeoHttpGetString = (_, _) => Task.FromResult(OsakaGeoJson);

            var account = new Account
            {
                Username = "UaPreservedUser",
                SessionUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/131.0.0.0",
                SecurityToken = "_|WARNING:-DO-NOT-SHARE-THIS.--UaCookie12345"
            };

            var res = await RobloxServerQueryService.Default.QueryServerRegionAndPingAsync(account, 1818, "job-ua-1");

            Assert.True(res.Success);
            Assert.Equal("Roblox/WinInet", capturedUa);
            Assert.DoesNotContain("Chrome", capturedUa ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(capturedBody);
            Assert.Contains("\"gameJoinAttemptId\"", capturedBody, StringComparison.Ordinal);
            Assert.Contains("\"isTeleport\":false", capturedBody, StringComparison.Ordinal);
        }

        [Fact]
        public async Task QueryServerRegionAndPingAsync_WhenJoinScriptIsNull_DoesNotThrowAndReturnsStatusRegion()
        {
            var handler = new FakeHttpHandler()
                .Enqueue(HttpStatusCode.OK, "{\"jobId\":null,\"status\":12,\"message\":\"Unable to join Game\",\"joinScript\":null}");
            RobloxAccountSessionClient.TestHttpClientFactory = _ => new HttpClient(handler);

            var account = new Account
            {
                Username = "NullJoinScriptUser",
                SecurityToken = "_|WARNING:-DO-NOT-SHARE-THIS.--NullJoinCookie12345"
            };

            var res = await RobloxServerQueryService.Default.QueryServerRegionAndPingAsync(account, 1818, "job-null-js");

            Assert.False(res.Success);
            Assert.Contains("12", res.Region, StringComparison.Ordinal);
        }

        [Fact]
        public async Task QueryServerRegionAndPingAsync_WhenMachineAddressPrivateOrEmpty_FallsBackToUdmuxOrDataCenterId()
        {
            const string udmuxPayload = "{\"joinScript\":{\"MachineAddress\":\"10.0.0.5\",\"DataCenterId\":999999,\"UDMUXEndpoints\":[{\"Address\":\"198.51.107.20\",\"Port\":55555}]}}";
            const string dcOnlyPayload = "{\"joinScript\":{\"MachineAddress\":\"\",\"DataCenterId\":295}}";

            var handler = new FakeHttpHandler()
                .Enqueue(HttpStatusCode.OK, udmuxPayload)
                .Enqueue(HttpStatusCode.OK, dcOnlyPayload);
            RobloxAccountSessionClient.TestHttpClientFactory = _ => new HttpClient(handler);
            RobloxServerQueryService.TestPingProbe = _ => Task.FromResult<int?>(35);
            RobloxServerQueryService.TestGeoHttpGetString = (_, _) => Task.FromResult(OsakaGeoJson);

            var account = new Account
            {
                Username = "UdmuxDcUser",
                SecurityToken = "_|WARNING:-DO-NOT-SHARE-THIS.--UdmuxCookie12345"
            };

            var udmuxRes = await RobloxServerQueryService.Default.QueryServerRegionAndPingAsync(account, 1818, "job-udmux");
            Assert.True(udmuxRes.Success);
            Assert.Equal("198.51.107.20", udmuxRes.Ip);
            Assert.Equal("Osaka, JP", udmuxRes.Region);
            Assert.Equal(35, udmuxRes.PingMs);

            var dcRes = await RobloxServerQueryService.Default.QueryServerRegionAndPingAsync(account, 1818, "job-dc-only");
            Assert.True(dcRes.Success);
            Assert.Equal("Singapore, SG", dcRes.Region);
            Assert.Equal("SG", dcRes.CountryCode);
            Assert.False(string.IsNullOrEmpty(dcRes.Ip));
            Assert.Equal(35, dcRes.PingMs);
        }

        [Fact]
        public async Task QueryServerRegionAndPingAsync_WhenGeoIpFailsForUnknownDatacenter_SetsUnknownRegionInsteadOfEmpty()
        {
            const string unknownDcPayload = "{\"joinScript\":{\"MachineAddress\":\"198.51.108.33\",\"DataCenterId\":999999}}";
            var handler = new FakeHttpHandler()
                .Enqueue(HttpStatusCode.OK, unknownDcPayload);
            RobloxAccountSessionClient.TestHttpClientFactory = _ => new HttpClient(handler);
            RobloxServerQueryService.TestPingProbe = _ => Task.FromResult<int?>(44);
            RobloxServerQueryService.TestGeoHttpGetString = (_, _) => Task.FromResult("{\"success\":false}");

            var account = new Account
            {
                Username = "UnknownGeoUser",
                SecurityToken = "_|WARNING:-DO-NOT-SHARE-THIS.--GeoFailCookie12345"
            };

            var res = await RobloxServerQueryService.Default.QueryServerRegionAndPingAsync(account, 1818, "job-geo-fail");

            Assert.True(res.Success);
            Assert.Equal("198.51.108.33", res.Ip);
            Assert.Equal(44, res.PingMs);
            Assert.Equal(LocalizationService.Get("ServerQuery.UnknownRegion"), res.Region);
            Assert.False(string.IsNullOrEmpty(res.Region));
        }

        [Fact]
        public async Task QueryServerRegionAndPingAsync_When429RateLimited_RetriesOnceAndResolvesRegion()
        {
            int calls = 0;
            var handler = new FakeHttpHandler(_ =>
            {
                calls++;
                if (calls == 1)
                {
                    var rateLimited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    rateLimited.Headers.TryAddWithoutValidation("Retry-After", "0");
                    return rateLimited;
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"joinScript\":{\"MachineAddress\":\"198.51.109.44\",\"DataCenterId\":999999}}")
                };
            });

            RobloxAccountSessionClient.TestHttpClientFactory = _ => new HttpClient(handler);
            RobloxServerQueryService.TestPingProbe = _ => Task.FromResult<int?>(18);
            RobloxServerQueryService.TestGeoHttpGetString = (_, _) => Task.FromResult(OsakaGeoJson);

            var account = new Account
            {
                Username = "RateLimitUser",
                SecurityToken = "_|WARNING:-DO-NOT-SHARE-THIS.--RateLimitCookie12345"
            };

            var res = await RobloxServerQueryService.Default.QueryServerRegionAndPingAsync(account, 1818, "job-429");

            Assert.Equal(2, calls);
            Assert.True(res.Success);
            Assert.Equal("198.51.109.44", res.Ip);
            Assert.Equal("Osaka, JP", res.Region);
        }

        [Fact]
        public async Task GetRateLimitRetryDelayMs_HandlesOverflowOutOfRangeResetAndHttpDateRetryAfter()
        {
            static RestResponse Make429Response(string headerName, string headerValue) =>
                new()
                {
                    StatusCode = HttpStatusCode.TooManyRequests,
                    Headers = { new HeaderParameter(headerName, headerValue) }
                };

            // Large Retry-After seconds must not overflow int to negative and clamp down to 250ms
            Assert.Equal(2500, RobloxServerQueryService.GetRateLimitRetryDelayMs(Make429Response("Retry-After", "3000000")));

            // Far-future HTTP-date Retry-After must clamp to 2500ms without int overflow
            string farFutureHttpDate = DateTimeOffset.UtcNow.AddYears(10).ToString("R");
            Assert.Equal(2500, RobloxServerQueryService.GetRateLimitRetryDelayMs(Make429Response("Retry-After", farFutureHttpDate)));

            // Out-of-range Unix timestamps in x-ratelimit-reset must not throw ArgumentOutOfRangeException
            Assert.Equal(2500, RobloxServerQueryService.GetRateLimitRetryDelayMs(Make429Response("x-ratelimit-reset", "253402300800")));
            Assert.Equal(2500, RobloxServerQueryService.GetRateLimitRetryDelayMs(Make429Response("x-ratelimit-reset", "999999999999999")));
            Assert.Equal(250, RobloxServerQueryService.GetRateLimitRetryDelayMs(Make429Response("x-ratelimit-reset", "-62135596801")));

            // Millisecond epoch reset timestamp ~1.5s ahead should clamp safely into [250, 2500]
            long msEpoch = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1500;
            int msDelay = RobloxServerQueryService.GetRateLimitRetryDelayMs(Make429Response("x-ratelimit-reset", msEpoch.ToString()));
            Assert.InRange(msDelay, 250, 2500);

            // End-to-end 429 retry when x-ratelimit-reset is out of DateTimeOffset Unix seconds range
            int calls = 0;
            var handler = new FakeHttpHandler(_ =>
            {
                calls++;
                if (calls == 1)
                {
                    var rateLimited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    rateLimited.Headers.TryAddWithoutValidation("x-ratelimit-reset", "253402300800");
                    return rateLimited;
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"joinScript\":{\"MachineAddress\":\"198.51.110.10\",\"DataCenterId\":999999}}")
                };
            });

            RobloxAccountSessionClient.TestHttpClientFactory = _ => new HttpClient(handler);
            RobloxServerQueryService.TestPingProbe = _ => Task.FromResult<int?>(21);
            RobloxServerQueryService.TestGeoHttpGetString = (_, _) => Task.FromResult(OsakaGeoJson);

            var account = new Account
            {
                Username = "ResetOutOfRangeUser",
                SecurityToken = "_|WARNING:-DO-NOT-SHARE-THIS.--ResetOor12345"
            };

            var res = await RobloxServerQueryService.Default.QueryServerRegionAndPingAsync(account, 1818, "job-reset-oor");
            Assert.Equal(2, calls);
            Assert.True(res.Success);
            Assert.Equal("Osaka, JP", res.Region);
        }

        [Fact]
        public async Task QueryServerRegionAndPingAsync_WhenPersistent429_ReturnsUnknownRegionAndRecordsRateLimit()
        {
            RobloxRateLimitCoordinator.Instance.ResetBackoff();
            try
            {
                int calls = 0;
                var handler = new FakeHttpHandler(_ =>
                {
                    calls++;
                    var rateLimited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    rateLimited.Headers.TryAddWithoutValidation("Retry-After", "0");
                    return rateLimited;
                });

                RobloxAccountSessionClient.TestHttpClientFactory = _ => new HttpClient(handler);

                var account = new Account
                {
                    Username = "Persistent429User",
                    SecurityToken = "_|WARNING:-DO-NOT-SHARE-THIS.--Persist429Cookie"
                };

                var res = await RobloxServerQueryService.Default.QueryServerRegionAndPingAsync(account, 1818, "job-persist-429");

                Assert.Equal(2, calls);
                Assert.False(res.Success);
                Assert.Equal(LocalizationService.Get("ServerQuery.UnknownRegion"), res.Region);
                Assert.True(RobloxRateLimitCoordinator.Instance.IsBackingOffCategory(RateLimitCategory.General));
            }
            finally
            {
                RobloxRateLimitCoordinator.Instance.ResetBackoff();
            }
        }

        [Fact]
        public async Task QueryServerRegionAndPingAsync_WhenPrimaryGeoIpReturnsNonJson_FallsBackToIpWhoIs()
        {
            var handler = new FakeHttpHandler()
                .Enqueue(HttpStatusCode.OK, "{\"joinScript\":{\"MachineAddress\":\"198.51.111.20\",\"DataCenterId\":999999}}");
            RobloxAccountSessionClient.TestHttpClientFactory = _ => new HttpClient(handler);
            RobloxServerQueryService.TestPingProbe = _ => Task.FromResult<int?>(29);

            bool fallbackCalled = false;
            RobloxServerQueryService.TestGeoHttpGetString = (url, _) =>
            {
                if (url.Contains("custom.nonjson", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult("<html>502 Bad Gateway</html>");

                if (url.StartsWith("https://ipwho.is/198.51.111.20", StringComparison.OrdinalIgnoreCase))
                {
                    fallbackCalled = true;
                    return Task.FromResult(OsakaGeoJson);
                }

                return Task.FromResult(string.Empty);
            };

            var account = new Account
            {
                Username = "NonJsonGeoUser",
                SecurityToken = "_|WARNING:-DO-NOT-SHARE-THIS.--NonJsonGeo12345"
            };

            var res = await RobloxServerQueryService.Default.QueryServerRegionAndPingAsync(
                account,
                1818,
                "job-nonjson-geo",
                ipApiTemplate: "https://custom.nonjson/<ip>");

            Assert.True(fallbackCalled);
            Assert.True(res.Success);
            Assert.Equal("Osaka, JP", res.Region);
            Assert.Equal("JP", res.CountryCode);
        }

        [Fact]
        public async Task QueryServerRegionAndPingAsync_WhenCallerCancelsDuringPing_PropagatesOperationCanceledException()
        {
            using var cts = new CancellationTokenSource();
            var handler = new FakeHttpHandler(_ =>
            {
                cts.Cancel();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"joinScript\":{\"MachineAddress\":\"198.51.112.30\",\"DataCenterId\":295}}")
                };
            });
            RobloxAccountSessionClient.TestHttpClientFactory = _ => new HttpClient(handler);
            RobloxServerQueryService.TestPingProbe = null;

            var account = new Account
            {
                Username = "CancelPingUser",
                SecurityToken = "_|WARNING:-DO-NOT-SHARE-THIS.--CancelPing12345"
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => RobloxServerQueryService.Default.QueryServerRegionAndPingAsync(
                    account,
                    1818,
                    "job-cancel-ping",
                    cancellationToken: cts.Token));
        }

        [Fact]
        public async Task QueryServerRegionAndPingAsync_WhenJoinScriptDataCenterIdIsZero_FallsBackToRootDataCenterId()
        {
            const string zeroJoinScriptDcPayload = "{\"joinScript\":{\"MachineAddress\":\"\",\"DataCenterId\":0},\"dataCenterId\":295}";
            var handler = new FakeHttpHandler()
                .Enqueue(HttpStatusCode.OK, zeroJoinScriptDcPayload);
            RobloxAccountSessionClient.TestHttpClientFactory = _ => new HttpClient(handler);
            RobloxServerQueryService.TestPingProbe = _ => Task.FromResult<int?>(33);

            var account = new Account
            {
                Username = "ZeroDcFallbackUser",
                SecurityToken = "_|WARNING:-DO-NOT-SHARE-THIS.--ZeroDcCookie12345"
            };

            var res = await RobloxServerQueryService.Default.QueryServerRegionAndPingAsync(account, 1818, "job-zero-dc");

            Assert.True(res.Success);
            Assert.Equal("Singapore, SG", res.Region);
            Assert.Equal("SG", res.CountryCode);
            Assert.Equal(33, res.PingMs);
        }

        [Fact]
        public async Task RobloxAccountApiService_ExecuteAccountRestAsync_PreservesExplicitUserAgent_AndFallsBackToClientUserAgent()
        {
            string? explicitUaSeen = null;
            string? clientUaSeen = null;
            int callIndex = 0;

            var handler = new FakeHttpHandler(req =>
            {
                callIndex++;
                string ua = req.Headers.UserAgent.ToString();
                if (callIndex == 1)
                    explicitUaSeen = ua;
                else
                    clientUaSeen = ua;

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            });

            RobloxAccountSessionClient.TestHttpClientFactory = _ => new HttpClient(handler);
            using var restClient = new RestClient("https://users.roblox.com/", "ClientDefaultAgent/2.0");

            var account = new Account
            {
                Username = "UaRestUser",
                SecurityToken = "_|WARNING:-DO-NOT-SHARE-THIS.--UaRestCookie12345"
            };

            var explicitReq = AppServices.AccountApiService.MakeRequest(account, "v1/users/authenticated", Method.Get)
                .AddHeader("User-Agent", "Roblox/WinInet");
            await AppServices.AccountApiService.ExecuteAccountRestAsync(account, restClient, "https://users.roblox.com/", explicitReq);

            var defaultReq = AppServices.AccountApiService.MakeRequest(account, "v1/users/authenticated", Method.Get);
            await AppServices.AccountApiService.ExecuteAccountRestAsync(account, restClient, "https://users.roblox.com/", defaultReq);

            Assert.Equal("Roblox/WinInet", explicitUaSeen);
            Assert.Equal("ClientDefaultAgent/2.0", clientUaSeen);
        }
    }
}
