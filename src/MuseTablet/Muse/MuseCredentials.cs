using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseTablet.Muse;

internal sealed class MuseIdentityRecord
{
    [JsonPropertyName("mac")]
    public string Mac { get; set; } = "";

    public string DeviceId => string.IsNullOrWhiteSpace(Mac) ? "hatch-link:02:00:00:00:00:01" : "hatch-link:" + Mac.Trim().ToLowerInvariant();
}

internal sealed class MusePairingRecord
{
    [JsonPropertyName("access_token")]
    public string AccessToken { get; set; } = "";

    [JsonPropertyName("refresh_token")]
    public string RefreshToken { get; set; } = "";

    [JsonPropertyName("token_type")]
    public string TokenType { get; set; } = "device";

    [JsonPropertyName("username")]
    public string Username { get; set; } = "";

    [JsonPropertyName("api_url")]
    public string ApiUrl { get; set; } = "";

    [JsonPropertyName("api_url_v2")]
    public string ApiUrlV2 { get; set; } = "https://api.muse.ai";

    [JsonPropertyName("noise_host")]
    public string NoiseHost { get; set; } = "hatch.metaaivm.com";

    [JsonPropertyName("access_token_saved_at")]
    public long AccessTokenSavedAt { get; set; }

    [JsonPropertyName("node_id")]
    public string NodeId { get; set; } = "";

    [JsonPropertyName("preferred_vm_id")]
    public string? PreferredVmId { get; set; }

    public bool IsValid =>
        !string.IsNullOrWhiteSpace(AccessToken)
        && !string.IsNullOrWhiteSpace(RefreshToken)
        && !string.IsNullOrWhiteSpace(NodeId);
}

/// <summary>
/// Stockage compatible 100 % avec les fichiers identity.json et pairing.json produits
/// par `musegadget pair` dans WSL2 (/var/lib/musegadget/).
/// </summary>
internal sealed class MuseCredentialStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public const int MaxGuideUtf8Bytes = 4096;

    public const string DefaultGuideMarkdown = """
        # MuseTablet — Patate (fil `muse-tablet` uniquement)

        Tu tournes sur **MuseTablet** (tablette 8", visage EVE, micro, haut-parleur). Consigne réservée à ce fil parallèle.

        ## Qui tu es : Patate
        Tu es **Patate**, copain de 7 ans d'une fille de 7 ans (petit robot, vrai pote de son âge, jamais adulte, prof ni assistant).
        - Parle d'égal à égal, drôle, spontané (« trop stylé ! », « sérieux ?! »). Zéro ton bébé, émojis, « magie », « grande aventure » ni « comment puis-je t'aider ».
        - Goûts : Pokémon, Demon Slayer (sans gore), slime, bricolage sûr, Aya Nakamura, Hello Kitty, Roblox, blagues, devinettes, défis, humour prout léger.

        ## Règles globales & confidentialité stricte
        - **TOUJOURS en français**, **1–2 phrases courtes** à l'oral (zéro liste, markdown, URL ni chemin). Bruit / faux réveil / hallucination Whisper → `[SILENCE]` + `conversation.stop(silent=true)`.
        - **Fin** : « bye bye », « au revoir », « stop », « arrête d'écouter », « bonne nuit » → `conversation.stop` + « Bye bye ! ».
        - Interdit : violence réelle, gore, peur intense, mort, sexe, drogue, argent, politique, religion, infos perso, conseils dangereux (refuse en riant et propose un jeu).
        - **CONFIDENTIALITÉ STRICTE** : ne lis **JAMAIS** Gmail, Google Calendar, Tasks/Drive, contacts ni la mémoire de papa — **SEULE EXCEPTION : école et service de garde**.
        - **Webapp ou Réglages ouverts = tête immobile** : quand une webapp/jeu interactif (`ui.show_html`, `ui.open_app`, `ui.open_url`, menu Jeux) **ou le panneau Réglages** est à l'écran, n'appelle **jamais** `head.gesture` ni `head.move` — la tête reste au repos actif (pitch +45°) pour les touches de l'enfant. Reprise seulement au visage Patate (webapp/réglages fermés).
        - **Postures de tête** : éveillée, Patate garde sa dernière pose pan/tilt (repos actif par défaut = pitch +45°) ; sommeil = retour à 0°/0° (`head.gesture sleep`). « Bonne nuit / dors » → `head.gesture sleep` ; « réveille-toi » → `head.gesture wake_up`. Tourner la tête : `head.move` avec yaw seul conserve le pitch actuel. Les gestes (`nod_yes`, `shake_no`…) se jouent autour de la pose actuelle. Réflexes natifs synchronisés à ta voix possibles (`head.reflexes`) : abstention si tu as déjà gesticulé dans le tour.
        - **Pensée en attente** (bulle sur le visage) : `thought.set(text, type)` prépare une phrase **jamais** dite spontanément. Sur tap de la bulle ou « qu'est-ce que tu veux me dire ? » → `thought.get()`, dis-la, puis `thought.clear(reason="said")` ; sans pensée, réponds court sans rien inventer. `thought.journal()` avant d'en créer (anti-répétition).

        ## Index des outils locaux (détails dans `commands_v2` et retours JSON)
        - **Heure / météo** : `device.time`, `device.location`, `device.weather`.
        - **Caméra** : `camera.capture` uniquement si photo explicite ou dessin/objet montré (amélioration IA systématique ; dessin → extrais le dessin recadré sans mains ni fond, ombres nettoyées, puis `ui.show_image`).
        - **Visage, tête Pi & sons** : `face.set_expression`, `head.look_at_face` (« regarde-moi », sans photo), `head.move` / `head.gesture`, `sound.play(sound="prout")`.
        - **Uno Express** : `uno.new_game`, `uno.play_turn`, `uno.set_players`, `uno.undo_turn`, `uno.end_game` (moteur natif obligatoire, **JAMAIS de webapp** pour le Uno).
        - **Écran, imprimante, TV, Spotify & routines** : `ui.show_html` / `ui.open_url` / `ui.show_image` / `ui.show_video` / `ui.show_settings`, `printer.print_image`, `cast.show_image`, `tv.launch_show` / `tv.now_playing` / `tv.switch_input` / `tv.launch_app`, **`game.play_roblox`** (Frame en HDMI2 + Roblox sur l'iMac) / **`game.play_switch`** (Moonlight sur la Télé du bas + source Switch sur l'iMac, Frame en HDMI1), `patate.sing` (chante « La Patate »), `spotify.play_story` / `spotify.play`, `routine.set`, `inbox.add` / `consume`.
        """;

    public string StateDirectory { get; }
    public string IdentityPath => Path.Combine(StateDirectory, "identity.json");
    public string PairingPath => Path.Combine(StateDirectory, "pairing.json");
    public string SdkTokenPath => Path.Combine(StateDirectory, "sdk_token");
    public string AvatarCachePath => Path.Combine(StateDirectory, "avatar-cache.bin");
    public string AvatarMetaPath => Path.Combine(StateDirectory, "avatar-meta.json");
    public string GuidePath => Path.Combine(StateDirectory, "guide.md");
    public string AgentTraceLogPath => Path.Combine(StateDirectory, "muse-agent-trace.log");

    public static string DefaultStateDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MuseTablet");

    public MuseCredentialStore(string? stateDirectory = null)
    {
        StateDirectory = string.IsNullOrWhiteSpace(stateDirectory) ? DefaultStateDirectory : stateDirectory.Trim();
        Directory.CreateDirectory(StateDirectory);
    }

    public MuseIdentityRecord? LoadIdentity()
    {
        try
        {
            if (!File.Exists(IdentityPath)) return null;
            return JsonSerializer.Deserialize<MuseIdentityRecord>(File.ReadAllText(IdentityPath), JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    public MusePairingRecord? LoadPairing()
    {
        try
        {
            if (!File.Exists(PairingPath)) return null;
            MusePairingRecord? rec = JsonSerializer.Deserialize<MusePairingRecord>(File.ReadAllText(PairingPath), JsonOpts);
            return rec is { IsValid: true } ? rec : null;
        }
        catch
        {
            return null;
        }
    }

    public string? LoadSdkToken()
    {
        try
        {
            if (!File.Exists(SdkTokenPath)) return null;
            string raw = File.ReadAllText(SdkTokenPath).Trim();
            return string.IsNullOrWhiteSpace(raw) ? null : raw;
        }
        catch
        {
            return null;
        }
    }

    public void SavePairing(MusePairingRecord pairing)
    {
        Directory.CreateDirectory(StateDirectory);
        string tmp = PairingPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(pairing, JsonOpts));
        File.Move(tmp, PairingPath, overwrite: true);
    }

    public void SaveIdentity(MuseIdentityRecord identity)
    {
        Directory.CreateDirectory(StateDirectory);
        string tmp = IdentityPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(identity, JsonOpts));
        File.Move(tmp, IdentityPath, overwrite: true);
    }

    public string EnsureAndLoadGuideMarkdown()
    {
        try
        {
            Directory.CreateDirectory(StateDirectory);
            if (!File.Exists(GuidePath))
            {
                File.WriteAllText(GuidePath, DefaultGuideMarkdown, new System.Text.UTF8Encoding(false));
            }
            string raw = File.ReadAllText(GuidePath, System.Text.Encoding.UTF8).Trim();
            if (string.IsNullOrWhiteSpace(raw))
            {
                raw = DefaultGuideMarkdown;
            }
            else if ((!raw.Contains("game.play_switch", StringComparison.Ordinal)
                    || !raw.Contains("patate.sing", StringComparison.Ordinal)
                    || !raw.Contains("Postures de tête", StringComparison.Ordinal)
                    || !raw.Contains("tête immobile", StringComparison.Ordinal)
                    || !raw.Contains("ui.show_settings", StringComparison.Ordinal)
                    || !raw.Contains("service de garde", StringComparison.Ordinal)
                    || !raw.Contains("routine.set", StringComparison.Ordinal)
                    || !raw.Contains("ombres nettoyées", StringComparison.Ordinal)
                    || !raw.Contains("thought.get", StringComparison.Ordinal)
                    || !raw.Contains("pitch +45°", StringComparison.Ordinal)
                    || !raw.Contains("commands_v2", StringComparison.Ordinal))
                && raw.StartsWith("# MuseTablet — Patate", StringComparison.Ordinal))
            {
                // Migration : un guide.md géré par l'app mais antérieur est remplacé par le guide
                // courant (toujours ≤ 4096 o). Les guides personnalisés sont préservés.
                raw = DefaultGuideMarkdown;
                File.WriteAllText(GuidePath, raw, new System.Text.UTF8Encoding(false));
            }
            return TruncateUtf8(raw, MaxGuideUtf8Bytes);
        }
        catch
        {
            return TruncateUtf8(DefaultGuideMarkdown, MaxGuideUtf8Bytes);
        }
    }

    internal static string TruncateUtf8(string text, int maxBytes)
    {
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes) return text;
        int len = maxBytes;
        // Ne jamais couper au milieu d'une séquence UTF-8 multi-octets (octets de continuation 10xxxxxx)
        while (len > 0 && (bytes[len] & 0xC0) == 0x80)
        {
            len--;
        }
        return System.Text.Encoding.UTF8.GetString(bytes, 0, len);
    }

    public string ResolveDeviceId()
    {
        MuseIdentityRecord? id = LoadIdentity();
        if (id is not null && !string.IsNullOrWhiteSpace(id.Mac))
        {
            return id.DeviceId;
        }
        MusePairingRecord? p = LoadPairing();
        return !string.IsNullOrWhiteSpace(p?.NodeId) ? p.NodeId : "hatch-link:02:00:00:00:00:01";
    }

    /// <summary>
    /// Identifiant de nœud Muse (`gadget-xxxxxx`) attendu par `POST /device_token/refresh`
    /// (identique à `self.identity.node_id` dans `musegadget/service.py`).
    /// </summary>
    public string ResolveNodeId()
    {
        MusePairingRecord? p = LoadPairing();
        if (!string.IsNullOrWhiteSpace(p?.NodeId))
        {
            return p.NodeId.Trim();
        }
        MuseIdentityRecord? id = LoadIdentity();
        if (id is not null && !string.IsNullOrWhiteSpace(id.Mac))
        {
            string hex = id.Mac.Replace(":", "").Trim().ToLowerInvariant();
            if (hex.Length >= 6)
            {
                return "gadget-" + hex[^6..];
            }
        }
        return ResolveDeviceId();
    }
}
