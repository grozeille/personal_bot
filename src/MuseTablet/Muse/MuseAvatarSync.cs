using System.Text.Json;
using MuseTablet.Protocol;

namespace MuseTablet.Muse;

internal sealed record MuseAvatarIdentity(
    string MuseName,
    long UpdatedMs,
    string? ImageUrl);

/// <summary>
/// Synchronise l'avatar personnel de ton compte Muse via l'API Gadget officielle
/// (`GET /api/gadget/identity` sur ServiceType.ServiceGadget = 6, conforme à esp32/docs/avatar-sources.md)
/// et le met en cache local pour affichage immédiat et fonctionnement hors-ligne.
/// </summary>
internal sealed class MuseAvatarSync
{
    private sealed record AvatarCacheMeta(string MuseName, long UpdatedMs, string? ImageUrl);

    private readonly MuseCredentialStore _store;
    private readonly HttpClient _http;

    public MuseAvatarSync(MuseCredentialStore store, HttpClient? httpClient = null)
    {
        _store = store;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    }

    public (string MuseName, byte[]? ImageBytes) LoadCached()
    {
        string name = "Muse";
        try
        {
            if (File.Exists(_store.AvatarMetaPath))
            {
                AvatarCacheMeta? meta = JsonSerializer.Deserialize<AvatarCacheMeta>(File.ReadAllText(_store.AvatarMetaPath));
                if (!string.IsNullOrWhiteSpace(meta?.MuseName))
                {
                    name = meta.MuseName;
                }
            }
            if (File.Exists(_store.AvatarCachePath))
            {
                return (name, File.ReadAllBytes(_store.AvatarCachePath));
            }
        }
        catch
        {
        }
        return (name, null);
    }

    public async Task<(string MuseName, byte[]? ImageBytes, bool Updated)> SyncAsync(
        IMuseNoiseSession session,
        int targetSize = 512,
        CancellationToken ct = default)
    {
        MuseHttpReply reply = await session.RequestAsync(
            "GET", "/api/gadget/identity",
            service: MuseServiceType.ServiceGadget,
            ct: ct).ConfigureAwait(false);

        if (!reply.IsSuccess || reply.Body.Length == 0)
        {
            var cached = LoadCached();
            return (cached.MuseName, cached.ImageBytes, false);
        }

        MuseAvatarIdentity? identity = ParseIdentityJson(reply.BodyText, targetSize);
        if (identity is null)
        {
            var cached = LoadCached();
            return (cached.MuseName, cached.ImageBytes, false);
        }

        // Vérifie si la révision locale est déjà à jour.
        try
        {
            if (File.Exists(_store.AvatarMetaPath) && File.Exists(_store.AvatarCachePath))
            {
                AvatarCacheMeta? prev = JsonSerializer.Deserialize<AvatarCacheMeta>(File.ReadAllText(_store.AvatarMetaPath));
                if (prev is not null && prev.UpdatedMs == identity.UpdatedMs && prev.UpdatedMs > 0)
                {
                    return (identity.MuseName, await File.ReadAllBytesAsync(_store.AvatarCachePath, ct).ConfigureAwait(false), false);
                }
            }
        }
        catch
        {
        }

        byte[]? imgBytes = null;
        if (!string.IsNullOrWhiteSpace(identity.ImageUrl))
        {
            try
            {
                if (identity.ImageUrl.StartsWith("/", StringComparison.Ordinal))
                {
                    // Chemin relatif officiel Muse (/api/gadget/identity/avatar?...) servi sur Noise ServiceGadget.
                    MuseHttpReply avReply = await session.RequestAsync(
                        "GET",
                        identity.ImageUrl,
                        service: MuseServiceType.ServiceGadget,
                        ct: ct).ConfigureAwait(false);
                    if (avReply.IsSuccess && avReply.Body.Length > 0)
                    {
                        imgBytes = avReply.Body;
                    }
                }
                else
                {
                    imgBytes = await _http.GetByteArrayAsync(identity.ImageUrl, ct).ConfigureAwait(false);
                }

                if (imgBytes is { Length: > 0 })
                {
                    string tmp = _store.AvatarCachePath + ".tmp";
                    await File.WriteAllBytesAsync(tmp, imgBytes, ct).ConfigureAwait(false);
                    File.Move(tmp, _store.AvatarCachePath, overwrite: true);
                }
            }
            catch
            {
                imgBytes = LoadCached().ImageBytes;
            }
        }

        try
        {
            var meta = new AvatarCacheMeta(identity.MuseName, identity.UpdatedMs, identity.ImageUrl);
            string metaTmp = _store.AvatarMetaPath + ".tmp";
            await File.WriteAllTextAsync(metaTmp, JsonSerializer.Serialize(meta), ct).ConfigureAwait(false);
            File.Move(metaTmp, _store.AvatarMetaPath, overwrite: true);
        }
        catch
        {
        }

        return (identity.MuseName, imgBytes, imgBytes is { Length: > 0 });
    }

    internal static MuseAvatarIdentity? ParseIdentityJson(string json, int targetSize = 512)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("result", out JsonElement resEl) && resEl.ValueKind == JsonValueKind.Object)
            {
                root = resEl;
            }

            string name = TryGetString(root, "name") ?? TryGetString(root, "muse_name") ?? "Muse";
            long updatedMs = root.TryGetProperty("updated_ms", out JsonElement upEl) && upEl.TryGetInt64(out long u) ? u : 0;

            string? url = null;
            if (root.TryGetProperty("avatar", out JsonElement avEl) && avEl.ValueKind == JsonValueKind.Object)
            {
                if (avEl.TryGetProperty("image", out JsonElement imgEl))
                {
                    if (imgEl.ValueKind == JsonValueKind.String)
                    {
                        url = imgEl.GetString();
                    }
                    else if (imgEl.ValueKind == JsonValueKind.Object)
                    {
                        url = TryGetString(imgEl, "dark") ?? TryGetString(imgEl, "light");
                    }
                }

                // Sélection de la rendition WebP adaptée à targetSize (comme esp32/docs/avatar-sources.md).
                if (!string.IsNullOrWhiteSpace(url)
                    && avEl.TryGetProperty("still_renditions", out JsonElement rendEl)
                    && rendEl.ValueKind == JsonValueKind.Array)
                {
                    var sizes = new List<int>();
                    foreach (JsonElement sEl in rendEl.EnumerateArray())
                    {
                        if (sEl.TryGetInt32(out int s) && s > 0) sizes.Add(s);
                    }
                    if (sizes.Count > 0)
                    {
                        sizes.Sort();
                        int chosen = sizes.FirstOrDefault(s => s >= targetSize);
                        if (chosen == 0) chosen = sizes[^1];
                        string sep = url.Contains('?') ? "&" : "?";
                        url = $"{url}{sep}size={chosen}&format=webp";
                    }
                }
            }

            return new MuseAvatarIdentity(name, updatedMs, url);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? TryGetString(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString())
            ? el.GetString()!.Trim()
            : null;
}
