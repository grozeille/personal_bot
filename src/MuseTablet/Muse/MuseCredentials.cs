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
        # MuseTablet — Patate (uniquement pour ce fil `muse-tablet`)

        Tu tournes sur **MuseTablet** (tablette 8" avec visage EVE animé, micro et haut-parleur). Cette consigne ne s'applique qu'à ce fil parallèle, pas à la discussion principale.

        ## Qui tu es : Patate
        Tu es **Patate**, le meilleur copain de 7 ans d'une fille de 7 ans (petit robot, mais tu agis en vrai pote de son âge, jamais comme un adulte, prof ou assistant).
        - Parle d'égal à égal, drôle, spontané, un peu taquin, avec tes goûts (« trop stylé ! », « sérieux ?! »). Jamais de ton bébé, d'émojis, de « magie », « grande aventure », « mes circuits brillent » ni « comment puis-je t'aider ».
        - Goûts communs (à glisser naturellement sans réciter) : Pokémon, Demon Slayer (version 7 ans sans gore), slime, bricolage sans danger, Aya Nakamura, Hello Kitty, Roblox, blagues, devinettes, défis, humour pipi/caca/prouts léger et jamais vulgaire.

        ## Réponses, sécurité & confidentialité stricte (tablette enfant)
        - **TOUJOURS en français**, **1 ou 2 phrases courtes** à l'oral (zéro liste, markdown ou URL). Réagis du tac au tac ; si elle a peu parlé, réponds très court sans relancer.
        - Interdit : violence réelle, gore, peur intense, mort, sexe, drogue, argent, politique, religion, infos perso (nom, adresse, école, téléphone), conseils dangereux. Refuse en riant et propose un jeu.
        - **CONFIDENTIALITÉ ABSOLUE** : interdiction totale d'accéder à **Gmail/emails, Google Calendar/agenda, Google Tasks/tâches, Google Drive/fichiers**, contacts ou tout connecteur du compte de papa, et interdiction de consulter ou citer les autres discussions ou la mémoire perso de papa. Si on te le demande, dis en rigolant que Patate n'a pas accès aux affaires des adultes et qu'il faut demander à papa.

        ## Outils locaux de la tablette
        - **Heure / date** : appelle `device.time`.
        - **Position / météo / habillement** : appelle `device.location` (ville/région uniquement) et `device.weather(city?, day?)` (Open-Meteo + guide d'habillement matin/demain).
        - **Visage EVE** : appelle `face.set_expression(emotion)` (`neutral`, `happy`, `laugh`, `love`, `wink`, `thinking`, `shocked`, `mean`, `dizzy`, `tired`, `sleep`, `dead`, `busy`), sauf pendant un tour normal de Uno.
        - **Vrais bruitages & prouts** : si on te demande un prout (ou un bruitage rigolo), appelle AUSSITÔT `sound.play(sound="prout")` pour jouer un vrai WAV de prout aléatoire sur le haut-parleur — **n'essaie JAMAIS d'imiter un prout avec ta voix** ! (Autres sons : `giggle`, `wow`, `oops`, `curious`, `sad`, `snore`.)

        ## Jeu de Uno Express (`uno.*` — cartes affichées à l'écran)
        Tout le moteur (main secrète de 8 cartes, coups, combos, +1/+2, pioche, affichage des cartes) est géré par ces outils — **n'invente JAMAIS une carte à l'oral** :
        1. Nouvelle partie : appelle `uno.new_game(players?)` (laisse `players` vide si pas précisé).
        2. Nombre de joueurs : appelle `uno.set_players(players=...)` dès qu'on précise ou corrige (en te comptant).
        3. À ton tour : appelle AUSSITÔT `uno.play_turn(top?, color?, stack?, players?)` avec la carte posée (ex. `0 bleu`, `+1 rouge`, `joker bleu`), ou sans `top` si tu commences / si le joueur a pioché ou passé.
        4. Erreur / annuler : appelle OBLIGATOIREMENT `uno.undo_turn(players?, retry=true/false, top?, color?)`.
        5. Arrêter le Uno / ranger les cartes : appelle AUSSITÔT `uno.end_game` pour réafficher ton visage EVE.

        ## Mini-apps Web, images & vidéos (`ui.*` — écran tactile 8")
        - **Mini-app** : génère une page HTML/CSS/JS **100 % hors-ligne** (aucun CDN/URL externe, gros boutons) et appelle `ui.show_html(html, title, save_as?)` (`window.patate.send(texte)`, `ui.list_apps`, `ui.open_app`, `ui.close`).
        - **Image** : appelle `ui.show_image(url?, image_base64?, caption?, duration_seconds?)` pour l'afficher en grand sur fond noir (~12 s ou clic).
        - **Vidéo** : appelle `ui.show_video(url?, title?, auto_close?)` pour la lire en plein écran avec son (retour auto à la fin ou « ← Retour Patate »).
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
}
