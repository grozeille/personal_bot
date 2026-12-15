using System.Net;
using System.Text;
using System.Text.Json;

namespace MuseTablet.Muse;

internal sealed record MuseVmInfo(
    string VmId,
    string VmName,
    string VmUrl,
    string VmAuthToken,
    bool IsDefault,
    string VmState = "");

/// <summary>
/// Client HTTP vers l'API officielle Muse (https://api.muse.ai) :
/// - GET /fetch_vms (récupère la VM louée et le token bearer Noise)
/// - POST /device_token/refresh (rotation du couple access_token / refresh_token).
/// </summary>
internal sealed class MuseApiClient : IDisposable
{
    public const string DefaultApiBase = "https://api.muse.ai";
    public const string DefaultNoiseHost = "hatch.metaaivm.com";
    public const string UserAgent = "musegadget/0.1.0 (MuseTablet Windows win-x86) .NET/8.0";

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public MuseApiClient(HttpClient? httpClient = null)
    {
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    }

    public static string ResolveApiRoot(string? apiUrlV2)
    {
        if (string.IsNullOrWhiteSpace(apiUrlV2))
        {
            return DefaultApiBase;
        }
        string trimmed = apiUrlV2.Trim().TrimEnd('/');
        return trimmed.Equals("https://api.muse.ai", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("https://hatch-api.meta.ai", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : DefaultApiBase;
    }

    public static string ResolveNoiseHost(string? savedHost)
    {
        if (string.IsNullOrWhiteSpace(savedHost))
        {
            return DefaultNoiseHost;
        }
        string trimmed = savedHost.Trim();
        return trimmed.Equals(DefaultNoiseHost, StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : DefaultNoiseHost;
    }

    public async Task<(List<MuseVmInfo> Vms, HttpStatusCode? Status)> FetchVmsAsync(
        string accessToken,
        string? apiUrlV2 = null,
        CancellationToken ct = default)
    {
        string root = ResolveApiRoot(apiUrlV2);
        using var req = new HttpRequestMessage(HttpMethod.Get, root + "/fetch_vms");
        req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {accessToken}");
        req.Headers.TryAddWithoutValidation("X-API-Version", "1.0.0");
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);

        try
        {
            using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (new List<MuseVmInfo>(), resp.StatusCode);
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            JsonElement rootEl = doc.RootElement;
            if (!rootEl.TryGetProperty("vm_list", out JsonElement listEl) || listEl.ValueKind != JsonValueKind.Array)
            {
                return (new List<MuseVmInfo>(), resp.StatusCode);
            }

            var vms = new List<MuseVmInfo>();
            foreach (JsonElement entry in listEl.EnumerateArray())
            {
                string vmUrl = GetString(entry, "vm_ws_url") ?? GetString(entry, "vm_url") ?? "";
                string vmToken = GetString(entry, "vm_auth_token") ?? "";
                string vmId = GetString(entry, "vm_id") ?? "";
                string vmName = GetString(entry, "vm_name") ?? "";
                string vmState = GetString(entry, "vm_state") ?? "";
                bool isDefault = entry.TryGetProperty("default", out JsonElement defEl) && defEl.ValueKind == JsonValueKind.True;

                if (!string.IsNullOrEmpty(vmUrl) && !string.IsNullOrEmpty(vmToken))
                {
                    vms.Add(new MuseVmInfo(vmId, vmName, vmUrl, vmToken, isDefault, vmState));
                }
            }
            return (vms, resp.StatusCode);
        }
        catch (HttpRequestException)
        {
            return (new List<MuseVmInfo>(), null);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return (new List<MuseVmInfo>(), null);
        }
    }

    /// <summary>
    /// Rotation du token device avec déduplication du préfixe `hatch_refresh:` (exactement comme muse_api.py).
    /// </summary>
    public async Task<((string AccessToken, string RefreshToken)? Tokens, HttpStatusCode? Status)> RefreshDeviceTokenAsync(
        string refreshToken,
        string deviceId,
        string? apiUrlV2 = null,
        string? sdkToken = null,
        CancellationToken ct = default)
    {
        string root = ResolveApiRoot(apiUrlV2);
        int lastColon = refreshToken.LastIndexOf(':');
        string rawRefresh = lastColon >= 0 ? refreshToken[(lastColon + 1)..] : refreshToken;

        var bodyDict = new Dictionary<string, string> { ["device_id"] = deviceId };
        if (!string.IsNullOrWhiteSpace(sdkToken))
        {
            bodyDict["sdk_token"] = sdkToken.Trim();
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, root + "/device_token/refresh");
        req.Headers.TryAddWithoutValidation("Authorization", $"Bearer hatch_refresh:{rawRefresh}");
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Content = new StringContent(JsonSerializer.Serialize(bodyDict), Encoding.UTF8, "application/json");

        try
        {
            using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (null, resp.StatusCode);
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            JsonElement payload = doc.RootElement;
            if (payload.TryGetProperty("payload", out JsonElement nested) && nested.ValueKind == JsonValueKind.Object)
            {
                payload = nested;
            }
            string? newAccess = GetString(payload, "access_token");
            string? newRefresh = GetString(payload, "refresh_token");
            if (!string.IsNullOrEmpty(newAccess) && !string.IsNullOrEmpty(newRefresh))
            {
                return ((newAccess, newRefresh), resp.StatusCode);
            }
            return (null, resp.StatusCode);
        }
        catch (HttpRequestException)
        {
            return (null, null);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, null);
        }
    }

    private const long ProactiveRefreshAgeSeconds = 12 * 3600;

    /// <summary>Résout la VM active, avec rotation proactive (&gt;12 h) et refresh automatique sur 401.</summary>
    public async Task<MuseVmInfo> ResolveActiveVmAsync(
        MuseCredentialStore store,
        string? requestedVmId = null,
        CancellationToken ct = default)
    {
        MusePairingRecord pairing = store.LoadPairing()
            ?? throw new InvalidOperationException("Aucun appairage Muse trouvé (lance Appairer-MuseWsl.ps1).");

        // Rotation proactive avant expiration (identique à musegadget/service.py : device_id = node_id)
        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (pairing.AccessTokenSavedAt > 0 && nowUnix - pairing.AccessTokenSavedAt >= ProactiveRefreshAgeSeconds)
        {
            var (proactiveTokens, _) = await TryRefreshWithNodeFallbackAsync(store, pairing, ct).ConfigureAwait(false);
            if (proactiveTokens is not null)
            {
                pairing.AccessToken = proactiveTokens.Value.AccessToken;
                pairing.RefreshToken = proactiveTokens.Value.RefreshToken;
                pairing.AccessTokenSavedAt = nowUnix;
                store.SavePairing(pairing);
            }
        }

        var (vms, status) = await FetchVmsAsync(pairing.AccessToken, pairing.ApiUrlV2, ct).ConfigureAwait(false);
        if (status == HttpStatusCode.Unauthorized)
        {
            var (tokens, refreshStatus) = await TryRefreshWithNodeFallbackAsync(store, pairing, ct).ConfigureAwait(false);
            if (tokens is null)
            {
                throw new InvalidOperationException(
                    refreshStatus == HttpStatusCode.Unauthorized
                        ? "Session Muse expirée ou révoquée : ré-appaire l'appareil avec Appairer-MuseWsl.ps1."
                        : $"Échec du rafraîchissement de token Muse (HTTP {(int?)refreshStatus ?? 0}).");
            }

            pairing.AccessToken = tokens.Value.AccessToken;
            pairing.RefreshToken = tokens.Value.RefreshToken;
            pairing.AccessTokenSavedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            store.SavePairing(pairing);

            (vms, status) = await FetchVmsAsync(pairing.AccessToken, pairing.ApiUrlV2, ct).ConfigureAwait(false);
        }

        if (status is null)
        {
            throw new InvalidOperationException("Pas de connexion Wi-Fi / Internet.");
        }
        if (status != HttpStatusCode.OK || vms.Count == 0)
        {
            throw new InvalidOperationException($"Aucune VM Muse disponible (HTTP {(int)status}).");
        }

        string? wanted = !string.IsNullOrWhiteSpace(requestedVmId) ? requestedVmId.Trim() : pairing.PreferredVmId;
        if (!string.IsNullOrWhiteSpace(wanted))
        {
            MuseVmInfo? match = vms.FirstOrDefault(v => string.Equals(v.VmId, wanted, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        return vms.FirstOrDefault(v => v.IsDefault) ?? vms[0];
    }

    private async Task<((string AccessToken, string RefreshToken)? Tokens, HttpStatusCode? Status)> TryRefreshWithNodeFallbackAsync(
        MuseCredentialStore store,
        MusePairingRecord pairing,
        CancellationToken ct)
    {
        string nodeId = store.ResolveNodeId();
        string? sdkToken = store.LoadSdkToken();
        var primary = await RefreshDeviceTokenAsync(pairing.RefreshToken, nodeId, pairing.ApiUrlV2, sdkToken, ct).ConfigureAwait(false);
        if (primary.Tokens is not null || primary.Status != HttpStatusCode.Unauthorized)
        {
            return primary;
        }

        // Repli éventuel pour d'anciens appairages identifiés par hatch-link:<mac>
        string legacyId = store.ResolveDeviceId();
        if (!string.Equals(legacyId, nodeId, StringComparison.Ordinal))
        {
            return await RefreshDeviceTokenAsync(pairing.RefreshToken, legacyId, pairing.ApiUrlV2, sdkToken, ct).ConfigureAwait(false);
        }
        return primary;
    }

    private static string? GetString(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
