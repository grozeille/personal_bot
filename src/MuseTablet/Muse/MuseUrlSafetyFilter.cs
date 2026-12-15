using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseTablet.Muse;

internal sealed record UrlSafetyVerdict(
    bool Allowed,
    string Reason,
    string? NormalizedUrl = null,
    string? Host = null);

internal sealed class MuseUrlFilterConfig
{
    [JsonPropertyName("extraBlockedDomains")]
    public List<string>? ExtraBlockedDomains { get; set; }

    [JsonPropertyName("extraAllowedDomains")]
    public List<string>? ExtraAllowedDomains { get; set; }
}

/// <summary>
/// Filtre Child-Safe (Option 1) pour WebView2 / `ui.open_url` :
/// 1. HTTPS uniquement, jamais d'IP locale/LAN/loopback ni de schéma dangereux.
/// 2. Anti-pubs / anti-trackers et blocklist (sites adultes, paris, réseaux sociaux ouverts, achats).
/// 3. Vérification DNS Cloudflare Family (1.1.1.3 via DoH https://family.cloudflare-dns.com/dns-query,
///    qui retourne 0.0.0.0 pour tout domaine adulte ou malware), avec cache 15 min.
/// 4. Verrouillage au domaine de base (registrable domain) pour éviter toute dérive par clic sur bannière.
/// </summary>
internal sealed class MuseUrlSafetyFilter
{
    private const string CloudflareFamilyDohUrl = "https://family.cloudflare-dns.com/dns-query";
    private const string ConfigFileName = "url-filter.json";
    private static readonly TimeSpan DohCacheTtl = TimeSpan.FromMinutes(15);

    private static readonly HttpClient SharedDohHttp = CreateDohHttpClient();

    private static readonly HashSet<string> AdAndTrackerDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "doubleclick.net", "googlesyndication.com", "googleadservices.com", "adservice.google.com",
        "pagead2.googlesyndication.com", "tpc.googlesyndication.com",
        "taboola.com", "outbrain.com", "criteo.com", "criteo.net",
        "pubmatic.com", "rubiconproject.com", "openx.net", "adnxs.com", "adsrvr.org",
        "popads.net", "popcash.net", "propellerads.com", "mgid.com", "revcontent.com",
        "exoclick.com", "trafficjunky.net", "juicyads.com", "adsterra.com",
        "amazon-adsystem.com", "moatads.com", "scorecardresearch.com", "quantserve.com",
        "adsafeprotected.com", "casalemedia.com", "smartadserver.com", "teads.tv",
        "sharethrough.com", "33across.com", "indexww.com", "bidswitch.net",
    };

    private static readonly HashSet<string> BlockedVideoStreamingDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        // YouTube & variantes / lecteurs intégrés
        "youtube.com", "youtu.be", "youtube-nocookie.com", "youtubekids.com", "ytimg.com", "googlevideo.com",
        // SVOD / plateformes de streaming films, séries, animés, TV
        "netflix.com", "disneyplus.com", "primevideo.com", "crunchyroll.com", "funimation.com", "wakanim.tv", "adn.fr", "animationdigitalnetwork.com",
        "max.com", "hbomax.com", "hulu.com", "paramountplus.com", "peacocktv.com", "tv.apple.com",
        "crave.ca", "tou.tv", "clubillico.com", "illicoplus.ca", "noovo.ca", "telequebec.tv", "gem.cbc.ca",
        "canalplus.com", "mycanal.fr", "molotov.tv", "tf1.fr", "6play.fr", "m6plus.fr", "france.tv", "arte.tv",
        "rakuten.tv", "pluto.tv", "tubi.tv", "tubitv.com", "plex.tv", "fubo.tv", "starz.com", "mgmplus.com",
        // Plateformes vidéo UGC / replay / live
        "dailymotion.com", "dai.ly", "vimeo.com", "rumble.com", "odysee.com", "bitchute.com",
        "bilibili.com", "nicovideo.jp", "twitch.tv", "kick.com", "tiktok.com",
    };

    private static readonly HashSet<string> BlockedNavigationDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        // Contenu adulte / explicite
        "pornhub.com", "xvideos.com", "xnxx.com", "xhamster.com", "redtube.com", "youporn.com",
        "onlyfans.com", "chaturbate.com", "stripchat.com", "bongacams.com", "cam4.com",
        "rule34.xxx", "nhentai.net", "hanime.tv", "e621.net", "brazzers.com", "bangbros.com",
        // Réseaux sociaux / chats ouverts / forums non modérés
        "tiktok.com", "instagram.com", "facebook.com", "fb.com", "x.com", "twitter.com",
        "reddit.com", "4chan.org", "8kun.top", "snapchat.com", "discord.com", "discord.gg",
        "omegle.com", "ometv.chat", "chatroulette.com", "twitch.tv", "kick.com",
        "tinder.com", "bumble.com", "hinge.co", "grindr.com", "badoo.com",
        // Paris / casinos / achats
        "bet365.com", "draftkings.com", "fanduel.com", "pokerstars.com", "winamax.fr", "betclic.fr",
        "stake.com", "1xbet.com", "amazon.com", "amazon.fr", "amazon.ca", "temu.com", "shein.com",
        "aliexpress.com", "ebay.com", "ebay.fr",
    };

    private static readonly string[] BlockedHostOrPathTokens =
    {
        "porn", "xxx", "hentai", "nsfw", "chaturbate", "onlyfans", "xvideos", "xnxx",
        "casino", "gambling", "sportsbook", "erotic", "sexshop", "escort", "camgirl",
    };

    private static readonly HashSet<string> TwoPartPublicSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "co.uk", "org.uk", "ac.uk", "gov.uk",
        "com.au", "net.au", "org.au",
        "com.br", "com.mx", "com.ar", "com.tr", "com.cn", "com.tw", "com.hk", "com.sg",
        "co.jp", "ne.jp", "or.jp", "co.kr", "co.nz", "co.za", "co.in",
        "qc.ca", "on.ca",
    };

    private readonly HashSet<string> _extraBlocked = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _extraAllowed = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (bool Blocked, DateTime CachedUtc)> _dohCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, CancellationToken, Task<bool>> _dohBlockedChecker;

    public MuseUrlSafetyFilter(
        string? stateDirectory = null,
        Func<string, CancellationToken, Task<bool>>? dohBlockedCheckerOverride = null)
    {
        _dohBlockedChecker = dohBlockedCheckerOverride ?? QueryCloudflareFamilyBlockedAsync;
        if (!string.IsNullOrWhiteSpace(stateDirectory))
        {
            LoadCustomConfig(Path.Combine(stateDirectory, ConfigFileName));
        }
    }

    private static HttpClient CreateDohHttpClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(1600) };
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-json"));
        http.DefaultRequestHeaders.UserAgent.ParseAdd("MuseTablet/1.0");
        return http;
    }

    private void LoadCustomConfig(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            MuseUrlFilterConfig? cfg = JsonSerializer.Deserialize<MuseUrlFilterConfig>(File.ReadAllText(path));
            if (cfg?.ExtraBlockedDomains is not null)
            {
                foreach (string d in cfg.ExtraBlockedDomains)
                {
                    string clean = CleanDomain(d);
                    if (clean.Length > 0) _extraBlocked.Add(clean);
                }
            }
            if (cfg?.ExtraAllowedDomains is not null)
            {
                foreach (string d in cfg.ExtraAllowedDomains)
                {
                    string clean = CleanDomain(d);
                    if (clean.Length > 0) _extraAllowed.Add(clean);
                }
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// Valide une URL avant ouverture dans `ui.open_url` (HTTPS + pas LAN/IP + blocklist + Cloudflare Family 1.1.1.3 DoH).
    /// </summary>
    public async Task<UrlSafetyVerdict> ValidateNavigationUrlAsync(string? rawUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return new UrlSafetyVerdict(false, "URL vide.");
        }

        string trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
        {
            return new UrlSafetyVerdict(false, "URL invalide.");
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return new UrlSafetyVerdict(false, "Seules les URLs sécurisées https:// sont autorisées.");
        }

        string host = uri.IdnHost.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(host) || !host.Contains('.'))
        {
            return new UrlSafetyVerdict(false, "Nom de domaine invalide.");
        }

        if (IsLocalOrPrivateHost(host))
        {
            return new UrlSafetyVerdict(false, "Accès au réseau local / IP directe interdit.");
        }

        if (MatchesDomainSet(host, _extraBlocked))
        {
            return new UrlSafetyVerdict(false, $"Domaine bloqué par le filtre parental ({host}).");
        }

        bool explicitlyAllowed = MatchesDomainSet(host, _extraAllowed);
        if (!explicitlyAllowed)
        {
            if (MatchesDomainSet(host, BlockedVideoStreamingDomains))
            {
                return new UrlSafetyVerdict(false, $"Le streaming vidéo est volontairement bloqué sur la tablette ({host}).");
            }

            if (MatchesDomainSet(host, AdAndTrackerDomains) || MatchesDomainSet(host, BlockedNavigationDomains))
            {
                return new UrlSafetyVerdict(false, $"Site non autorisé sur la tablette enfant ({host}).");
            }

            string hostAndPath = (host + uri.AbsolutePath).ToLowerInvariant();
            foreach (string token in BlockedHostOrPathTokens)
            {
                if (ContainsBlockedToken(hostAndPath, token))
                {
                    return new UrlSafetyVerdict(false, $"URL refusée par le filtre enfant ({token}).");
                }
            }

            bool familyBlocked = await CheckCloudflareFamilyCachedAsync(host, ct).ConfigureAwait(false);
            if (familyBlocked)
            {
                return new UrlSafetyVerdict(false, $"Site bloqué par Cloudflare Family ({host}).");
            }
        }

        return new UrlSafetyVerdict(true, "OK", uri.AbsoluteUri, host);
    }

    /// <summary>
    /// Vérification synchrone ultra-rapide pour les sous-ressources (scripts, images, iframes) :
    /// laisse passer tous les CDN et assets normaux, bloque uniquement les pubs/trackers et sites bloqués.
    /// </summary>
    public bool IsSubresourceBlocked(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return false;
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out Uri? uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string host = uri.IdnHost.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(host)) return false;
        if (host.EndsWith(".musetablet.local", StringComparison.OrdinalIgnoreCase)) return false;

        if (IsLocalOrPrivateHost(host)) return true;
        if (MatchesDomainSet(host, _extraBlocked)) return true;
        if (MatchesDomainSet(host, _extraAllowed)) return false;
        if (MatchesDomainSet(host, AdAndTrackerDomains)) return true;
        if (MatchesDomainSet(host, BlockedVideoStreamingDomains)) return true;

        // Bloque aussi les domaines adultes/bloqués en sous-ressources (sans bloquer un éventuel bouton de partage/CDN neutre)
        if (MatchesDomainSet(host, BlockedNavigationDomains)) return true;
        if (_dohCache.TryGetValue(host, out var cached) && cached.Blocked && (DateTime.UtcNow - cached.CachedUtc) < DohCacheTtl)
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Vérifie qu'une navigation top-level déclenchée depuis un site ouvert via `ui.open_url`
    /// reste sur le même site (même domaine de base, ex. *.poki.com ou *.angrybirds.com) et n'est pas bloquée.
    /// </summary>
    public bool IsAllowedInSiteNavigation(string? targetUrl, string? allowedRootHost)
    {
        if (string.IsNullOrWhiteSpace(targetUrl) || string.IsNullOrWhiteSpace(allowedRootHost)) return false;
        if (!Uri.TryCreate(targetUrl.Trim(), UriKind.Absolute, out Uri? uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;

        string targetHost = uri.IdnHost.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(targetHost) || IsLocalOrPrivateHost(targetHost)) return false;
        if (IsSubresourceBlocked(targetUrl)) return false;

        string rootReg = GetRegistrableDomain(allowedRootHost);
        string targetReg = GetRegistrableDomain(targetHost);
        return string.Equals(rootReg, targetReg, StringComparison.OrdinalIgnoreCase);
    }

    internal static string GetRegistrableDomain(string host)
    {
        string clean = CleanDomain(host);
        if (clean.Length == 0) return "";
        string[] labels = clean.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length <= 2) return clean;
        string lastTwo = $"{labels[^2]}.{labels[^1]}";
        if (TwoPartPublicSuffixes.Contains(lastTwo) && labels.Length >= 3)
        {
            return $"{labels[^3]}.{lastTwo}";
        }
        return lastTwo;
    }

    internal static bool IsLocalOrPrivateHost(string host)
    {
        string clean = CleanDomain(host);
        if (clean.Length == 0) return true;
        if (clean == "localhost"
            || clean.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || clean.EndsWith(".lan", StringComparison.OrdinalIgnoreCase)
            || clean.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || clean.EndsWith(".home", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IPAddress.TryParse(clean, out IPAddress? ip))
        {
            // Bloque toute adresse IP directe (LAN, loopback, ou contournement DNS)
            return true;
        }

        return false;
    }

    private async Task<bool> CheckCloudflareFamilyCachedAsync(string host, CancellationToken ct)
    {
        DateTime now = DateTime.UtcNow;
        if (_dohCache.TryGetValue(host, out var cached) && (now - cached.CachedUtc) < DohCacheTtl)
        {
            return cached.Blocked;
        }

        bool blocked = false;
        try
        {
            blocked = await _dohBlockedChecker(host, ct).ConfigureAwait(false);
            _dohCache[host] = (blocked, now);
        }
        catch
        {
            // En cas de timeout réseau DoH, on ne bloque pas un site déjà validé par la blocklist locale
        }
        return blocked;
    }

    /// <summary>
    /// Interroge Cloudflare Family (1.1.1.3) en DNS-over-HTTPS :
    /// Cloudflare répond 0.0.0.0 (ou ::) pour les domaines adultes/malware bloqués.
    /// </summary>
    internal static async Task<bool> QueryCloudflareFamilyBlockedAsync(string host, CancellationToken ct)
    {
        string url = $"{CloudflareFamilyDohUrl}?name={Uri.EscapeDataString(host)}&type=A";
        using HttpResponseMessage resp = await SharedDohHttp.GetAsync(url, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return false;
        string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseCloudflareFamilyResponseIsBlocked(json);
    }

    internal static bool ParseCloudflareFamilyResponseIsBlocked(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("Answer", out JsonElement ansEl) && ansEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in ansEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string? data = item.TryGetProperty("data", out JsonElement d) && d.ValueKind == JsonValueKind.String
                        ? d.GetString()?.Trim()
                        : null;
                    if (data is "0.0.0.0" or "::")
                    {
                        return true;
                    }
                }
            }
            if (root.TryGetProperty("Comment", out JsonElement commEl) && commEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement c in commEl.EnumerateArray())
                {
                    if (c.ValueKind == JsonValueKind.String
                        && (c.GetString()?.Contains("Censored", StringComparison.OrdinalIgnoreCase) == true
                            || c.GetString()?.Contains("Filtered", StringComparison.OrdinalIgnoreCase) == true))
                    {
                        return true;
                    }
                }
            }
        }
        catch
        {
        }
        return false;
    }

    private static bool MatchesDomainSet(string host, HashSet<string> domains)
    {
        if (domains.Count == 0) return false;
        if (domains.Contains(host)) return true;
        int dot = host.IndexOf('.');
        while (dot > 0 && dot + 1 < host.Length)
        {
            string parent = host[(dot + 1)..];
            if (domains.Contains(parent)) return true;
            dot = host.IndexOf('.', dot + 1);
        }
        return false;
    }

    private static bool ContainsBlockedToken(string text, string token)
    {
        int idx = text.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        while (idx >= 0)
        {
            bool leftBound = idx == 0 || !char.IsLetter(text[idx - 1]);
            int end = idx + token.Length;
            bool rightBound = end >= text.Length || !char.IsLetter(text[end]);
            // Pour les mots-clés très spécifiques (porn, xxx, hentai, chaturbate...), toute occurrence suffit
            if (leftBound && rightBound || token is "porn" or "xxx" or "hentai" or "chaturbate" or "onlyfans" or "xvideos" or "xnxx")
            {
                return true;
            }
            idx = text.IndexOf(token, idx + 1, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static string CleanDomain(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? "" : raw.Trim().TrimStart('.').TrimEnd('.').ToLowerInvariant();
}
