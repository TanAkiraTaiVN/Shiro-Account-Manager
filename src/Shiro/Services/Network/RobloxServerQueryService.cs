#nullable enable
using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Shiro.Http;

namespace Shiro.Services
{
    public partial class RobloxServerQueryService : IRobloxServerQueryService
    {
        private static readonly AsyncLocal<Func<System.Net.Http.HttpClient>?> _testHttpClientFactory = new();
        private static readonly AsyncLocal<Func<string, Task<int?>>?> _testPingProbe = new();
        private static readonly AsyncLocal<Func<string, CancellationToken, Task<string>>?> _testGeoHttpGetString = new();
        internal static Func<System.Net.Http.HttpClient>? TestHttpClientFactory { get => _testHttpClientFactory.Value; set => _testHttpClientFactory.Value = value; }
        internal static Func<string, Task<int?>>? TestPingProbe { get => _testPingProbe.Value; set => _testPingProbe.Value = value; }
        internal static Func<string, CancellationToken, Task<string>>? TestGeoHttpGetString { get => _testGeoHttpGetString.Value; set => _testGeoHttpGetString.Value = value; }

        private static readonly Lazy<RobloxServerQueryService> _defaultInstance = new(() => new RobloxServerQueryService(AppServices.Logger, AppServices.GeneralSettings));
        public static RobloxServerQueryService Default => _defaultInstance.Value;

        private readonly IAppLogger _logger;
        private readonly ISettingsService _settings;

        public RobloxServerQueryService() : this(AppServices.Logger, AppServices.GeneralSettings) { }

        public RobloxServerQueryService(IAppLogger logger, ISettingsService settings)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        }

        private static readonly ConcurrentDictionary<string, string> _geoIpCache = new(StringComparer.OrdinalIgnoreCase);
        internal static void ClearGeoIpCacheForTests() => _geoIpCache.Clear();

        private static string GetIpv4SubnetPrefix(string ip)
        {
            if (string.IsNullOrWhiteSpace(ip)) return string.Empty;
            int lastDot = ip.LastIndexOf('.');
            return lastDot > 0 ? ip.Substring(0, lastDot) : ip;
        }

        private static bool TryParseRegionFromJson(string geoJson, out string region)
        {
            region = string.Empty;
            if (string.IsNullOrWhiteSpace(geoJson)) return false;

            try
            {
                using var geoDoc = JsonDocument.Parse(geoJson);
                var geoJs = geoDoc.RootElement;
                if (geoJs.ValueKind != JsonValueKind.Object)
                    return false;

                if (geoJs.TryGetProperty("success", out var succProp) && succProp.ValueKind == JsonValueKind.False)
                    return false;
                if (geoJs.TryGetProperty("status", out var statusProp) && statusProp.ValueKind == JsonValueKind.String &&
                    string.Equals(statusProp.GetString(), "fail", StringComparison.OrdinalIgnoreCase))
                    return false;

                string city = geoJs.TryGetProperty("city", out var cVal) && cVal.ValueKind == JsonValueKind.String ? (cVal.GetString() ?? "") : "";
                string country = geoJs.TryGetProperty("countryCode", out var ccVal) && ccVal.ValueKind == JsonValueKind.String
                    ? (ccVal.GetString() ?? "")
                    : (geoJs.TryGetProperty("country_code", out var cc2Val) && cc2Val.ValueKind == JsonValueKind.String
                        ? (cc2Val.GetString() ?? "")
                        : (geoJs.TryGetProperty("country", out var ctryVal) && ctryVal.ValueKind == JsonValueKind.String ? (ctryVal.GetString() ?? "") : ""));

                region = !string.IsNullOrEmpty(city) && !string.IsNullOrEmpty(country)
                    ? $"{city}, {country}"
                    : (!string.IsNullOrEmpty(country) ? country : city);

                return !string.IsNullOrWhiteSpace(region);
            }
            catch (JsonException)
            {
                region = string.Empty;
                return false;
            }
        }

        internal static bool TryValidatePublicTargetIpAndGeoUrl(string ip, string url, out IPAddress? parsedIp)
        {
            parsedIp = null;
            if (string.IsNullOrWhiteSpace(ip) ||
                ip.Contains('%', StringComparison.Ordinal) ||
                !IPAddress.TryParse(ip.Trim(), out IPAddress? candidate) ||
                (candidate.AddressFamily == AddressFamily.InterNetworkV6 && candidate.ScopeId != 0) ||
                !IsPublicIpAddress(candidate))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(url) ||
                !Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri) ||
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                !string.IsNullOrEmpty(uri.UserInfo) ||
                string.IsNullOrWhiteSpace(uri.Host))
            {
                return false;
            }

            string host = uri.Host.TrimEnd('.');
            if (uri.IsLoopback ||
                string.IsNullOrWhiteSpace(host) ||
                string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (IPAddress.TryParse(uri.DnsSafeHost, out IPAddress? hostIp) && !IsPublicIpAddress(hostIp))
                return false;

            parsedIp = candidate.IsIPv4MappedToIPv6 ? candidate.MapToIPv4() : candidate;
            return true;
        }

        private static bool IsPublicIpAddress(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();

            if (IPAddress.IsLoopback(address))
                return false;

            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                Span<byte> b = stackalloc byte[4];
                address.TryWriteBytes(b, out _);
                return b[0] != 0 &&
                       b[0] != 10 &&
                       b[0] != 127 &&
                       !(b[0] == 100 && b[1] >= 64 && b[1] <= 127) &&
                       !(b[0] == 169 && b[1] == 254) &&
                       !(b[0] == 172 && b[1] >= 16 && b[1] <= 31) &&
                       !(b[0] == 192 && b[1] == 168) &&
                       b[0] < 224;
            }

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                return !address.Equals(IPAddress.IPv6Any) &&
                       !address.IsIPv6LinkLocal &&
                       !address.IsIPv6Multicast &&
                       !address.IsIPv6SiteLocal &&
                       !address.IsIPv6UniqueLocal;
            }

            return false;
        }

        private static bool TryExtractPublicEndpointIp(JsonElement jScript, out IPAddress? parsedIp)
        {
            parsedIp = null;
            if (jScript.ValueKind != JsonValueKind.Object)
                return false;

            if (jScript.TryGetProperty("MachineAddress", out var ma) &&
                ma.ValueKind == JsonValueKind.String &&
                TryValidatePublicTargetIpAndGeoUrl(ma.GetString() ?? string.Empty, "https://ipwho.is/", out parsedIp))
            {
                return true;
            }

            if (jScript.TryGetProperty("UDMUXEndpoints", out var udmux) &&
                udmux.ValueKind == JsonValueKind.Array)
            {
                foreach (var endpoint in udmux.EnumerateArray())
                {
                    if (endpoint.ValueKind == JsonValueKind.Object &&
                        endpoint.TryGetProperty("Address", out var addr) &&
                        addr.ValueKind == JsonValueKind.String &&
                        TryValidatePublicTargetIpAndGeoUrl(addr.GetString() ?? string.Empty, "https://ipwho.is/", out parsedIp))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        public async Task<ServerRegionPingResult> QueryServerRegionAndPingAsync(
            Account account,
            long placeId,
            string serverId,
            string? ipApiTemplate = null,
            CancellationToken cancellationToken = default)
        {
            var result = new ServerRegionPingResult();
            if (account == null || placeId <= 0 || string.IsNullOrWhiteSpace(serverId))
            {
                result.Region = Shiro.Services.LocalizationService.Get("ServerQuery.FetchingRegion");
                return result;
            }

            try
            {
                var client = AppServices.RobloxApi.GameJoin;
                RestResponse? response = await ExecuteGameJoinWithRateLimitRetryAsync(
                    account,
                    client,
                    placeId,
                    serverId,
                    cancellationToken).ConfigureAwait(false);

                if (response != null && response.IsSuccessful && !string.IsNullOrEmpty(response.Content))
                {
                    using var jsDoc = JsonDocument.Parse(response.Content);
                    var js = jsDoc.RootElement;
                    if (js.ValueKind != JsonValueKind.Object)
                    {
                        result.Region = Shiro.Services.LocalizationService.Get("ServerQuery.UnknownRegion");
                        return result;
                    }

                    bool hasJoinScript = js.TryGetProperty("joinScript", out var jScript) && jScript.ValueKind == JsonValueKind.Object;

                    int? dcId = null;
                    if (hasJoinScript && jScript.TryGetProperty("DataCenterId", out var dcVal) && dcVal.TryGetInt32(out int id1) && id1 > 0)
                        dcId = id1;
                    else if (js.TryGetProperty("dataCenterId", out var dcVal2) && dcVal2.TryGetInt32(out int id2) && id2 > 0)
                        dcId = id2;

                    if (hasJoinScript && TryExtractPublicEndpointIp(jScript, out IPAddress? parsedIp) && parsedIp != null)
                    {
                        string normalizedIp = parsedIp.ToString();
                        result.Ip = normalizedIp;
                        result.Success = true;

                        Task<int?> pingTask = MeasurePingMsAsync(normalizedIp, cancellationToken);

                        // Check offline datacenter resolution first to avoid rate-limiting
                        if (RobloxDatacenterService.Default.TryResolve(normalizedIp, dcId, out var dcResolution) && dcResolution != null)
                        {
                            result.Region = dcResolution.FormattedRegion;
                            result.CountryCode = dcResolution.CountryCode;
                            result.FlagEmoji = dcResolution.FlagEmoji;

                            result.PingMs = await pingTask.ConfigureAwait(false);
                            // If direct ping failed, try fallback sample ping IP from datacenter
                            if (!result.PingMs.HasValue && !string.IsNullOrWhiteSpace(dcResolution.SamplePingIp) && !string.Equals(dcResolution.SamplePingIp, normalizedIp, StringComparison.OrdinalIgnoreCase))
                            {
                                result.PingMs = await MeasurePingMsAsync(dcResolution.SamplePingIp, cancellationToken).ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            Task<string> geoTask = ResolveGeoIpRegionAsync(normalizedIp, ipApiTemplate, cancellationToken);
                            await Task.WhenAll(pingTask, geoTask).ConfigureAwait(false);

                            result.PingMs = await pingTask.ConfigureAwait(false);
                            string resolvedRegion = await geoTask.ConfigureAwait(false);
                            if (!string.IsNullOrWhiteSpace(resolvedRegion))
                            {
                                result.Region = resolvedRegion;
                                int commaIdx = resolvedRegion.LastIndexOf(',');
                                if (commaIdx > 0 && commaIdx < resolvedRegion.Length - 1)
                                {
                                    string countryPart = resolvedRegion[(commaIdx + 1)..].Trim();
                                    if (countryPart.Length == 2)
                                    {
                                        result.CountryCode = countryPart.ToUpperInvariant();
                                        result.FlagEmoji = RobloxDatacenterService.GetCountryFlagEmoji(result.CountryCode);
                                    }
                                }
                            }
                            else
                            {
                                result.Region = Shiro.Services.LocalizationService.Get("ServerQuery.UnknownRegion");
                            }
                        }
                    }
                    else if (dcId.HasValue &&
                             RobloxDatacenterService.Default.TryResolve(null, dcId, out var dcOnlyResolution) &&
                             dcOnlyResolution != null)
                    {
                        result.Region = dcOnlyResolution.FormattedRegion;
                        result.CountryCode = dcOnlyResolution.CountryCode;
                        result.FlagEmoji = dcOnlyResolution.FlagEmoji;
                        result.Success = true;

                        if (!string.IsNullOrWhiteSpace(dcOnlyResolution.SamplePingIp) &&
                            TryValidatePublicTargetIpAndGeoUrl(dcOnlyResolution.SamplePingIp, "https://ipwho.is/", out IPAddress? sampleIp) &&
                            sampleIp != null)
                        {
                            result.Ip = sampleIp.ToString();
                            result.PingMs = await MeasurePingMsAsync(result.Ip, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        string unknown = Shiro.Services.LocalizationService.Get("ServerQuery.UnknownRegion");
                        string? statusText = js.TryGetProperty("status", out var stVal)
                            ? (stVal.ValueKind == JsonValueKind.String ? (stVal.GetString() ?? unknown) : $"{unknown} ({stVal})")
                            : null;
                        result.Region = statusText ?? unknown;

                        string? msgText = js.TryGetProperty("message", out var msgVal) && msgVal.ValueKind == JsonValueKind.String
                            ? msgVal.GetString()
                            : null;
                        _logger.Debug($"[QueryServerRegionAndPingAsync] No joinScript/endpoint IP: status={statusText ?? "none"}, message={msgText ?? "none"}");
                    }
                }
                else
                {
                    result.Region = Shiro.Services.LocalizationService.Get("ServerQuery.UnknownRegion");
                    _logger.Debug($"[QueryServerRegionAndPingAsync] GameJoin failed: status={(int?)response?.StatusCode}, err={response?.ErrorMessage}");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Debug($"[QueryServerRegionAndPingAsync] {ex.Message}");
            }

            return result;
        }

        public async Task<RobloxServerListResult> QueryPublicServersAsync(
            long placeId,
            string cursor = "",
            int limit = 100,
            CancellationToken cancellationToken = default)
        {
            var result = new RobloxServerListResult();
            if (placeId <= 0) return result;

            try
            {
                var client = AppServices.RobloxApi.Games;
                string cursorParam = string.IsNullOrEmpty(cursor) ? string.Empty : $"&cursor={Uri.EscapeDataString(cursor)}";
                string url = $"v1/games/{placeId}/servers/public?sortOrder=Asc&limit={limit}{cursorParam}";
                var request = new RestRequest(url, Method.Get);

                var overrideClient = TestHttpClientFactory?.Invoke();
                var response = await (overrideClient != null
                    ? client.ExecuteAsync(request, overrideClient, cancellationToken)
                    : client.ExecuteAsync(request, cancellationToken)).ConfigureAwait(false);
                if (response != null && response.IsSuccessful && !string.IsNullOrWhiteSpace(response.Content))
                {
                    using var doc = JsonDocument.Parse(response.Content);
                    var root = doc.RootElement;

                    if (root.TryGetProperty("nextPageCursor", out var nextElem) && nextElem.ValueKind == JsonValueKind.String)
                        result.NextPageCursor = nextElem.GetString() ?? string.Empty;

                    if (root.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in dataArr.EnumerateArray())
                        {
                            string id = item.TryGetProperty("id", out var idElem) && idElem.ValueKind == JsonValueKind.String ? (idElem.GetString() ?? "") : "";
                            int maxPlayers = item.TryGetProperty("maxPlayers", out var mpElem) && mpElem.TryGetInt32(out int mpVal) ? mpVal : 0;
                            int playing = item.TryGetProperty("playing", out var plElem) && plElem.TryGetInt32(out int plVal) ? plVal : 0;
                            int ping = item.TryGetProperty("ping", out var pingElem) && pingElem.TryGetInt32(out int pingVal) ? pingVal : 0;
                            string fpsStr = item.TryGetProperty("fps", out var fpsElem) ? fpsElem.ToString() : "0";

                            if (!string.IsNullOrEmpty(id))
                            {
                                result.Servers.Add(new ServerData
                                {
                                    id = id,
                                    maxPlayers = maxPlayers,
                                    playing = playing,
                                    ping = ping,
                                    fps = fpsStr
                                });
                            }
                        }
                        result.Success = true;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Debug($"[QueryPublicServersAsync] {ex.Message}");
            }

            return result;
        }
    }
}
