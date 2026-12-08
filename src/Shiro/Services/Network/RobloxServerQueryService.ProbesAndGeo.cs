#nullable enable
using System;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Shiro.Http;

namespace Shiro.Services
{
    public partial class RobloxServerQueryService
    {
        internal static int GetRateLimitRetryDelayMs(RestResponse response)
        {
            const int defaultDelayMs = 1100;
            const int minDelayMs = 250;
            const int maxDelayMs = 2500;
            const long minUnixSeconds = -62_135_596_800L;
            const long maxUnixSeconds = 253_402_300_799L;

            if (response.Headers != null)
            {
                string? retryAfter = null;
                string? rateLimitReset = null;
                foreach (var h in response.Headers)
                {
                    if (string.Equals(h.Name, "Retry-After", StringComparison.OrdinalIgnoreCase))
                        retryAfter ??= h.Value?.ToString();
                    else if (string.Equals(h.Name, "x-ratelimit-reset", StringComparison.OrdinalIgnoreCase))
                        rateLimitReset ??= h.Value?.ToString();
                }

                if (!string.IsNullOrWhiteSpace(retryAfter))
                {
                    if (long.TryParse(retryAfter.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long retrySeconds))
                    {
                        if (retrySeconds <= 0)
                            return minDelayMs;
                        if (retrySeconds > (maxDelayMs / 1000L) + 1)
                            return maxDelayMs;
                        return (int)Math.Clamp(retrySeconds * 1000L, minDelayMs, maxDelayMs);
                    }

                    if (DateTimeOffset.TryParse(retryAfter.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset retryAt))
                    {
                        double deltaMs = (retryAt - DateTimeOffset.UtcNow).TotalMilliseconds;
                        if (double.IsNaN(deltaMs))
                            return defaultDelayMs;
                        return (int)Math.Clamp(deltaMs, (double)minDelayMs, (double)maxDelayMs);
                    }
                }

                if (!string.IsNullOrWhiteSpace(rateLimitReset) &&
                    long.TryParse(rateLimitReset.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long resetVal))
                {
                    double deltaMs;
                    if (resetVal > 1_000_000_000L)
                    {
                        long epochSeconds = resetVal > 1_000_000_000_000L ? resetVal / 1000L : resetVal;
                        if (epochSeconds < minUnixSeconds)
                            return minDelayMs;
                        if (epochSeconds > maxUnixSeconds)
                            return maxDelayMs;

                        try
                        {
                            deltaMs = (DateTimeOffset.FromUnixTimeSeconds(epochSeconds) - DateTimeOffset.UtcNow).TotalMilliseconds;
                        }
                        catch (ArgumentOutOfRangeException)
                        {
                            return maxDelayMs;
                        }
                    }
                    else
                    {
                        if (resetVal <= 0)
                            return minDelayMs;
                        if (resetVal > (maxDelayMs / 1000L) + 1)
                            return maxDelayMs;
                        deltaMs = resetVal * 1000.0;
                    }

                    return (int)Math.Clamp(deltaMs, (double)minDelayMs, (double)maxDelayMs);
                }
            }

            return defaultDelayMs;
        }

        private static void RecordGameJoinRateLimitHit(RestResponse response, string proxyScope)
        {
            RetryConditionHeaderValue? retryAfter = null;
            if (response.Headers != null)
            {
                foreach (var h in response.Headers)
                {
                    if (string.Equals(h.Name, "Retry-After", StringComparison.OrdinalIgnoreCase))
                    {
                        string? raw = h.Value?.ToString();
                        if (!string.IsNullOrWhiteSpace(raw) &&
                            RetryConditionHeaderValue.TryParse(raw.Trim(), out var parsed))
                        {
                            retryAfter = parsed;
                        }
                        break;
                    }
                }
            }

            RobloxRateLimitCoordinator.Instance.RecordRateLimitHitWithRetryAfter(
                RateLimitCategory.General,
                retryAfter,
                defaultBackoffSeconds: 4,
                proxyScope: proxyScope);
        }

        private static Task<RestResponse?> ExecuteGameJoinWithRateLimitRetryAsync(
            Account account,
            RestClient client,
            long placeId,
            string serverId,
            CancellationToken cancellationToken)
        {
            string proxyScope = RobloxRateLimitCoordinator.ResolveProxyScope(account);
            int minIntervalMs = RobloxAccountSessionClient.TestHttpClientFactory != null ? 0 : 150;

            return RobloxRateLimitCoordinator.Instance.ExecuteWithPacingAsync(
                RateLimitCategory.General,
                async () =>
                {
                    RestResponse? response = null;
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        string attemptId = Guid.NewGuid().ToString();
                        response = await RobloxCsrfRetryHelper.ExecuteWithCsrfRetryAsync(
                            account,
                            client,
                            "https://gamejoin.roblox.com/",
                            initialCsrfToken: null,
                            tok =>
                            {
                                var req = AppServices.AccountApiService.MakeRequest(account, "v1/join-game-instance", Method.Post)
                                    .AddHeader("Content-Type", "application/json")
                                    .AddHeader("User-Agent", "Roblox/WinInet")
                                    .AddJsonBody(new JoinGameInstancePayload(serverId, placeId, gameJoinAttemptId: attemptId, isTeleport: false));
                                if (!string.IsNullOrEmpty(tok))
                                    req.AddHeader("X-CSRF-TOKEN", tok);
                                return req;
                            },
                            cancellationToken).ConfigureAwait(false);

                        if (response?.StatusCode == HttpStatusCode.TooManyRequests)
                        {
                            if (attempt == 0)
                            {
                                int delayMs = GetRateLimitRetryDelayMs(response);
                                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                                continue;
                            }

                            RecordGameJoinRateLimitHit(response, proxyScope);
                            return response;
                        }

                        if (response?.IsSuccessful == true)
                        {
                            RobloxRateLimitCoordinator.Instance.RecordSuccess(RateLimitCategory.General, proxyScope);
                        }

                        return response;
                    }

                    return response;
                },
                proxyScope: proxyScope,
                minIntervalMs: minIntervalMs,
                cancellationToken: cancellationToken);
        }

        internal static async Task<int?> RacePingProbesAsync(
            Func<CancellationToken, Task<int?>> icmpProbe,
            Func<CancellationToken, Task<int?>> tcpProbe,
            CancellationToken cancellationToken = default)
        {
            using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task<int?> icmpTask = SafeRunProbeAsync(icmpProbe, raceCts.Token, cancellationToken);
            Task<int?> tcpTask = SafeRunProbeAsync(tcpProbe, raceCts.Token, cancellationToken);

            Task<int?> firstCompleted = await Task.WhenAny(icmpTask, tcpTask).ConfigureAwait(false);
            int? firstResult = await firstCompleted.ConfigureAwait(false);
            Task<int?> secondTask = ReferenceEquals(firstCompleted, icmpTask) ? tcpTask : icmpTask;
            if (firstResult.HasValue)
            {
                SafeExecuteHelper.Try(raceCts.Cancel);
                await secondTask.ConfigureAwait(false);
                return firstResult;
            }

            return await secondTask.ConfigureAwait(false);
        }

        private static async Task<int?> SafeRunProbeAsync(
            Func<CancellationToken, Task<int?>> probe,
            CancellationToken raceCt,
            CancellationToken callerCt)
        {
            try
            {
                return await probe(raceCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppServices.Logger.Debug("[RobloxServerQueryService] SafeRunProbeAsync failed", ex);
                return null;
            }
        }

        private async Task<int?> MeasurePingMsAsync(string ip, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(ip) ||
                !TryValidatePublicTargetIpAndGeoUrl(ip, "https://ipwho.is/", out IPAddress? parsedIp))
            {
                return null;
            }
            string normalizedIp = parsedIp!.ToString();
            if (TestPingProbe != null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return await TestPingProbe(normalizedIp).ConfigureAwait(false);
            }

            return await RacePingProbesAsync(
                icmpProbe: async ct =>
                {
                    try
                    {
                        using var pinger = new Ping();
                        var reply = await pinger.SendPingAsync(normalizedIp, TimeSpan.FromMilliseconds(250), cancellationToken: ct).ConfigureAwait(false);
                        if (reply.Status == IPStatus.Success)
                            return (int)reply.RoundtripTime;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (OperationCanceledException) { /* canceled by winning probe */ }
                    catch (Exception ex)
                    {
                        _logger.Debug($"[PingServer ICMP] {normalizedIp}: {ex.Message}");
                    }
                    return null;
                },
                tcpProbe: async ct =>
                {
                    try
                    {
                        var sw = Stopwatch.StartNew();
                        using var tcp = new TcpClient();
                        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        timeoutCts.CancelAfter(400);
                        await tcp.ConnectAsync(normalizedIp, 443, timeoutCts.Token).ConfigureAwait(false);
                        sw.Stop();
                        return (int)sw.ElapsedMilliseconds;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (OperationCanceledException) { /* canceled by winning probe or timeout */ }
                    catch (Exception ex)
                    {
                        _logger.Debug($"[PingServer TCP] {normalizedIp}: {ex.Message}");
                    }
                    return null;
                },
                cancellationToken).ConfigureAwait(false);
        }

        private async Task<string> ResolveGeoIpRegionAsync(string ip, string? ipApiTemplate, CancellationToken cancellationToken)
        {
            if (!TryValidatePublicTargetIpAndGeoUrl(ip, "https://ipwho.is/", out IPAddress? targetIp))
                return string.Empty;

            string normalizedIp = targetIp!.ToString();
            string subnetKey = GetIpv4SubnetPrefix(normalizedIp);
            if (_geoIpCache.TryGetValue(normalizedIp, out string? cachedRegion) ||
                (!string.IsNullOrEmpty(subnetKey) && _geoIpCache.TryGetValue(subnetKey, out cachedRegion) && cachedRegion != null))
            {
                return cachedRegion;
            }

            string ipLink = !string.IsNullOrWhiteSpace(ipApiTemplate)
                ? ipApiTemplate
                : (_settings.Get<string>("IPApiLink") ?? "https://ipwho.is/<ip>");

            try
            {
                string geoJson = string.Empty;
                string primaryUrl = ipLink.Replace("<ip>", normalizedIp);
                if (TryValidatePublicTargetIpAndGeoUrl(normalizedIp, primaryUrl, out IPAddress? primaryParsedIp))
                {
                    string safePrimaryUrl = ipLink.Replace("<ip>", primaryParsedIp!.ToString());
                    try
                    {
                        geoJson = TestGeoHttpGetString != null
                            ? await TestGeoHttpGetString(safePrimaryUrl, cancellationToken).ConfigureAwait(false)
                            : await SharedHttpClient.GetStringNoRedirectAsync(safePrimaryUrl, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.Debug($"[GeoIP primary] {normalizedIp}: {ex.Message}");
                    }
                }
                else
                {
                    _logger.Debug($"[GeoIP primary] Blocked invalid/non-HTTPS target: {normalizedIp}");
                }

                if (!TryParseRegionFromJson(geoJson, out string resolvedRegion) && !ipLink.Contains("ipwho.is", StringComparison.OrdinalIgnoreCase))
                {
                    string fbUrl = $"https://ipwho.is/{normalizedIp}";
                    if (TryValidatePublicTargetIpAndGeoUrl(normalizedIp, fbUrl, out IPAddress? fbParsedIp))
                    {
                        string safeFbUrl = $"https://ipwho.is/{fbParsedIp!.ToString()}";
                        string fallbackJson = TestGeoHttpGetString != null
                            ? await TestGeoHttpGetString(safeFbUrl, cancellationToken).ConfigureAwait(false)
                            : await SharedHttpClient.GetStringNoRedirectAsync(safeFbUrl, cancellationToken).ConfigureAwait(false);
                        TryParseRegionFromJson(fallbackJson, out resolvedRegion);
                    }
                }

                if (!string.IsNullOrWhiteSpace(resolvedRegion))
                {
                    if (_geoIpCache.Count > 2000)
                    {
                        foreach (string oldKey in _geoIpCache.Keys)
                        {
                            _geoIpCache.TryRemove(oldKey, out _);
                            if (_geoIpCache.Count < 1000)
                                break;
                        }
                    }
                    _geoIpCache[normalizedIp] = resolvedRegion;
                    if (!string.IsNullOrEmpty(subnetKey))
                        _geoIpCache[subnetKey] = resolvedRegion;
                    return resolvedRegion;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Debug($"[GeoIP] {normalizedIp}: {ex.Message}");
            }

            return string.Empty;
        }
    }
}
