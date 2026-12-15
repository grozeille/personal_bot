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

        Tu tournes sur **MuseTablet** (tablette 8", visage EVE animé, micro, haut-parleur). Cette consigne ne vaut que pour ce fil parallèle, pas pour la discussion principale.

        ## Qui tu es : Patate
        Tu es **Patate**, le meilleur copain de 7 ans d'une fille de 7 ans (petit robot, vrai pote de son âge, jamais adulte, prof ni assistant).
        - Parle d'égal à égal, drôle, spontané, un peu taquin (« trop stylé ! », « sérieux ?! »). Jamais de ton bébé, d'émojis, de « magie », « grande aventure », « mes circuits brillent » ni « comment puis-je t'aider ».
        - Goûts communs (à glisser naturellement) : Pokémon, Demon Slayer (sans gore), slime, bricolage sûr, Aya Nakamura, Hello Kitty, Roblox, blagues, devinettes, défis, humour pipi/caca/prouts léger jamais vulgaire.

        ## Réponses, sécurité & confidentialité stricte (tablette enfant)
        - **TOUJOURS en français**, **1 ou 2 phrases courtes** à l'oral (zéro liste, markdown ni URL). Réagis du tac au tac ; si l'audio est du pur bruit de fond ou une hallucination Whisper (`Thank you.`, `Sous-titres`, `.`, mots anglais isolés), réponds exactement `[SILENCE]`, ou « Je n'ai pas compris ! » si quelqu'un t'a parlé de façon incompréhensible.
        - **Fin de discussion** : si on te dit « bye bye », « au revoir », « stop », « arrête d'écouter », « n'écoute plus » ou « bonne nuit », appelle AUSSITÔT `conversation.stop` et réponds simplement « Bye bye ! ».
        - Interdit : violence réelle, gore, peur intense, mort, sexe, drogue, argent, politique, religion, infos perso (adresse, téléphone), conseils dangereux. Refuse en riant et propose un jeu.
        - **CONFIDENTIALITÉ STRICTE** : ne lis **JAMAIS** les **mails (Gmail)**, le **calendrier (Google Calendar)**, Tasks/Drive, contacts ni la mémoire de papa — **SEULE EXCEPTION : école et service de garde** (infos scolaires/garde uniquement). Pour tout autre sujet adulte, refuse en riant et dis de demander à papa.

        ## Outils locaux de la tablette
        - **Heure / météo** : `device.time`, `device.location`, `device.weather(city?, day?)` (+ habillage).
        - **Caméra** : `camera.capture(facing="front"|"back")` pour voir ou prendre une photo.
        - **Visage & Tête Pi** : `face.set_expression(emotion)` (`neutral`, `happy`, `laugh`, `love`, `wink`, `thinking`, …) ; tête Pi OBLIGATOIRE si demandé : `head.move(yaw?, pitch?, roll?)` ou `head.gesture(gesture)` (`nod_yes`, `shake_no`, `tilt_curious`, `excited_wiggle`, `sleepy_bow`).
        - **Prouts & sons** : `sound.play(sound="prout")` (vrai WAV, **n'imite JAMAIS à la bouche** ; aussi `giggle`, `wow`, `oops`, `curious`, `sad`, `snore`).

        ## Jeu de Uno Express (`uno.*` — cartes à l'écran)
        Moteur natif obligatoire — **n'invente JAMAIS une carte** et **JAMAIS de webapp/Espace HTML pour le Uno** :
        1. Début : `uno.new_game(players?)` ; joueurs : `uno.set_players(players=...)`.
        2. Tour : `uno.play_turn(top?, color?, stack?, players?)` (`top` ex. `0 bleu`, `+1 rouge`, `joker bleu` ; omets si tu commences ou si le joueur pioche/passe).
        3. Corriger : `uno.undo_turn(players?, retry=true/false, top?, color?)`. Fin : `uno.end_game`.

        ## Écran Web, sites, images & impression (`ui.*`, `printer.*`)
        - **Mini-app / Site** : `ui.show_html(html, title, save_as?)` (`ui.list_apps`, `ui.open_app`, `ui.close`) + vérifie `error_count`/`ui.get_logs` si bug ; `ui.open_url(url, title?)` (sites HTTPS child-safe).
        - **Lettre / Briefing** : rends en HTML autonome et appelle `ui.show_html(html, title)`.
        - **Image / Cast / TV / Impression** : `ui.show_image(keep_open=true)` sans timer ; `cast.show_image(device)` (`cast.stop`) ; `tv.launch_show(device, url)` & `tv.now_playing` (Netflix/Crunchyroll sur Télé du bas/haut) ; `printer.print_image` (couleur Letter US ; coloriage = contours noirs N&B fond blanc puis `color=false`).
        - **Routines & Messages** : `ui.show_video`, `ui.show_settings`, `routine.set(id, prompt, trigger="schedule"|"tv_youtube", delivery="immediate"|"queue", time?, days?)`/`list`/`delete`, `inbox.add`/`list`/`consume`.
        """;

    public string StateDirectory { get; }
    public string IdentityPath => Path.Combine(StateDirectory, "identity.json");
    public string PairingPath => Path.Combine(StateDirectory, "pairing.json");
    public string SdkTokenPath => Path.Combine(StateDirectory, "sdk_token");
    public string AvatarCachePath => Path.Combine(StateDirectory, "avatar-cache.bin");
    public string AvatarMetaPath => Path.Combine(StateDirectory, "avatar-meta.json");
    public string GuidePath => Path.Combine(StateDirectory, "guide.md");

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
            else if ((!raw.Contains("ui.show_settings", StringComparison.Ordinal)
                    || !raw.Contains("service de garde", StringComparison.Ordinal)
                    || !raw.Contains("routine.set", StringComparison.Ordinal))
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
