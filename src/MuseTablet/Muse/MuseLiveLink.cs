using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MuseTablet.Protocol;

namespace MuseTablet.Muse;

internal sealed record MuseAssistantReply(string MessageId, string Text);

/// <summary>
/// Connexion persistante Meta Muse (Noise_XX) conforme à musegadget/link_client.py :
/// - Canal de contrôle `POST /api/gadget/control` (`ServiceGadget`) + `link.register` :
///   * Fait apparaître la tablette en ligne dans *Devices* de l'app mobile Muse
///   * Expose la commande `face.set_expression` pour que Bob pilote directement le visage EVE
/// - Abonnement continu `POST /chat/subscribe` sur une discussion parallèle dédiée (`session_id`, ex. "muse-tablet") :
///   * Ne pollue jamais la discussion principale mobile/web
///   * Reçoit et enchaîne tous les messages de Bob (Message 1, Message 2, tâches de fond proactives)
/// - Envoi de notes vocales WAV via `POST /chat/stream` (`output_modality="voice"`, `device="mcu-wearable"`)
/// - Récupération TTS MP3 officielle via `GET /api/voice/tts-stream` (repli `/voice/tts-stream`).
/// </summary>
internal sealed class MuseLiveLink : IAsyncDisposable
{
    public const string DefaultSideChatSessionId = "muse-tablet";
    private const int MaxControlMessageBytes = 4 * 1024 * 1024;
    private static readonly string[] TerminalStatuses = { "completed", "done", "failed", "errored", "cancelled", "canceled", "interrupted", "stopped", "timeout" };

    private readonly MuseCredentialStore _store;
    private readonly MuseApiClient _api;
    private readonly MuseAvatarSync _avatarSync;
    private readonly MuseDeviceTools _tools;
    private readonly string? _requestedVmId;
    private readonly string? _rawSideChatId;
    private readonly string _displayName;
    private string? _sideChatSessionId;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _subscribeWake = new(0, 1);

    private readonly HashSet<string> _completedMessageIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _completedOrder = new();
    private readonly Queue<(string NormText, DateTime Utc)> _recentReplyTexts = new();
    private readonly ConcurrentDictionary<string, DateTime> _spaceFallbackRequested = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, CancellationToken, Task>? _textSenderOverride;
    private readonly object _seenLock = new();
    private readonly object _logLock = new();
    private readonly object _traceLock = new();
    private readonly object _activityLock = new();
    private readonly Dictionary<string, DateTime> _activeTasks = new(StringComparer.Ordinal);
    private bool _agentStatusBusy;
    private string _lastActivityText = "";
    private readonly string _logPath;
    private readonly string _agentTraceLogPath;
    private const long MaxAgentTraceLogBytes = 2 * 1024 * 1024;

    private volatile MuseNoiseSession? _session;
    private volatile bool _isConnected;
    private volatile bool _isRegistered;
    private volatile bool _sideChatMissing;
    private bool _personaHintSent;
    private string _deviceId = "";
    private Task? _runTask;

    public bool IsConnected => _isConnected;
    public bool IsRegistered => _isRegistered;
    public string? SideChatSessionId => _sideChatSessionId;
    public MuseDeviceTools DeviceTools => _tools;

    public event Action<bool, bool, string>? ConnectionChanged;      // (connected, registered, statusText)
    public event Action<string, byte[]?>? AvatarSynced;              // (museName, imageBytes)
    public event Action<string>? ExpressionCommandReceived;          // emotion name from Bob (link.invoke)
    public event Action<string, string, bool>? TranscriptUpdated;    // (messageId, text, isFinal)
    public event Action<string, bool>? AgentActivityChanged;         // (activityText, isBusy)
    public event Action<MuseAssistantReply>? AssistantReplyCompleted;
    public event Action? DeviceUnpaired;

    public MuseLiveLink(
        MuseCredentialStore store,
        MuseApiClient api,
        MuseAvatarSync avatarSync,
        string? requestedVmId = null,
        string? sideChatSessionId = DefaultSideChatSessionId,
        string displayName = "MuseTablet",
        MuseDeviceTools? deviceTools = null,
        Func<string, CancellationToken, Task>? textSenderOverride = null)
    {
        _store = store;
        _api = api;
        _avatarSync = avatarSync;
        _tools = deviceTools ?? new MuseDeviceTools(
            appsDirectory: Path.Combine(store.StateDirectory, "apps"),
            imageFetcher: FetchImageFromUrlOrNoiseAsync,
            routineStore: new MuseRoutineStore(store.StateDirectory));
        _tools.DiagnosticLog ??= Log;
        _textSenderOverride = textSenderOverride;
        _requestedVmId = requestedVmId;
        _rawSideChatId = string.IsNullOrWhiteSpace(sideChatSessionId) ? null : sideChatSessionId.Trim();
        _sideChatSessionId = _rawSideChatId is null ? null : NormalizeSideChatUuid(_rawSideChatId, "default");
        _displayName = displayName;
        _logPath = Path.Combine(store.StateDirectory, "muse.log");
        _agentTraceLogPath = store.AgentTraceLogPath;
    }

    /// <summary>
    /// Muse exige un UUID valide pour `session_id` sur /chat/subscribe et /chat/stream.
    /// Convertit un nom lisible (ex. "muse-tablet") en UUID déterministe stable par appareil.
    /// </summary>
    internal static string NormalizeSideChatUuid(string rawSessionId, string nodeId)
    {
        if (Guid.TryParse(rawSessionId.Trim(), out Guid parsed))
        {
            return parsed.ToString("D");
        }
        byte[] hash = System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes($"musetablet-sidechat:{nodeId}:{rawSessionId.Trim()}"));
        byte[] bytes = new byte[16];
        Buffer.BlockCopy(hash, 0, bytes, 0, 16);
        // RFC 4122 version 5 / variant 1
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        // Construct RFC-ordered GUID string directly
        return $"{bytes[0]:x2}{bytes[1]:x2}{bytes[2]:x2}{bytes[3]:x2}-{bytes[4]:x2}{bytes[5]:x2}-{bytes[6]:x2}{bytes[7]:x2}-{bytes[8]:x2}{bytes[9]:x2}-{bytes[10]:x2}{bytes[11]:x2}{bytes[12]:x2}{bytes[13]:x2}{bytes[14]:x2}{bytes[15]:x2}";
    }

    private void Log(string msg)
    {
        try
        {
            string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {msg}{Environment.NewLine}";
            lock (_logLock)
            {
                if (File.Exists(_logPath) && new FileInfo(_logPath).Length > 256 * 1024)
                {
                    File.WriteAllText(_logPath, "");
                }
                File.AppendAllText(_logPath, line, Encoding.UTF8);
            }
        }
        catch
        {
        }
    }

    internal static string SanitizeForAgentTrace(string? raw, int maxChars = 1200)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        // Masque tout blob base64 (ex. data_base64 JPEG/WAV) pour garder un journal lisible et compact
        string cleaned = Regex.Replace(
            raw,
            @"(""(?:data_base64|image_base64|video_base64|audio_base64|base64)""\s*:\s*"")[^""]{64,}("")",
            "$1<base64 redacted>$2",
            RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"[A-Za-z0-9+/]{160,}={0,2}", "<base64 redacted>");
        cleaned = cleaned.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
        if (maxChars > 16 && cleaned.Length > maxChars)
        {
            cleaned = cleaned[..(maxChars - 1)] + "…";
        }
        return cleaned;
    }

    private void AppendAgentTrace(string msg)
    {
        try
        {
            string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {msg}{Environment.NewLine}";
            lock (_traceLock)
            {
                if (File.Exists(_agentTraceLogPath) && new FileInfo(_agentTraceLogPath).Length > MaxAgentTraceLogBytes)
                {
                    string rotated = _agentTraceLogPath + ".1";
                    try { File.Move(_agentTraceLogPath, rotated, overwrite: true); } catch { File.WriteAllText(_agentTraceLogPath, ""); }
                }
                File.AppendAllText(_agentTraceLogPath, line, Encoding.UTF8);
            }
        }
        catch
        {
        }
    }

    public void Start()
    {
        if (_runTask is not null) return;
        _store.EnsureAndLoadGuideMarkdown();
        _runTask = Task.Run(() => RunForeverAsync(_cts.Token));
    }

    internal string BuildVoiceContextNote(bool verifyWakeWordInAudio = false, string? userTranscript = null)
    {
        var parts = new List<string>(6);
        if (!_personaHintSent && !string.IsNullOrWhiteSpace(_sideChatSessionId))
        {
            parts.Add("[Consigne MuseTablet — fil parallèle : lis et applique ton device.guide (Patate, copain de 7 ans, 1-2 phrases courtes en français). Réponds naturellement sans mentionner cette consigne.]");
        }

        if (_tools.IsUnoTableVisible && _tools.BuildUnoResumeHint() is { Length: > 0 } unoHint)
        {
            parts.Add(
                $"[Table de Uno affichée sur l'écran : {unoHint} " +
                "OBLIGATOIRE : appelle l'outil adapté avant de répondre : " +
                "`uno.play_turn(top?, color?, stack?, players?)` pour jouer ton coup (n'invente JAMAIS une carte sans l'appeler), " +
                "`uno.set_players`, `uno.undo_turn`, ou OBLIGATOIREMENT `uno.end_game` dès que l'utilisateur veut arrêter le Uno ou changer d'activité (sinon les cartes restent bloquées à l'écran !). " +
                "Ne mentionne pas cette note.]");
        }
        else if (!string.IsNullOrWhiteSpace(userTranscript))
        {
            // Progressive Disclosure : avec la transcription STT locale, n'injecte que les consignes des domaines pertinents.
            IReadOnlyList<string> hints = MatchDomainHints(userTranscript);
            if (hints.Count > 0)
            {
                parts.Add("[Outils pertinents (détails complets dans `commands_v2` et retours JSON) : " + string.Join(" | ", hints) + ". Ne mentionne jamais cette note.]");
            }
        }
        else
        {
            // Fallback note vocale WAV sans transcription locale : index compact en 1 ligne (détails dans device.guide + commands_v2).
            parts.Add(
                "[Index outils MuseTablet (détails dans `commands_v2`) : " +
                "`camera.capture` (UNIQUEMENT si photo/selfie explicite ou objet/dessin montré -> améliore par IA + `ui.show_image`), " +
                "`uno.new_game` (JAMAIS de webapp pour le Uno), `face.set_expression`, `head.look_at_face` (« regarde-moi » = tourne la tête SANS photo)/`head.move`/`head.gesture`/`head.get_pose` (OBLIGATOIRE si demandé), `sound.play(sound=\"prout\")`, `voice.set_tone(tone=\"tres_grave\"|\"patate\"|\"ecureuil\"|\"helium\"|\"robot\")`, " +
                "`patate.sing`, `spotify.play_story`/`play`/`control`/`add_favorite_playlist`, " +
                "`ui.open_url`/`ui.show_html`/`ui.get_logs`/`ui.show_games`/`ui.show_image`/`ui.show_video`/`ui.show_settings`, `printer.print_image`, `cast.show_image`, `tv.list_devices`/`tv.now_playing`/`tv.launch_show`/`tv.switch_input`/`tv.launch_app`, `game.play_roblox`/`game.play_switch`, " +
                "`routine.list`/`set`/`delete`, `inbox.add`/`list`/`consume`, `device.battery`, `thought.get`/`set`/`clear`/`journal` (bulle pensée : « qu'est-ce que tu veux me dire ? » -> thought.get, dis-la, puis thought.clear(reason=\"said\") ; jamais inventée). Ne mentionne jamais cette note.]");
        }

        int pendingInbox = _tools.Inbox.CountActive(DateTime.UtcNow);
        if (pendingInbox > 0)
        {
            parts.Add($"[Boîte à messages : {pendingInbox} message(s) en attente -> appelle `inbox.list` ou `inbox.consume` si on demande d'écouter les messages.]");
        }
        string? commandIndex = _tools.Routines.BuildCommandIndex();
        if (!string.IsNullOrWhiteSpace(commandIndex))
        {
            parts.Add($"[Commandes apprises (appelle `routine.list` pour lire leur prompt complet avant d'exécuter) : {commandIndex}.]");
        }
        if (!string.IsNullOrWhiteSpace(userTranscript))
        {
            string normUt = NormalizeForIntentMatch(userTranscript);
            if (normUt.Contains("tv", StringComparison.Ordinal) || normUt.Contains("tele", StringComparison.Ordinal)
                || normUt.Contains("samsung", StringComparison.Ordinal) || normUt.Contains("hdmi", StringComparison.Ordinal)
                || normUt.Contains("roblox", StringComparison.Ordinal) || normUt.Contains("switch", StringComparison.Ordinal)
                || normUt.Contains("crunchyroll", StringComparison.Ordinal) || normUt.Contains("netflix", StringComparison.Ordinal))
            {
                string? tvSummary = _tools.TvDevices.BuildContextSummary();
                if (!string.IsNullOrWhiteSpace(tvSummary))
                {
                    parts.Add($"[{tvSummary}]");
                }
            }
            if (_tools.DockDetector.IsDocked
                && (normUt.Contains("regard", StringComparison.Ordinal)
                    || normUt.Contains("tourne", StringComparison.Ordinal)
                    || normUt.Contains("montre", StringComparison.Ordinal)
                    || normUt.Contains("decri", StringComparison.Ordinal)
                    || normUt.Contains("piece", StringComparison.Ordinal)
                    || normUt.Contains("ou est", StringComparison.Ordinal)
                    || normUt.Contains("ou es", StringComparison.Ordinal)
                    || _tools.RoomMaps.TranscriptMentionsCurrentRoomLandmark(userTranscript)))
            {
                string? roomSummary = _tools.RoomMaps.BuildContextSummary();
                if (!string.IsNullOrWhiteSpace(roomSummary))
                {
                    parts.Add($"[{roomSummary}]");
                }
            }
        }

        parts.Add("[Confidentialité : n'accède JAMAIS aux mails ni au calendrier/agenda, SAUF pour l'école et le service de garde.]");
        if (verifyWakeWordInAudio)
        {
            parts.Add("[Vérification wake word : cet enregistrement vient d'un réveil vocal et commence par les 2 dernières secondes. Si tu n'entends PAS clairement « Hey Patate » ou « Patate » au début, OU si c'est du bruit / charabia / conversation à côté, appelle OBLIGATOIREMENT `conversation.stop(silent=true)` et réponds exactement [SILENCE].]");
        }
        else
        {
            parts.Add("[Fin/bruit : sur bye bye / au revoir / stop / arrête d'écouter -> appelle `conversation.stop(silent=false)` et dis « Bye bye ! ». Sur bonne nuit / dors / dodo -> appelle `head.gesture(gesture=\"sleep\")` ET `conversation.stop(silent=false)`, et dis « Bonne nuit ! ». Si bruit / TV / charabia / pas adressé à toi (jamais après un jeu/annonce à dire) -> appelle `conversation.stop(silent=true)` et réponds exactement [SILENCE].]");
        }
        return string.Join("\n", parts);
    }

    internal static IReadOnlyList<string> MatchDomainHints(string? transcript)
    {
        if (string.IsNullOrWhiteSpace(transcript)) return Array.Empty<string>();
        string norm = NormalizeForIntentMatch(transcript);
        if (norm.Length == 0) return Array.Empty<string>();
        string[] words = ExtractWords(norm);
        if (words.Length == 0) return Array.Empty<string>();

        var hints = new List<string>(3);

        bool isExplicitLookAtMe = HasWordPrefix(words, "regard")
            && (HasExactWord(words, "moi", "ici")
                || norm.Contains("par ici", StringComparison.Ordinal)
                || norm.Contains("vers moi", StringComparison.Ordinal))
            && !HasWordPrefix(words, "photo", "camera", "dessin", "montr", "selfie", "objectif")
            && !HasExactWord(words, "tiens", "objet", "feuille", "main", "mains");

        if (HasWordPrefix(words, "photo", "camera", "dessin", "montr", "selfie", "objectif")
            || HasExactWord(words, "vois", "voir", "tiens")
            || (HasWordPrefix(words, "regard") && !isExplicitLookAtMe))
        {
            hints.Add(
                "`camera.capture(facing=\"front\"|\"back\", frame_face=true|false)` (UNIQUEMENT si photo/selfie explicitement demandé ou objet/dessin montré ; pour « regarde-moi », utilise UNIQUEMENT `head.look_at_face`, zéro photo ; " +
                "annonce clairement à voix haute que tu prends la photo ET que tu vas préparer la photo améliorée, ex. « Je te prends en photo et je te prépare la photo améliorée ! » ; " +
                "mets `frame_face=true` pour photographier une personne/selfie afin que la tête du robot cadre automatiquement le visage en local, et `frame_face=false` pour un dessin/objet ; lis TOUJOURS la capture neuve par son `capture_id`, jamais un ancien fichier ; " +
                "après chaque photo, améliore-la par IA — et si c'est un DESSIN, extrais UNIQUEMENT le dessin sans mains/personne/fond en nettoyant les ombres — puis affiche via `ui.show_image(url=...)` (minuteur auto par défaut ; ne mets `keep_open=true` QUE si l'utilisateur demande explicitement de garder/laisser l'image affichée))");
        }

        if (HasExactWord(words, "uno", "carte", "cartes", "joker")
            || HasWordPrefix(words, "pioch"))
        {
            hints.Add("`uno.new_game(players?)` (moteur Uno natif OBLIGATOIRE, JAMAIS de webapp/HTML pour le Uno)");
        }

        if (HasWordPrefix(words, "spotify", "histoir", "musiq", "chanson", "chant", "playlist", "favori", "podcast", "reprend")
            || HasExactWord(words, "conte", "contes", "pause", "suivant", "suivante", "precedent", "precedente", "volume")
            || norm.Contains("passe partout", StringComparison.Ordinal)
            || norm.Contains("passe-partout", StringComparison.Ordinal))
        {
            hints.Add(
                "`patate.sing(action=\"start\"|\"stop\")` (OBLIGATOIRE quand on demande à Patate de chanter « ta chanson » ou « La Patate »), " +
                "`spotify.play_story(topic?, device?)` (OBLIGATOIRE pour lire/raconter une histoire), " +
                "`spotify.play(query?, uri?, shuffle?, device?)` (musique/favoris), `spotify.add/list/remove_favorite_playlist`, `spotify.search`/`control`");
        }

        if (HasWordPrefix(words, "imprim", "colori", "dessin", "affich")
            || HasExactWord(words, "feuille", "papier", "image", "images"))
        {
            hints.Add(
                "`ui.show_image(url?, caption?, duration_seconds?, keep_open?)` (minuteur auto ~15 s par défaut ; mets `keep_open=true` UNIQUEMENT si l'utilisateur demande explicitement de garder/laisser l'image affichée à l'écran), " +
                "`printer.print_image(url?, color?, copies?)` (version coloriage = génère N&B contours noirs nets sur fond blanc pur, affiche via `ui.show_image`, puis imprime `color=false`)");
        }

        if (HasWordPrefix(words, "tele", "chromecast", "netflix", "crunchyroll", "youtube", "episod", "samsung", "roblox", "allum")
            || HasExactWord(words, "tv", "cast", "caster", "serie", "series", "anime", "animes", "hdmi", "hdmi1", "hdmi2", "hdmi3", "hdmi4", "switch"))
        {
            hints.Add(
                "`tv.list_devices()`, `tv.switch_input(input, device?, power_on?)` (allume automatiquement la TV Samsung si éteinte/en veille), " +
                "`cast.show_image(device, url?, title?)`/`list_devices`/`stop`, " +
                "`tv.now_playing(device?)`/`launch_app(device, app)`/`launch_show(device, url, platform?, title?)` (Google TV)");
        }

        if (HasWordPrefix(words, "boug", "tourn", "pench", "hoch", "secou", "visag", "grimac", "prout", "bruit", "regard", "dorm", "dodo", "reveill", "posit", "angl", "inclin", "orient", "moteur", "servo", "support", "socl", "dock", "attach", "detach")
            || HasExactWord(words, "tete", "gauche", "droite", "face", "pete", "peter", "pet", "son", "sons", "dors", "nuit", "pan", "tilt", "pitch", "yaw", "bras", "base"))
        {
            hints.Add(
                "`head.look_at_face()` (OBLIGATOIRE pour « regarde-moi » / « tourne-toi vers moi » / « trouve mon visage » : tourne Pan+Tilt vers le visage SANS prendre de photo — n'appelle JAMAIS `camera.capture` pour ça), " +
                "`head.get_pose()` (position actuelle des moteurs pan/yaw et tilt/pitch, limites, relaxed, dock_state), " +
                "`head.check_dock()` (vérifie via un micro-pan ±4° + gyroscope si la tablette est fixée sur son bras motorisé), " +
                "`head.idle_scan(enabled?, after_minutes?, interval_minutes?, quiet_hours?)` (configure ou lit le balayage de présence autonome en inactivité, désactivé par défaut), " +
                "`head.reflexes(enabled?)` (réflexes natifs oui/non/je-ne-sais-pas synchronisés à ta voix, un geste sobre par réponse, jamais pendant une webapp ; pas besoin d'appeler head.gesture pour un oui/non ordinaire), " +
                "`head.move(yaw?, pitch?, roll?)` / `head.gesture(gesture)` (OBLIGATOIRE dès qu'on demande de bouger la tête ; `nod_yes` et `shake_no` font déjà 2 mouvements en UN SEUL appel — ne les appelle JAMAIS deux fois ; éveillée, Patate garde sa dernière pose pan/tilt ; repos actif par défaut = pitch +45, dors -> head.gesture sleep, réveille-toi -> wake_up, regarder à gauche/droite = head.move yaw seul, le pitch actuel est conservé automatiquement), " +
                "`face.set_expression(emotion)`, `sound.play(sound=\"prout\")` (vrai WAV, jamais imité à la bouche)");
        }

        if (HasWordPrefix(words, "pens")
            || norm.Contains("veux me dire", StringComparison.Ordinal)
            || norm.Contains("a me dire", StringComparison.Ordinal)
            || norm.Contains("quelque chose a dire", StringComparison.Ordinal)
            || norm.Contains("quelque chose a me dire", StringComparison.Ordinal)
            || HasExactWord(words, "bulle"))
        {
            hints.Add(
                "`thought.get()` (OBLIGATOIRE quand l'enfant touche la bulle de pensée ou demande « qu'est-ce que tu veux me dire ? » : si une pensée existe, dis-la à voix haute avec ton ton habituel en 1-2 phrases courtes puis `thought.clear(reason=\"said\")` ; si `thought.get()` renvoie null, réponds honnêtement et court que tu n'as rien de spécial à dire — n'invente JAMAIS une pensée sur le moment), " +
                "`thought.set(text, type?, expires_hours?)` (prépare une pensée pour plus tard : bulle affichée, JAMAIS dite spontanément, quelques-unes par jour maximum), `thought.journal(days?)` (avant thought.set : évite les répétitions)");
        }

        if (HasWordPrefix(words, "piec", "salon", "chambr", "cuisin", "bureau", "cartograph", "reper", "scanner", "plafond")
            || HasExactWord(words, "scan", "endroit", "maison")
            || norm.Contains("ou es tu", StringComparison.Ordinal)
            || norm.Contains("ou suis", StringComparison.Ordinal)
            || norm.Contains("sais ou", StringComparison.Ordinal))
        {
            hints.Add(
                "`room.look_at(landmark)` (OBLIGATOIRE pour regarder un objet/repère connu de la pièce : applique le décalage base Δyaw et les coordonnées absolues de rooms.json ; si le retour indique `visual_fallback=true`, lis la photo jointe via `capture_id` et appelle `head.move` pour recadrer si le repère est décalé ou absent), " +
                "`room.recenter()` (recalibre localement le décalage Δyaw si la tablette a été décalée sur le bureau, 0 token IA), " +
                "`room.scan(pitch?)` (scan panoramique 5x2 avant+arrière en mosaïque JPEG étiquetée), " +
                "`room.save_map(room_name?, room_id?, summary?, ceiling_pitch?, landmarks)` (enregistre la pièce, son résumé, le repère plafond optionnel et ses repères dans rooms.json), " +
                "`room.set_ceiling(pitch?, room_id?)` (mémorise l'angle du plafond actuel ou donné sans effacer les repères ; repère uniquement, pas une limite pour suivre quelqu'un debout), " +
                "`room.list()` (pièces connues, résumé, plafond et repères)");
        }

        if (HasWordPrefix(words, "batteri", "charg", "pourcent", "autonomi", "branch", "debranch", "secteur")
            || HasExactWord(words, "pile", "piles", "energie", "jus"))
        {
            hints.Add("`device.battery()` (niveau de batterie exact de la tablette en %, secteur/en charge, autonomie restante)");
        }

        if (HasWordPrefix(words, "tonalit", "grave", "aigu", "ecureuil", "chipmunk", "helium", "moustiq", "lutin", "ogre", "souris", "robot", "ordinat", "droid", "vocod")
            || HasExactWord(words, "voix", "ton", "ordi"))
        {
            hints.Add(
                "`voice.set_tone(tone=\"tres_grave\"|\"patate\"|\"ecureuil\"|\"helium\"|\"robot\")` (OBLIGATOIRE dès qu'on demande de parler plus grave/aigu/très aigu/hélium/normal/écureuil/robot/ordinateur ; s'applique immédiatement à ta réponse et reste actif jusqu'au prochain changement)");
        }

        if (HasWordPrefix(words, "routin", "rappel", "messag", "notif", "boit", "ecout", "automati", "apprend", "command")
            || norm.Contains("chaque matin", StringComparison.Ordinal)
            || norm.Contains("chaque jour", StringComparison.Ordinal)
            || norm.Contains("tous les jours", StringComparison.Ordinal)
            || norm.Contains("veut dire", StringComparison.Ordinal))
        {
            hints.Add(
                "`routine.list`/`set(id, prompt, trigger=\"schedule\"|\"tv_youtube\"|\"command\", triggers?, delivery=\"immediate\"|\"queue\", time?, days?)`/`delete`, " +
                "`inbox.add`/`list`/`consume` (OBLIGATOIRE d'appeler `inbox.consume` quand on demande d'écouter les messages)");
        }

        if (HasWordPrefix(words, "applicat", "internet", "parametr", "reglag", "micro", "lettr", "video", "bug")
            || HasExactWord(words, "jeu", "jeux", "app", "apps", "site", "sites", "web", "page", "voix")
            || norm.Contains("marche pas", StringComparison.Ordinal))
        {
            hints.Add(
                "`ui.open_url(url, title?)` (HTTPS enfant), `ui.show_html(html, title)`/`get_logs`/`list_apps`/`open_app`/`delete_app`/`close`, `ui.show_games` (menu 🎮 : affiche UNIQUEMENT les webapps `patate-*`), " +
                "`ui.show_video`, `ui.show_settings(tab=\"audio\"|\"stt\"|\"routines\"|\"spotify\")` — QUAND TU CRÉES une webapp/jeu à rejouer, nomme TOUJOURS le fichier avec le préfixe `patate-` (ex. `patate-memoire`), sinon il n'apparaîtra pas dans le menu Jeux. QUAND UNE WEBAPP INTERACTIVE OU LES RÉGLAGES SONT À L'ÉCRAN : ne bouge surtout pas la tête (ni head.gesture ni head.move), reste immobile au repos actif pour les interactions tactiles de l'enfant");
        }

        return hints;
    }

    private static string NormalizeForIntentMatch(string text)
    {
        string formD = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(formD.Length);
        foreach (char c in formD)
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark)
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }
        return sb.ToString();
    }

    private static string[] ExtractWords(string normalizedText)
    {
        var list = new List<string>(16);
        int start = -1;
        for (int i = 0; i <= normalizedText.Length; i++)
        {
            bool isWordChar = i < normalizedText.Length && char.IsLetterOrDigit(normalizedText[i]);
            if (isWordChar && start < 0)
            {
                start = i;
            }
            else if (!isWordChar && start >= 0)
            {
                list.Add(normalizedText[start..i]);
                start = -1;
            }
        }
        return list.ToArray();
    }

    private static bool HasExactWord(string[] words, params string[] targets)
    {
        foreach (string w in words)
        {
            foreach (string t in targets)
            {
                if (string.Equals(w, t, StringComparison.Ordinal)) return true;
            }
        }
        return false;
    }

    private static bool HasWordPrefix(string[] words, params string[] prefixes)
    {
        foreach (string w in words)
        {
            foreach (string p in prefixes)
            {
                if (w.StartsWith(p, StringComparison.Ordinal)) return true;
            }
        }
        return false;
    }

    public Func<string?>? ActiveWebAppContextHintProvider { get; set; }

    internal const string SpeakerFaceContextHint =
        "[Contexte visuel silencieux — interlocuteur (speaker_face.jpg) : miniature webcam discrète de la personne qui te parle. " +
        "Identifie silencieusement qui c'est (ex. Mathias/papa, maman, Mayssam, ou personne inconnue) uniquement pour adapter naturellement la suite de la discussion (prénom, ton, contexte). " +
        "RÈGLES STRICTES : ne mentionne JAMAIS cette photo, ne dis PAS que tu la vois ni qui elle est (jamais « oui je te vois, tu es papa ») sauf si la personne te le demande explicitement ; " +
        "n'améliore PAS cette image par IA et n'appelle PAS ui.show_image dessus. Réponds normalement à son message.]";

    /// <summary>Envoie une note vocale WAV 16/24 kHz dans le side chat dédié (ou chat principal si null).</summary>
    public async Task SendVoiceNoteAsync(
        byte[] wavBytes,
        bool verifyWakeWordInAudio = false,
        CancellationToken ct = default,
        byte[]? speakerFaceJpeg = null)
    {
        MuseNoiseSession session = _session ?? throw new InvalidOperationException("Session Muse non connectée.");

        bool hasSpeakerFace = speakerFaceJpeg is { Length: > 0 };
        string contextNote = BuildVoiceContextNote(verifyWakeWordInAudio);
        if (ActiveWebAppContextHintProvider?.Invoke() is { Length: > 0 } webAppHint)
        {
            contextNote = string.IsNullOrWhiteSpace(contextNote)
                ? webAppHint
                : $"{contextNote}\n{webAppHint}";
        }
        if (hasSpeakerFace)
        {
            contextNote = string.IsNullOrWhiteSpace(contextNote)
                ? SpeakerFaceContextHint
                : $"{contextNote}\n{SpeakerFaceContextHint}";
        }
        var items = new List<object>(hasSpeakerFace ? 3 : 2);
        if (!string.IsNullOrWhiteSpace(contextNote))
        {
            items.Add(new { type = "text", text = contextNote });
        }
        items.Add(new
        {
            type = "file",
            mime_type = "audio/wav",
            filename = "voice_note.wav",
            data_base64 = Convert.ToBase64String(wavBytes),
        });
        if (hasSpeakerFace)
        {
            items.Add(new
            {
                type = "image",
                mime_type = "image/jpeg",
                filename = "speaker_face.jpg",
                data_base64 = Convert.ToBase64String(speakerFaceJpeg!),
            });
        }

        var payload = new Dictionary<string, object?>
        {
            ["message"] = contextNote,
            ["device_id"] = _deviceId,
            ["output_modality"] = "voice",
            ["device"] = "mcu-wearable",
            ["items"] = items,
        };
        if (!string.IsNullOrWhiteSpace(_sideChatSessionId))
        {
            payload["session_id"] = _sideChatSessionId;
        }

        // Autorise la réponse vocale répétée à passer le filtre anti-doublon texte (même phrase que le message silencieux)
        lock (_seenLock)
        {
            _recentReplyTexts.Clear();
        }

        MuseHttpReply reply = await session.RequestAsync(
            "POST",
            "/chat/stream",
            JsonSerializer.SerializeToUtf8Bytes(payload),
            MuseServiceType.ServiceDaemon,
            new[] { new MuseHeader("Content-Type", "application/json") },
            ct).ConfigureAwait(false);

        if (!reply.IsSuccess)
        {
            Log($"/chat/stream FAILED HTTP {reply.Status}: {reply.BodyText}");
            throw new IOException($"Muse /chat/stream refusé (HTTP {reply.Status}).");
        }
        _personaHintSent = true;
        Log(hasSpeakerFace
            ? $"/chat/stream OK HTTP {reply.Status} (session_id={_sideChatSessionId ?? "(main)"}, speakerFaceBytes={speakerFaceJpeg!.Length})"
            : $"/chat/stream OK HTTP {reply.Status} (session_id={_sideChatSessionId ?? "(main)"})");

        // Si la discussion parallèle vient d'être créée par ce premier message, réveiller l'abonnement /chat/subscribe.
        if (_sideChatMissing)
        {
            _sideChatMissing = false;
            try { _subscribeWake.Release(); } catch (SemaphoreFullException) { }
        }
    }

    /// <summary>
    /// Envoie une phrase déjà transcrite par le serveur STT local PC (`MuseSttServer`)
    /// tout en conservant `output_modality = "voice"` (Patate répond en vocal + outils).
    /// Ajoute une note discrète indiquant à Muse de corriger mentalement les fautes phonétiques STT.
    /// </summary>
    public async Task SendVoiceTranscriptAsync(
        string transcript,
        CancellationToken ct = default,
        byte[]? speakerFaceJpeg = null)
    {
        if (string.IsNullOrWhiteSpace(transcript)) return;
        MuseNoiseSession session = _session ?? throw new InvalidOperationException("Session Muse non connectée.");

        bool hasSpeakerFace = speakerFaceJpeg is { Length: > 0 };
        string contextNote = BuildVoiceContextNote(userTranscript: transcript);
        if (ActiveWebAppContextHintProvider?.Invoke() is { Length: > 0 } webAppHint)
        {
            contextNote = string.IsNullOrWhiteSpace(contextNote)
                ? webAppHint
                : $"{contextNote}\n{webAppHint}";
        }
        string fullMessage = BuildSttTranscriptMessage(contextNote, transcript, hasSpeakerFace);

        var payload = new Dictionary<string, object?>
        {
            ["message"] = fullMessage,
            ["device_id"] = !string.IsNullOrEmpty(_deviceId) ? _deviceId : _store.ResolveDeviceId(),
            ["output_modality"] = "voice",
            ["device"] = "mcu-wearable",
        };
        if (hasSpeakerFace)
        {
            payload["items"] = new object[]
            {
                new { type = "text", text = fullMessage },
                new
                {
                    type = "image",
                    mime_type = "image/jpeg",
                    filename = "speaker_face.jpg",
                    data_base64 = Convert.ToBase64String(speakerFaceJpeg!),
                },
            };
        }
        if (!string.IsNullOrWhiteSpace(_sideChatSessionId))
        {
            payload["session_id"] = _sideChatSessionId;
        }

        // Autorise la réponse vocale répétée à passer le filtre anti-doublon texte (même phrase que le message silencieux)
        lock (_seenLock)
        {
            _recentReplyTexts.Clear();
        }

        MuseHttpReply reply = await session.RequestAsync(
            "POST",
            "/chat/stream",
            JsonSerializer.SerializeToUtf8Bytes(payload),
            MuseServiceType.ServiceDaemon,
            new[] { new MuseHeader("Content-Type", "application/json") },
            ct).ConfigureAwait(false);

        if (!reply.IsSuccess)
        {
            Log($"/chat/stream (stt) FAILED HTTP {reply.Status}: {reply.BodyText}");
            throw new IOException($"Muse /chat/stream STT refusé (HTTP {reply.Status}).");
        }
        _personaHintSent = true;
        Log(hasSpeakerFace
            ? $"/chat/stream (stt) OK HTTP {reply.Status} speakerFaceBytes={speakerFaceJpeg!.Length} text=\"{transcript.Trim()}\""
            : $"/chat/stream (stt) OK HTTP {reply.Status} text=\"{transcript.Trim()}\"");

        if (_sideChatMissing)
        {
            _sideChatMissing = false;
            try { _subscribeWake.Release(); } catch (SemaphoreFullException) { }
        }
    }

    internal static string BuildSttTranscriptMessage(string contextNote, string transcript, bool hasSpeakerFace = false)
    {
        const string sttHint =
            "[Transcription vocale STT locale : ce texte provient d'une reconnaissance vocale locale et peut contenir des approximations phonétiques (ex. voix d'enfant ou noms propres). Corrige mentalement les erreurs évidentes sans jamais mentionner cette note.]";
        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(contextNote)) parts.Add(contextNote);
        parts.Add(sttHint);
        if (hasSpeakerFace) parts.Add(SpeakerFaceContextHint);
        parts.Add(transcript.Trim());
        return string.Join("\n", parts);
    }

    /// <summary>
    /// Déclenche une routine locale (`routines.json`) :
    /// - mode `immediate` : demande à Muse de parler spontanément (`output_modality = "voice"`).
    /// - mode `queue` : exécution silencieuse (`output_modality = "text"`) ; si Muse a un message utile,
    ///   il appelle `inbox.add(...)` et répond `[SILENCE]`, sinon il répond simplement `[SILENCE]`.
    /// </summary>
    public async Task SendRoutinePromptAsync(
        MuseRoutine routine,
        bool fromPending = false,
        string? eventContext = null,
        CancellationToken ct = default)
    {
        MuseNoiseSession session = _session ?? throw new InvalidOperationException("Session Muse non connectée.");
        string contextNote = BuildVoiceContextNote(userTranscript: $"{routine.Prompt} {eventContext}");
        bool queuedMode = routine.IsQueuedDelivery && !fromPending;
        string eventBlock = string.IsNullOrWhiteSpace(eventContext) ? "" : $" Contexte événement : {eventContext}.";

        string routineMsg;
        if (routine.IsCommandTrigger)
        {
            routineMsg =
                $"{contextNote}\n" +
                $"[Outil / commande « {routine.Label} » (id={routine.Id}) lancé manuellement : exécute la consigne suivante puis confirme brièvement à voix haute en français ce qui a réussi ou échoué.\n" +
                $"Consigne : {routine.Prompt}]";
        }
        else if (queuedMode)
        {
            routineMsg =
                $"{contextNote}\n" +
                $"[Routine SILENCIEUSE en file d'attente déclenchée à {DateTime.Now:HH:mm} ({routine.Label}, id={routine.Id}, trigger={routine.Trigger}).{eventBlock} " +
                "MODE SILENCIEUX : ne parle PAS à voix haute ! Exécute la consigne ci-dessous. " +
                $"Si tu as une vraie info/nouveauté utile à dire plus tard, appelle `inbox.add(title=..., message=..., source_routine_id=\"{routine.Id}\")` (en 1-2 phrases naturelles françaises prêtes à être lues plus tard). " +
                "Si rien n'est nouveau ou pertinent, n'appelle PAS `inbox.add`. Dans TOUS les cas, termine ta réponse par exactement `[SILENCE]`.\n" +
                $"Consigne : {routine.Prompt}]";
        }
        else
        {
            string deliveryHint = fromPending
                ? "Tu avais ce message en attente (visage orange) et on vient de te réveiller pour l'écouter : dis-le directement avec enthousiasme sans demander « comment puis-je t'aider » ni mentionner cette consigne technique"
                : "Parle spontanément et chaleureusement en 1-2 phrases courtes sans mentionner que c'est une consigne technique (si la consigne ne s'applique pas, réponds exactement [SILENCE])";
            routineMsg =
                $"{contextNote}\n" +
                $"[Routine proactive déclenchée à {DateTime.Now:HH:mm} ({routine.Label}, id={routine.Id}, trigger={routine.Trigger}).{eventBlock} " +
                $"{deliveryHint} : {routine.Prompt}]";
        }

        var payload = new Dictionary<string, object?>
        {
            ["message"] = routineMsg,
            ["device_id"] = !string.IsNullOrEmpty(_deviceId) ? _deviceId : _store.ResolveDeviceId(),
            ["output_modality"] = queuedMode ? "text" : "voice",
            ["device"] = "mcu-wearable",
        };
        if (!string.IsNullOrWhiteSpace(_sideChatSessionId))
        {
            payload["session_id"] = _sideChatSessionId;
        }

        if (!queuedMode)
        {
            lock (_seenLock)
            {
                _recentReplyTexts.Clear();
            }
        }

        MuseHttpReply reply = await session.RequestAsync(
            "POST",
            "/chat/stream",
            JsonSerializer.SerializeToUtf8Bytes(payload),
            MuseServiceType.ServiceDaemon,
            new[] { new MuseHeader("Content-Type", "application/json") },
            ct).ConfigureAwait(false);

        if (!reply.IsSuccess)
        {
            Log($"/chat/stream (routine:{routine.Id}) FAILED HTTP {reply.Status}: {reply.BodyText}");
            throw new IOException($"Muse /chat/stream routine refusé (HTTP {reply.Status}).");
        }
        _personaHintSent = true;
        Log($"/chat/stream (routine:{routine.Id}, delivery={routine.Delivery}, trigger={routine.Trigger}) OK HTTP {reply.Status}");

        if (_sideChatMissing)
        {
            _sideChatMissing = false;
            try { _subscribeWake.Release(); } catch (SemaphoreFullException) { }
        }
    }

    /// <summary>
    /// Envoie une consigne système ciblée (veille silencieuse VF, suggestion en fin de conversation,
    /// ou arbitrage YouTube enfant sur Google TV). Si `voiceOutput=false`, demande à Muse de ne pas générer de voix.
    /// </summary>
    public async Task SendSystemDirectiveAsync(string tag, string directive, bool voiceOutput = true, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(directive)) return;
        MuseNoiseSession session = _session ?? throw new InvalidOperationException("Session Muse non connectée.");
        string contextNote = BuildVoiceContextNote(userTranscript: directive);
        string msg = $"{contextNote}\n[{tag}] {directive}";

        var payload = new Dictionary<string, object?>
        {
            ["message"] = msg,
            ["device_id"] = !string.IsNullOrEmpty(_deviceId) ? _deviceId : _store.ResolveDeviceId(),
            ["output_modality"] = voiceOutput ? "voice" : "text",
            ["device"] = "mcu-wearable",
        };
        if (!string.IsNullOrWhiteSpace(_sideChatSessionId))
        {
            payload["session_id"] = _sideChatSessionId;
        }

        if (voiceOutput)
        {
            lock (_seenLock) _recentReplyTexts.Clear();
        }

        MuseHttpReply reply = await session.RequestAsync(
            "POST",
            "/chat/stream",
            JsonSerializer.SerializeToUtf8Bytes(payload),
            MuseServiceType.ServiceDaemon,
            new[] { new MuseHeader("Content-Type", "application/json") },
            ct).ConfigureAwait(false);

        if (!reply.IsSuccess)
        {
            Log($"/chat/stream ({tag}) FAILED HTTP {reply.Status}: {reply.BodyText}");
            throw new IOException($"Muse /chat/stream ({tag}) refusé (HTTP {reply.Status}).");
        }
        _personaHintSent = true;
        Log($"/chat/stream ({tag}, voice={voiceOutput}) OK HTTP {reply.Status}");

        if (_sideChatMissing)
        {
            _sideChatMissing = false;
            try { _subscribeWake.Release(); } catch (SemaphoreFullException) { }
        }
    }

    /// <summary>
    /// Envoie une ou plusieurs mosaïques panoramiques haute définition en pièces jointes via `POST /chat/stream`
    /// (contourne la limite stricte de 256 Ko de `/api/gadget/control`).
    /// </summary>
    public async Task SendRoomScanMosaicsAsync(
        IReadOnlyList<(byte[] JpegBytes, string Filename)> mosaics,
        string directive,
        bool voiceOutput = false,
        CancellationToken ct = default)
    {
        if (mosaics is null || mosaics.Count == 0) throw new ArgumentException("Aucune mosaïque.", nameof(mosaics));
        MuseNoiseSession session = _session ?? throw new InvalidOperationException("Session Muse non connectée.");

        string contextNote = BuildVoiceContextNote(userTranscript: directive);
        string msg = $"{contextNote}\n[Cartographie de la pièce — {mosaics.Count} mosaïque(s) HD jointe(s)]\n{directive.Trim()}";

        var items = new List<object>(1 + mosaics.Count)
        {
            new { type = "text", text = msg },
        };
        foreach (var (jpeg, filename) in mosaics)
        {
            if (jpeg is not { Length: > 0 }) continue;
            items.Add(new
            {
                type = "image",
                mime_type = "image/jpeg",
                filename,
                data_base64 = Convert.ToBase64String(jpeg),
            });
        }

        var payload = new Dictionary<string, object?>
        {
            ["message"] = msg,
            ["device_id"] = !string.IsNullOrEmpty(_deviceId) ? _deviceId : _store.ResolveDeviceId(),
            ["output_modality"] = voiceOutput ? "voice" : "text",
            ["device"] = "mcu-wearable",
            ["items"] = items,
        };
        if (!string.IsNullOrWhiteSpace(_sideChatSessionId))
        {
            payload["session_id"] = _sideChatSessionId;
        }

        if (voiceOutput)
        {
            lock (_seenLock) _recentReplyTexts.Clear();
        }

        MuseHttpReply reply = await session.RequestAsync(
            "POST",
            "/chat/stream",
            JsonSerializer.SerializeToUtf8Bytes(payload),
            MuseServiceType.ServiceDaemon,
            new[] { new MuseHeader("Content-Type", "application/json") },
            ct).ConfigureAwait(false);

        if (!reply.IsSuccess)
        {
            Log($"/chat/stream (room-scan-hd) FAILED HTTP {reply.Status}: {reply.BodyText}");
            throw new IOException($"Muse /chat/stream (room-scan-hd) refusé (HTTP {reply.Status}).");
        }
        _personaHintSent = true;
        Log($"/chat/stream (room-scan-hd, count={mosaics.Count}, voice={voiceOutput}) OK HTTP {reply.Status}");

        if (_sideChatMissing)
        {
            _sideChatMissing = false;
            try { _subscribeWake.Release(); } catch (SemaphoreFullException) { }
        }
    }

    /// <summary>Envoie une photo JPEG/PNG directement dans la discussion Muse (bouton photo tactile).</summary>
    public async Task SendImageAsync(
        byte[] imageBytes,
        string mimeType = "image/jpeg",
        string? message = null,
        string filename = "photo.jpg",
        CancellationToken ct = default)
    {
        if (imageBytes is not { Length: > 0 }) throw new ArgumentException("Image vide.", nameof(imageBytes));
        MuseNoiseSession session = _session ?? throw new InvalidOperationException("Session Muse non connectée.");

        string fullText = string.IsNullOrWhiteSpace(message)
            ? "[Bouton Photo tablette — ACTION OBLIGATOIRE] " +
              "Ne réponds PAS seulement par une phrase ! Tu DOIS appeler ton outil de génération/édition d'image IA sur la photo ci-jointe avant de répondre : " +
              "1) Si la photo montre un DESSIN tenu à la main ou sur feuille : extrais UNIQUEMENT le dessin recadré et redressé sur une feuille blanche propre, " +
              "retire complètement les mains, la personne et tout décor en fond, et nettoie au mieux les ombres, plis et reflets en gardant fidèlement les traits et couleurs réels (sans rien inventer). " +
              "2) Sinon (objet, scène) : améliore la netteté, la lumière et les couleurs fidèlement sans rien inventer. " +
              "3) Dès que l'image améliorée est générée, appelle OBLIGATOIREMENT l'outil local `ui.show_image(url=<chemin_image_ameliorée>, caption=\"Photo améliorée\")` " +
              "pour l'afficher en grand sur la tablette, puis dis en 1 phrase joyeuse (en français, style Patate 7 ans, zéro chemin/URL/base64) ce que tu vois !"
            : $"{BuildVoiceContextNote()}\n{message.Trim()}";
        var items = new List<object>(2)
        {
            new { type = "text", text = fullText },
            new
            {
                type = "image",
                mime_type = mimeType,
                filename,
                data_base64 = Convert.ToBase64String(imageBytes),
            },
        };

        var payload = new Dictionary<string, object?>
        {
            ["message"] = fullText,
            ["device_id"] = _deviceId,
            ["output_modality"] = "voice",
            ["device"] = "mcu-wearable",
            ["items"] = items,
        };
        if (!string.IsNullOrWhiteSpace(_sideChatSessionId))
        {
            payload["session_id"] = _sideChatSessionId;
        }

        // Autorise la réponse vocale répétée à passer le filtre anti-doublon texte (même phrase que le message silencieux)
        lock (_seenLock)
        {
            _recentReplyTexts.Clear();
        }

        MuseHttpReply reply = await session.RequestAsync(
            "POST",
            "/chat/stream",
            JsonSerializer.SerializeToUtf8Bytes(payload),
            MuseServiceType.ServiceDaemon,
            new[] { new MuseHeader("Content-Type", "application/json") },
            ct).ConfigureAwait(false);

        if (!reply.IsSuccess)
        {
            Log($"/chat/stream (image) FAILED HTTP {reply.Status}: {reply.BodyText}");
            throw new IOException($"Envoi photo refusé (HTTP {reply.Status}).");
        }
        _personaHintSent = true;
        Log($"/chat/stream (image) OK HTTP {reply.Status} bytes={imageBytes.Length}");

        if (_sideChatMissing)
        {
            _sideChatMissing = false;
            try { _subscribeWake.Release(); } catch (SemaphoreFullException) { }
        }
    }

    /// <summary>
    /// Télécharge l'audio TTS MP3 officiel de Bob pour un message_id, avec 2 retries courts
    /// si le TTS d'un 2e message asynchrone n'est pas encore prêt au moment de `delta.message_done`.
    /// </summary>
    public async Task<byte[]?> FetchTtsMp3Async(string messageId, CancellationToken ct = default)
    {
        MuseNoiseSession? session = _session;
        if (session is null || string.IsNullOrWhiteSpace(messageId)) return null;

        string encoded = Uri.EscapeDataString(messageId);
        int[] retryDelaysMs = { 0, 400, 900 };
        int? lastStatus = null;

        for (int attempt = 0; attempt < retryDelaysMs.Length; attempt++)
        {
            if (retryDelaysMs[attempt] > 0)
            {
                await Task.Delay(retryDelaysMs[attempt], ct).ConfigureAwait(false);
            }

            foreach (string prefix in new[] { "/api/voice/tts-stream", "/voice/tts-stream" })
            {
                MuseHttpReply reply = await session.RequestAsync(
                    "GET",
                    $"{prefix}?message_id={encoded}",
                    body: null,
                    service: MuseServiceType.ServiceDaemon,
                    headers: new[] { new MuseHeader("Accept", "audio/mpeg") },
                    ct: ct).ConfigureAwait(false);

                lastStatus = reply.Status;
                if (reply.Status == 404 && prefix == "/api/voice/tts-stream")
                {
                    continue;
                }
                if (reply.IsSuccess && reply.Body.Length > 0)
                {
                    if (attempt > 0)
                    {
                        Log($"TTS MP3 ready on retry #{attempt} (msgId={messageId}, bytes={reply.Body.Length})");
                    }
                    return reply.Body;
                }
                break;
            }
        }

        Log($"TTS MP3 unavailable after {retryDelaysMs.Length} attempts (msgId={messageId}, lastStatus={lastStatus?.ToString() ?? "null"})");
        return null;
    }

    internal static string SanitizeTextForVoiceRepeat(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw;
        // Supprime les data URIs base64, images markdown, URLs/chemins sandbox, UUIDs et blobs base64/hex longs
        s = Regex.Replace(s, @"data:[a-z0-9/+.-]+;base64,[A-Za-z0-9+/=\s]+", " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"!\[[^\]]*\]\([^\)]*\)", " ");
        s = Regex.Replace(s, @"\[([^\]]+)\]\([^\)]*\)", "$1");
        s = Regex.Replace(s, @"(?:https?|sandbox)://\S+", " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"(?:/(?:fs|media)/raw/|workspace/)\S+", " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b", " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\b[A-Za-z0-9+/=_-]{24,}\b", " ");
        s = s.Replace("**", "").Replace("__", "").Replace("`", "").Replace("#", "");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s;
    }

    /// <summary>
    /// Demande à Muse de prononcer à voix haute (avec sa vraie voix via `output_modality="voice"`)
    /// un 2e message asynchrone arrivé sans MP3 TTS.
    /// </summary>
    public async Task RequestVoiceRepeatAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        MuseNoiseSession session = _session ?? throw new InvalidOperationException("Session Muse non connectée.");

        string trimmed = SanitizeTextForVoiceRepeat(text);
        if (trimmed.Length < 3 || !trimmed.Any(char.IsLetter))
        {
            Log($"VoiceRepeat skipped (no speakable text after sanitization, rawLen={text.Length})");
            return;
        }
        if (trimmed.Length > 420) trimmed = trimmed[..420];
        string repeatPrompt =
            "[Synthèse vocale tablette : dis à voix haute uniquement la phrase naturelle en français ci-dessous (1-2 phrases courtes), " +
            "sans JAMAIS épeler d'URL, de nom de fichier, de code, de UUID ni de base64, sans rien ajouter, sans appeler d'outil et sans mentionner cette consigne.]\n" +
            trimmed;

        var payload = new Dictionary<string, object?>
        {
            ["message"] = repeatPrompt,
            ["device_id"] = !string.IsNullOrEmpty(_deviceId) ? _deviceId : _store.ResolveDeviceId(),
            ["output_modality"] = "voice",
            ["device"] = "mcu-wearable",
        };
        if (!string.IsNullOrWhiteSpace(_sideChatSessionId))
        {
            payload["session_id"] = _sideChatSessionId;
        }

        // Autorise la réponse vocale répétée à passer le filtre anti-doublon texte (même phrase que le message silencieux)
        lock (_seenLock)
        {
            _recentReplyTexts.Clear();
        }

        MuseHttpReply reply = await session.RequestAsync(
            "POST",
            "/chat/stream",
            JsonSerializer.SerializeToUtf8Bytes(payload),
            MuseServiceType.ServiceDaemon,
            new[] { new MuseHeader("Content-Type", "application/json") },
            ct).ConfigureAwait(false);

        Log($"VoiceRepeat /chat/stream HTTP {reply.Status} (len={trimmed.Length})");
    }

    /// <summary>
    /// Envoie l'image affichée à l'écran à Muse pour qu'il la convertisse en page de coloriage
    /// noir et blanc (contours nets sur fond blanc pur), l'affiche (`keep_open=true`) et l'imprime.
    /// </summary>
    public async Task SendColoringPrintRequestAsync(byte[] imageBytes, string? caption = null, CancellationToken ct = default)
    {
        if (imageBytes is not { Length: > 0 }) return;
        MuseNoiseSession session = _session ?? throw new InvalidOperationException("Session Muse non connectée.");

        (string mime, string fileName) = DetectImageMimeAndName(imageBytes);
        string subjectHint = string.IsNullOrWhiteSpace(caption) ? "" : $" (légende : « {caption.Trim()} »)";
        string prompt =
            $"[Bouton tablette « Imprimer la version coloriage » — ACTION OBLIGATOIRE{subjectHint}] " +
            "Convertis l'image ci-jointe en une vraie page de coloriage pour un enfant de 7 ans : " +
            "uniquement des contours noirs nets et propres sur fond blanc pur, sans aucune couleur, sans remplissage gris ni ombrage (style cahier de coloriage). " +
            "Affiche ensuite cette nouvelle version coloriage avec `ui.show_image(url=..., caption=\"Version coloriage\")` " +
            "et imprime-la aussitôt avec `printer.print_image(url=..., color=false)`. " +
            "Annonce en 1 phrase joyeuse quand l'impression est lancée (sans JAMAIS écrire de nom de fichier, de chemin, d'URL, de UUID ni de base64 dans ta réponse).";

        var items = new List<object>(2)
        {
            new { type = "text", text = prompt },
            new
            {
                type = "image",
                mime_type = mime,
                filename = fileName,
                data_base64 = Convert.ToBase64String(imageBytes),
            },
        };

        var payload = new Dictionary<string, object?>
        {
            ["message"] = prompt,
            ["device_id"] = !string.IsNullOrEmpty(_deviceId) ? _deviceId : _store.ResolveDeviceId(),
            ["output_modality"] = "voice",
            ["device"] = "mcu-wearable",
            ["items"] = items,
        };
        if (!string.IsNullOrWhiteSpace(_sideChatSessionId))
        {
            payload["session_id"] = _sideChatSessionId;
        }

        lock (_seenLock)
        {
            _recentReplyTexts.Clear();
        }

        MuseHttpReply reply = await session.RequestAsync(
            "POST",
            "/chat/stream",
            JsonSerializer.SerializeToUtf8Bytes(payload),
            MuseServiceType.ServiceDaemon,
            new[] { new MuseHeader("Content-Type", "application/json") },
            ct).ConfigureAwait(false);

        if (!reply.IsSuccess)
        {
            Log($"ColoringPrint /chat/stream FAILED HTTP {reply.Status}: {reply.BodyText}");
            throw new IOException($"Muse coloriage refusé (HTTP {reply.Status}).");
        }
        Log($"ColoringPrint /chat/stream OK HTTP {reply.Status} (bytes={imageBytes.Length}, mime={mime})");
        if (_sideChatMissing)
        {
            _sideChatMissing = false;
            try { _subscribeWake.Release(); } catch (SemaphoreFullException) { }
        }
    }

    internal static (string Mime, string FileName) DetectImageMimeAndName(byte[] bytes)
    {
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return ("image/png", "image.png");
        if (bytes.Length >= 12 && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46
            && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
            return ("image/webp", "image.webp");
        return ("image/jpeg", "image.jpg");
    }

    private static readonly HttpClient PublicImageHttp = new() { Timeout = TimeSpan.FromSeconds(45) };

    internal static string? TryNormalizeMuseFsRawPath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();

        if (s.StartsWith("sandbox://", StringComparison.OrdinalIgnoreCase))
        {
            return "/fs/raw/" + s["sandbox://".Length..].TrimStart('/');
        }
        if (s.StartsWith("/fs/raw/", StringComparison.OrdinalIgnoreCase))
        {
            return s;
        }
        if (s.StartsWith("/media/raw/", StringComparison.OrdinalIgnoreCase))
        {
            return "/fs/raw/" + s["/media/raw/".Length..].TrimStart('/');
        }
        if (Uri.TryCreate(s, UriKind.Absolute, out Uri? uri)
            && uri.Host.EndsWith(".metaaivm.com", StringComparison.OrdinalIgnoreCase))
        {
            string p = uri.AbsolutePath;
            if (p.StartsWith("/media/raw/", StringComparison.OrdinalIgnoreCase))
            {
                return "/fs/raw/" + p["/media/raw/".Length..].TrimStart('/');
            }
            if (p.StartsWith("/fs/raw/", StringComparison.OrdinalIgnoreCase))
            {
                return p;
            }
        }
        if (s.StartsWith("workspace/", StringComparison.OrdinalIgnoreCase))
        {
            return "/fs/raw/" + s;
        }
        return null;
    }

    internal async Task<byte[]?> FetchImageFromUrlOrNoiseAsync(string urlOrPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(urlOrPath)) return null;
        string trimmed = urlOrPath.Trim();

        if (trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return MuseDeviceTools.TryDecodeBase64Image(trimmed);
        }

        // Réécriture automatique des chemins/URLs VM Muse (sandbox://, /media/raw/, *.metaaivm.com/media/raw/) -> /fs/raw/... via Noise
        string? noisePath = TryNormalizeMuseFsRawPath(trimmed) ?? (trimmed.StartsWith('/') ? trimmed : null);
        if (noisePath is not null)
        {
            MuseNoiseSession? session = _session;
            if (session is null || !session.IsOpen) return null;
            foreach (MuseServiceType svc in new[] { MuseServiceType.ServiceDaemon, MuseServiceType.ServiceGadget })
            {
                try
                {
                    MuseHttpReply reply = await session.RequestAsync("GET", noisePath, body: null, service: svc, ct: ct).ConfigureAwait(false);
                    Log($"FetchImage Noise {svc} {noisePath} -> HTTP {reply.Status} ({reply.Body.Length} bytes)");
                    if (reply.IsSuccess && reply.Body.Length > 0)
                    {
                        return reply.Body;
                    }
                }
                catch (Exception ex)
                {
                    Log($"FetchImage Noise err {noisePath}: {ex.Message}");
                }
            }
            return null;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            try
            {
                using HttpResponseMessage resp = await PublicImageHttp.GetAsync(uri, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return null;
                byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                return bytes.Length > 0 ? bytes : null;
            }
            catch
            {
            }
        }
        return null;
    }

    /// <summary>Envoie un court message texte (ex. depuis une mini-app Web via window.patate.send) avec réponse vocale.</summary>
    public async Task SendTextMessageAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        MuseNoiseSession? session = _session;
        if (session is null || !session.IsOpen)
        {
            throw new IOException("Pas encore connecté à Muse.");
        }

        string deviceId = !string.IsNullOrEmpty(_deviceId) ? _deviceId : _store.ResolveDeviceId();
        var payload = new Dictionary<string, object?>
        {
            ["message"] = $"[Mini-app écran] {text.Trim()}",
            ["device_id"] = deviceId,
            ["output_modality"] = "voice",
            ["device"] = "mcu-wearable",
        };
        if (!string.IsNullOrWhiteSpace(_sideChatSessionId))
        {
            payload["session_id"] = _sideChatSessionId;
        }

        MuseHttpReply ack = await session.RequestAsync(
            "POST",
            "/chat/stream",
            JsonSerializer.SerializeToUtf8Bytes(payload),
            MuseServiceType.ServiceDaemon,
            new[] { new MuseHeader("Content-Type", "application/json") },
            ct).ConfigureAwait(false);

        if (!ack.IsSuccess)
        {
            throw new IOException($"Muse /chat/stream texte refusé (HTTP {ack.Status}).");
        }
        if (_sideChatMissing)
        {
            _sideChatMissing = false;
            try { _subscribeWake.Release(); } catch (SemaphoreFullException) { }
        }
    }

    private async Task RunForeverAsync(CancellationToken ct)
    {
        int backoffMs = 2000;
        int consecutiveWakeErrors = 0;
        while (!ct.IsCancellationRequested)
        {
            MusePairingRecord? pairing = _store.LoadPairing();
            if (pairing is null)
            {
                _isConnected = false;
                _isRegistered = false;
                consecutiveWakeErrors = 0;
                ConnectionChanged?.Invoke(false, false, "En attente d'appairage");
                try { await Task.Delay(3000, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }

            _deviceId = !string.IsNullOrWhiteSpace(pairing.NodeId) ? pairing.NodeId : _store.ResolveDeviceId();
            _sideChatSessionId = _rawSideChatId is null ? null : NormalizeSideChatUuid(_rawSideChatId, _deviceId);

            bool vmWaking = false;
            string? lastVmState = null;
            int retryDelayMs = backoffMs;
            try
            {
                ConnectionChanged?.Invoke(false, false, "Connexion à Muse…");
                MuseVmInfo vm = await _api.ResolveActiveVmAsync(_store, _requestedVmId, ct).ConfigureAwait(false);
                lastVmState = vm.VmState;
                string noiseHost = MuseApiClient.ResolveNoiseHost(pairing.NoiseHost);

                await using var session = new MuseNoiseSession();
                Log($"ConnectAsync noiseHost={noiseHost} vm={vm.VmId} state={vm.VmState} nodeId={_deviceId} sideChat={_sideChatSessionId ?? "(main)"}");
                await session.ConnectAsync(noiseHost, vm.VmId, vm.VmAuthToken, appId: null, ct).ConfigureAwait(false);
                _session = session;
                _isConnected = true;
                backoffMs = 2000;
                consecutiveWakeErrors = 0;
                Log("Noise_XX connected.");

                // Synchroniser le nom + avatar de Bob en tâche de fond sans bloquer l'enregistrement
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var (name, img, _) = await _avatarSync.SyncAsync(session, targetSize: 512, ct).ConfigureAwait(false);
                        Log($"AvatarSynced name={name} bytes={img?.Length ?? 0}");
                        AvatarSynced?.Invoke(name, img);
                    }
                    catch (Exception ex)
                    {
                        Log($"AvatarSync err: {ex.Message}");
                    }
                }, ct);

                using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Task controlTask = RunControlStreamAsync(session, _deviceId, connCts.Token);
                Task chatTask = RunChatSubscribeLoopAsync(session, connCts.Token);

                // Seule la fin du canal de contrôle (ou la fermeture WebSocket) redémarre la session Noise ;
                // un reset/timeout temporaire de /chat/subscribe se réabonne silencieusement en interne.
                await controlTask.ConfigureAwait(false);
                Log("Control stream ended normally -> reconnect.");
                connCts.Cancel();
                try { await chatTask.ConfigureAwait(false); } catch { }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                vmWaking = IsVmWakingError(ex);
                if (vmWaking)
                {
                    consecutiveWakeErrors++;
                    var (delayMs, statusText) = ComputeVmWakeRetry(lastVmState, consecutiveWakeErrors);
                    retryDelayMs = delayMs;
                    Log($"Muse VM unavailable (state={lastVmState ?? "?"}, attempt={consecutiveWakeErrors}, {ex.Message}) -> retry in {delayMs / 1000}s");
                    ConnectionChanged?.Invoke(false, false, statusText);
                }
                else
                {
                    consecutiveWakeErrors = 0;
                    retryDelayMs = backoffMs;
                    Log($"Session error: {ex.GetType().Name}: {ex.Message}");
                    ConnectionChanged?.Invoke(false, false, $"Reconnexion… ({ex.Message})");
                }
            }
            finally
            {
                _session = null;
                _isConnected = false;
                _isRegistered = false;
            }

            try
            {
                await Task.Delay(retryDelayMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            backoffMs = vmWaking ? 3000 : Math.Min(backoffMs * 2, 15000);
        }
    }

    internal static (int DelayMs, string StatusText) ComputeVmWakeRetry(string? vmState, int consecutiveWakeErrors)
    {
        bool suspended = string.Equals(vmState?.Trim(), "SUSPENDED", StringComparison.OrdinalIgnoreCase);
        if (suspended && consecutiveWakeErrors >= 2)
        {
            return (15000, "VM Muse en veille — ouvre l'app Muse pour réveiller");
        }
        if (consecutiveWakeErrors <= 5)
        {
            return (3000, "Réveil de Patate…");
        }
        return (10000, "Réveil de Patate… (attente VM Muse)");
    }

    internal static bool IsVmWakingError(Exception ex)
    {
        string msg = ex.Message ?? "";
        return msg.Contains("'502'", StringComparison.Ordinal)
            || msg.Contains(" 502", StringComparison.Ordinal)
            || msg.Contains("'503'", StringComparison.Ordinal)
            || msg.Contains(" 503", StringComparison.Ordinal)
            || msg.Contains("Bad Gateway", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("Service Unavailable", StringComparison.OrdinalIgnoreCase);
    }

    private async Task RunControlStreamAsync(IMuseNoiseSession session, string nodeId, CancellationToken ct)
    {
        await using IMuseStream stream = await session.StartStreamRequestAsync(
            "POST",
            "/api/gadget/control",
            MuseServiceType.ServiceGadget,
            ct: ct).ConfigureAwait(false);

        string registerId = Guid.NewGuid().ToString();
        byte[] registerMsg = EncodeLengthPrefixedJson(BuildRegisterMessage(registerId, nodeId, _displayName));
        await stream.SendBodyAsync(registerMsg, endBody: false, ct: ct).ConfigureAwait(false);

        int status = await stream.WaitResponseStatusAsync(ct).ConfigureAwait(false);
        Log($"/api/gadget/control HTTP {status}");
        if (status < 200 || status >= 300)
        {
            throw new IOException($"/api/gadget/control refusé (HTTP {status}).");
        }

        var decoder = new LengthPrefixedDecoder();
        await foreach (byte[] chunk in stream.ReadChunksAsync(ct).ConfigureAwait(false))
        {
            foreach (string json in decoder.Feed(chunk))
            {
                await HandleControlMessageAsync(stream, registerId, json, ct).ConfigureAwait(false);
            }
        }
        Log("/api/gadget/control stream EOF.");
    }

    private async Task HandleControlMessageAsync(IMuseStream stream, string registerId, string json, CancellationToken ct)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        string? id = TryGetString(root, "id");
        string? method = TryGetString(root, "method");
        string? ev = TryGetString(root, "event");

        if (id == registerId && string.IsNullOrEmpty(method))
        {
            bool rejected = (root.TryGetProperty("ok", out JsonElement okEl) && okEl.ValueKind == JsonValueKind.False)
                || (root.TryGetProperty("error", out JsonElement errEl) && errEl.ValueKind != JsonValueKind.Null && errEl.ValueKind != JsonValueKind.Undefined);
            if (rejected)
            {
                Log($"link.register REJECTED: {json}");
                throw new IOException("link.register rejeté par Muse.");
            }
            Log("link.register ACCEPTED.");
            _isRegistered = true;
            string label = "En ligne — dis « Hey Patate » ou appuie";
            ConnectionChanged?.Invoke(true, true, label);
            return;
        }

        if (ev is "link.unpaired" or "node.unpaired")
        {
            Log($"Control event: {ev}");
            DeviceUnpaired?.Invoke();
            throw new IOException("Appareil dissocié depuis l'app Muse.");
        }

        if (method == "link.invoke" && !string.IsNullOrWhiteSpace(id))
        {
            string command = TryGetString(root, "command") ?? "";
            Log($"link.invoke id={id} command={command}");
            AppendAgentTrace($"link.invoke id={id} command={command} raw={SanitizeForAgentTrace(json, 500)}");
            Dictionary<string, object?> result;
            try
            {
                using var invokeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                invokeCts.CancelAfter(command is "tv.switch_input" or "game.play_roblox" or "game.play_switch"
                    ? TimeSpan.FromSeconds(60)
                    : (command is "ui.show_video" or "spotify.play" or "spotify.play_story" or "patate.sing"
                        ? TimeSpan.FromSeconds(45)
                        : (command is "camera.capture" or "head.look_at_face" or "printer.print_image" or "cast.show_image" or "cast.stop" or "cast.list_devices" or "tv.now_playing" or "tv.launch_show" or "tv.launch_app" or "spotify.search" ? TimeSpan.FromSeconds(25) : TimeSpan.FromSeconds(15))));
                result = await ExecuteCommandAsync(command, root, invokeCts.Token).ConfigureAwait(false);
                bool okFlag = result.TryGetValue("ok", out object? okObj) && okObj is true;
                string? detail = null;
                if (result.TryGetValue("error", out object? errObj) && errObj is string errStr) detail = errStr;
                else if (result.TryGetValue("payload", out object? pObj) && pObj is Dictionary<string, object?> pDict)
                {
                    if (pDict.TryGetValue("message", out object? mObj) && mObj is string msgStr)
                    {
                        detail = msgStr;
                    }
                    else if (command == "camera.capture")
                    {
                        pDict.TryGetValue("bytes", out object? bObj);
                        pDict.TryGetValue("raw_bytes", out object? rbObj);
                        pDict.TryGetValue("capture_id", out object? cidObj);
                        pDict.TryGetValue("face_framed", out object? ffObj);
                        pDict.TryGetValue("faces_count", out object? fcObj);
                        detail = $"capture_id={cidObj} bytes={bObj} raw_bytes={rbObj} face_framed={ffObj} faces={fcObj}";
                    }
                }
                if (command == "camera.capture" || command.StartsWith("cast.", StringComparison.Ordinal) || command.StartsWith("printer.", StringComparison.Ordinal) || command.StartsWith("tv.", StringComparison.Ordinal) || command.StartsWith("inbox.", StringComparison.Ordinal) || command.StartsWith("routine.", StringComparison.Ordinal) || command.StartsWith("spotify.", StringComparison.Ordinal))
                {
                    Log($"link.result command={command} ok={okFlag} {detail}");
                }
                AppendAgentTrace($"link.result id={id} command={command} ok={okFlag} {detail}");
            }
            catch (Exception ex)
            {
                Log($"link.invoke error command={command}: {ex.Message}");
                AppendAgentTrace($"link.result id={id} command={command} ok=False error={ex.Message}");
                result = new Dictionary<string, object?>
                {
                    ["ok"] = false,
                    ["error"] = ex.Message,
                };
            }
            result["method"] = "link.result";
            result["id"] = id;
            byte[] encoded = EncodeLengthPrefixedJson(result);
            await stream.SendBodyAsync(encoded, endBody: false, ct: ct).ConfigureAwait(false);
        }
    }

    internal Dictionary<string, object?> ExecuteCommand(string command, JsonElement invokeMsg) =>
        ExecuteCommandAsync(command, invokeMsg, CancellationToken.None).GetAwaiter().GetResult();

    internal async Task<Dictionary<string, object?>> ExecuteCommandAsync(string command, JsonElement invokeMsg, CancellationToken ct)
    {
        if (command == "device.guide")
        {
            string guide = _store.EnsureAndLoadGuideMarkdown();
            return new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["payload"] = new Dictionary<string, object?>
                {
                    ["format"] = "markdown",
                    ["guide"] = guide,
                },
            };
        }

        if (command == "face.set_expression")
        {
            string? emotion = null;
            if (invokeMsg.TryGetProperty("params", out JsonElement paramsEl) && paramsEl.ValueKind == JsonValueKind.Object)
            {
                emotion = TryGetString(paramsEl, "emotion")
                    ?? TryGetString(paramsEl, "expression")
                    ?? TryGetString(paramsEl, "face");
            }
            if (string.IsNullOrWhiteSpace(emotion))
            {
                return new Dictionary<string, object?>
                {
                    ["ok"] = false,
                    ["error"] = "missing required parameter: emotion",
                };
            }
            ExpressionCommandReceived?.Invoke(emotion);
            return new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["payload"] = new Dictionary<string, object?> { ["emotion"] = emotion },
            };
        }

        JsonElement toolParams = invokeMsg.TryGetProperty("params", out JsonElement p) ? p : default;
        if (await _tools.TryExecuteAsync(command, toolParams, ct).ConfigureAwait(false) is { } toolResult)
        {
            return toolResult;
        }

        return new Dictionary<string, object?>
        {
            ["ok"] = false,
            ["error"] = $"unsupported command: {command}",
        };
    }

    private async Task RunChatSubscribeLoopAsync(IMuseNoiseSession session, CancellationToken ct)
    {
        var partialBuffers = new ConcurrentDictionary<string, StringBuilder>(StringComparer.Ordinal);

        while (!ct.IsCancellationRequested && session.IsOpen)
        {
            try
            {
                byte[] body = string.IsNullOrWhiteSpace(_sideChatSessionId)
                    ? Encoding.UTF8.GetBytes("{}")
                    : JsonSerializer.SerializeToUtf8Bytes(new { session_id = _sideChatSessionId });

                await using IMuseStream sub = await session.StartHttpStreamAsync(
                    "POST",
                    "/chat/subscribe",
                    body,
                    MuseServiceType.ServiceDaemon,
                    new[]
                    {
                        new MuseHeader("Content-Type", "application/json"),
                        new MuseHeader("Accept", "application/x-ndjson"),
                    },
                    ct).ConfigureAwait(false);

                int status = await sub.WaitResponseStatusAsync(ct).ConfigureAwait(false);
                if (status == 404 && !string.IsNullOrWhiteSpace(_sideChatSessionId))
                {
                    // Discussion parallèle pas encore créée : elle le sera dès la 1re note vocale envoyée.
                    if (!_sideChatMissing)
                    {
                        Log($"/chat/subscribe HTTP 404 (side chat '{_sideChatSessionId}' pas encore créé)");
                    }
                    _sideChatMissing = true;
                    await _subscribeWake.WaitAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                    continue;
                }
                if (status < 200 || status >= 300)
                {
                    Log($"/chat/subscribe HTTP {status} -> retry 5s");
                    await Task.Delay(5000, ct).ConfigureAwait(false);
                    continue;
                }

                Log($"/chat/subscribe HTTP {status} active.");
                _sideChatMissing = false;
                await foreach (string line in sub.ReadLinesAsync(ct).ConfigureAwait(false))
                {
                    ProcessChatEventLine(line, partialBuffers);
                }

                // Fin naturelle du flux /chat/subscribe -> réabonnement silencieux sur la même session Noise.
                Log("/chat/subscribe stream EOF -> re-subscribing silently.");
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log($"/chat/subscribe transient error: {ex.GetType().Name}: {ex.Message}");
                if (!session.IsOpen) break;
                await Task.Delay(2500, ct).ConfigureAwait(false);
            }
        }
    }

    internal void ProcessChatEventLine(string line, ConcurrentDictionary<string, StringBuilder> partialBuffers)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (TryGetString(root, "type") != "event") return;
            if (!root.TryGetProperty("payload", out JsonElement payload) || payload.ValueKind != JsonValueKind.Object) return;

            string? evSession = TryGetString(payload, "session_id") ?? TryGetString(root, "session_id");
            if (!string.IsNullOrWhiteSpace(_sideChatSessionId)
                && !string.IsNullOrWhiteSpace(evSession)
                && !string.Equals(evSession, _sideChatSessionId, StringComparison.Ordinal))
            {
                return;
            }

            string evName = TryGetString(root, "event") ?? "";
            if (evName != "delta.text_append")
            {
                AppendAgentTrace($"event={evName} {SanitizeForAgentTrace(line, 1200)}");
            }
            if (evName is "agent.status" or "task.status")
            {
                string? actCode = TryGetString(payload, "activity_code");
                string? actText = TryGetString(payload, "activity_text") ?? TryGetString(payload, "title");
                string? st = TryGetString(payload, "status");
                string taskId = TryGetString(payload, "task_id") ?? TryGetString(payload, "id") ?? "__default__";
                bool terminal = (!string.IsNullOrWhiteSpace(st) && TerminalStatuses.Contains(st, StringComparer.OrdinalIgnoreCase))
                    || (!string.IsNullOrWhiteSpace(actCode) && TerminalStatuses.Contains(actCode, StringComparer.OrdinalIgnoreCase));
                bool evBusy = !terminal
                    && ((actCode is not null && actCode is not ("" or "idle" or "online" or "pending_init" or "scheduled" or "waiting"))
                        || (st is not null && st is not ("" or "idle" or "pending_init" or "scheduled" or "waiting")));

                bool combinedBusy;
                string reportedText;
                lock (_activityLock)
                {
                    DateTime now = DateTime.UtcNow;
                    // Purge d'éventuelles tâches orphelines (> 90 s sans mise à jour)
                    foreach (string staleKey in _activeTasks.Where(kv => (now - kv.Value).TotalSeconds > 90.0).Select(kv => kv.Key).ToList())
                    {
                        _activeTasks.Remove(staleKey);
                    }

                    if (evName == "task.status")
                    {
                        if (evBusy) _activeTasks[taskId] = now;
                        else _activeTasks.Remove(taskId);
                        string titleSuffix = string.IsNullOrWhiteSpace(actText) ? "" : $" text=\"{SanitizeForAgentTrace(actText, 120)}\"";
                        Log($"Muse task.status id={taskId} status={st ?? ""} code={actCode ?? ""} busy={evBusy} activeTasks={_activeTasks.Count}{titleSuffix}");
                    }
                    else
                    {
                        _agentStatusBusy = evBusy;
                    }

                    combinedBusy = _agentStatusBusy || _activeTasks.Count > 0;
                    if (!string.IsNullOrWhiteSpace(actText)) _lastActivityText = actText;
                    else if (!combinedBusy) _lastActivityText = "";
                    reportedText = combinedBusy ? _lastActivityText : "";
                }
                AgentActivityChanged?.Invoke(reportedText, combinedBusy);
                return;
            }

            if (evName == "delta.presentation")
            {
                HandlePresentationEvent(payload);
                return;
            }

            if (evName is not ("delta.message_start" or "delta.text_append" or "delta.message_done" or "message.assistant"))
            {
                return;
            }

            if (TryGetString(payload, "role") == "user") return;

            string? msgId = TryGetString(payload, "message_id") ?? TryGetString(root, "message_id") ?? TryGetString(payload, "id");
            if (string.IsNullOrWhiteSpace(msgId)) return;

            if (evName == "delta.text_append")
            {
                string? delta = TryGetRawString(payload, "text");
                if (!string.IsNullOrEmpty(delta))
                {
                    StringBuilder sb = partialBuffers.GetOrAdd(msgId, _ => new StringBuilder());
                    sb.Append(delta);
                    TranscriptUpdated?.Invoke(msgId, sb.ToString(), false);
                }
                return;
            }

            if (evName is "delta.message_done" or "message.assistant")
            {
                bool ready = evName == "delta.message_done"
                    || !(payload.TryGetProperty("display_text_ready", out JsonElement readyEl) && readyEl.ValueKind == JsonValueKind.False);
                if (!ready) return;

                string? finalText = ExtractCompletedText(payload, msgId);
                if (string.IsNullOrWhiteSpace(finalText) && partialBuffers.TryGetValue(msgId, out StringBuilder? sb))
                {
                    finalText = sb.ToString();
                }
                partialBuffers.TryRemove(msgId, out _);

                if (string.IsNullOrWhiteSpace(finalText)) return;
                if (!TryMarkCompleted(msgId)) return;
                if (IsRecentDuplicateReplyText(finalText))
                {
                    Log($"Ignored duplicate assistant reply text (msgId={msgId}): {finalText}");
                    return;
                }

                TryDispatchAttachedImages(payload);
                TranscriptUpdated?.Invoke(msgId, finalText, true);
                AssistantReplyCompleted?.Invoke(new MuseAssistantReply(msgId, finalText));
            }
        }
        catch (JsonException)
        {
        }
    }

    private void HandlePresentationEvent(JsonElement payload)
    {
        string? kind = TryGetString(payload, "kind");
        string? presId = TryGetString(payload, "message_id") ?? TryGetString(payload, "id");
        if (!string.IsNullOrWhiteSpace(presId) && !TryMarkCompleted("pres:" + presId))
        {
            return;
        }

        if (string.Equals(kind, "image", StringComparison.OrdinalIgnoreCase))
        {
            string? imgPath = TryGetString(payload, "image_path");
            string? caption = TryGetString(payload, "display_text");

            if (payload.TryGetProperty("data", out JsonElement dataEl) && dataEl.ValueKind == JsonValueKind.Object
                && dataEl.TryGetProperty("images", out JsonElement imgsEl) && imgsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement img in imgsEl.EnumerateArray())
                {
                    if (img.ValueKind != JsonValueKind.Object) continue;
                    imgPath ??= TryGetString(img, "path");
                    if (imgPath is null && img.TryGetProperty("variants", out JsonElement vars) && vars.ValueKind == JsonValueKind.Object)
                    {
                        imgPath = TryGetString(vars, "original");
                    }
                    caption ??= TryGetString(img, "label");
                    if (!string.IsNullOrWhiteSpace(imgPath)) break;
                }
            }

            if (!string.IsNullOrWhiteSpace(imgPath))
            {
                string capturedPath = imgPath;
                string? capturedCaption = caption;
                Log($"delta.presentation image detected: path={capturedPath} caption={capturedCaption}");
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(new
                        {
                            url = capturedPath,
                            caption = capturedCaption,
                            duration_seconds = 15.0,
                            keep_open = false,
                        }));
                        await _tools.TryExecuteAsync("ui.show_image", doc.RootElement, _cts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Log($"delta.presentation image error: {ex.Message}");
                    }
                }, _cts.Token);
            }
            return;
        }

        // Vidéo générée nativement par Muse (kind="video", data.videos[0].path = "sandbox://workspace/imagine_media/....mp4")
        bool hasVideosArray = payload.TryGetProperty("data", out JsonElement vidDataEl)
            && vidDataEl.ValueKind == JsonValueKind.Object
            && vidDataEl.TryGetProperty("videos", out JsonElement vidsEl)
            && vidsEl.ValueKind == JsonValueKind.Array
            && vidsEl.GetArrayLength() > 0;
        if (string.Equals(kind, "video", StringComparison.OrdinalIgnoreCase) || hasVideosArray)
        {
            string? videoPath = TryGetString(payload, "video_path");
            string? videoTitle = TryGetString(payload, "display_text");
            string? videoMime = null;

            if (hasVideosArray && payload.TryGetProperty("data", out JsonElement vd)
                && vd.TryGetProperty("videos", out JsonElement va))
            {
                foreach (JsonElement vid in va.EnumerateArray())
                {
                    if (vid.ValueKind != JsonValueKind.Object) continue;
                    videoPath ??= TryGetString(vid, "path");
                    if (videoPath is null && vid.TryGetProperty("variants", out JsonElement vars) && vars.ValueKind == JsonValueKind.Object)
                    {
                        videoPath = TryGetString(vars, "original");
                    }
                    videoTitle ??= TryGetString(vid, "label");
                    videoMime ??= TryGetString(vid, "mime") ?? TryGetString(vid, "mime_type");
                    if (!string.IsNullOrWhiteSpace(videoPath)) break;
                }
            }

            if (!string.IsNullOrWhiteSpace(videoPath))
            {
                string capturedPath = videoPath;
                string? capturedTitle = videoTitle;
                string? capturedMime = videoMime;
                Log($"delta.presentation video detected: path={capturedPath} title={capturedTitle} mime={capturedMime}");
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var videoCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                        videoCts.CancelAfter(TimeSpan.FromSeconds(45));
                        using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(new
                        {
                            url = capturedPath,
                            title = capturedTitle,
                            mime = capturedMime,
                            auto_close = true,
                        }));
                        await _tools.TryExecuteAsync("ui.show_video", doc.RootElement, videoCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Log($"delta.presentation video error: {ex.Message}");
                    }
                }, _cts.Token);
            }
            return;
        }

        // Espace / mini-app Web natif Muse (ex. kind="space_build_completed", data.slug="horloge-tablette")
        string? slug = null;
        string? title = TryGetString(payload, "display_text");
        if (payload.TryGetProperty("data", out JsonElement spaceData) && spaceData.ValueKind == JsonValueKind.Object)
        {
            slug = TryGetString(spaceData, "slug") ?? TryGetString(spaceData, "space_slug");
            if (string.IsNullOrWhiteSpace(slug) && TryGetString(spaceData, "space_path") is { } sp)
            {
                slug = sp.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            }
            title = TryGetString(spaceData, "display_name") ?? TryGetString(spaceData, "name") ?? title;
        }

        if (!string.IsNullOrWhiteSpace(slug)
            && ((kind is not null && kind.Contains("space", StringComparison.OrdinalIgnoreCase))
                || (payload.TryGetProperty("data", out JsonElement sd2) && sd2.ValueKind == JsonValueKind.Object && sd2.TryGetProperty("space_path", out _))))
        {
            string capturedSlug = MuseDeviceTools.SanitizeAppSlug(slug);
            string capturedTitle = string.IsNullOrWhiteSpace(title) ? capturedSlug : title.Trim();
            string fsPath = $"/fs/raw/workspace/ts-spaces/{capturedSlug}/index.html";
            Log($"delta.presentation space detected: slug={capturedSlug} title={capturedTitle} -> {fsPath}");
            _ = Task.Run(async () =>
            {
                try
                {
                    byte[]? htmlBytes = await FetchImageFromUrlOrNoiseAsync(fsPath, _cts.Token).ConfigureAwait(false);
                    if (htmlBytes is not { Length: > 0 })
                    {
                        Log($"delta.presentation space fetch failed: {fsPath}");
                        await TryRequestLetterHtmlFallbackAsync(capturedSlug, capturedTitle, _cts.Token).ConfigureAwait(false);
                        return;
                    }
                    string html = Encoding.UTF8.GetString(htmlBytes);
                    using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(new
                    {
                        html,
                        title = capturedTitle,
                        save_as = capturedSlug,
                    }));
                    await _tools.TryExecuteAsync("ui.show_html", doc.RootElement, _cts.Token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Log($"delta.presentation space error: {ex.Message}");
                }
            }, _cts.Token);
        }
    }

    private async Task TryRequestLetterHtmlFallbackAsync(string slug, string title, CancellationToken ct)
    {
        DateTime now = DateTime.UtcNow;
        if (_spaceFallbackRequested.TryGetValue(slug, out DateTime prev) && (now - prev).TotalSeconds < 60)
        {
            return;
        }
        _spaceFallbackRequested[slug] = now;

        string prompt =
            $"La tablette ne peut pas ouvrir l'espace « {title} » ({slug}) directement. " +
            $"Rends son contenu complet en une page HTML autonome (fond sombre, texte lisible, défilement tactile, zéro URL externe) " +
            $"et appelle aussitôt ui.show_html(html, title=\"{title}\") sans long discours oral.";

        try
        {
            Log($"delta.presentation space fallback -> requesting ui.show_html for slug={slug} title={title}");
            if (_textSenderOverride is not null)
            {
                await _textSenderOverride(prompt, ct).ConfigureAwait(false);
            }
            else if (_session is { IsOpen: true })
            {
                await SendTextMessageAsync(prompt, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Log($"delta.presentation space fallback error: {ex.Message}");
        }
    }

    private void TryDispatchAttachedImages(JsonElement payload)
    {
        foreach (string arrayKey in new[] { "resources", "attachments", "items", "images" })
        {
            if (!payload.TryGetProperty(arrayKey, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            foreach (JsonElement item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? mime = TryGetString(item, "mime_type") ?? TryGetString(item, "content_type");
                string? type = TryGetString(item, "type") ?? TryGetString(item, "kind");
                string? b64 = TryGetString(item, "data_base64") ?? TryGetString(item, "image_base64");
                string? url = TryGetString(item, "url") ?? TryGetString(item, "image_url") ?? TryGetString(item, "download_url") ?? TryGetString(item, "path");
                bool isImage = (mime is not null && mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                    || string.Equals(type, "image", StringComparison.OrdinalIgnoreCase)
                    || (url is not null && (url.Contains(".png", StringComparison.OrdinalIgnoreCase)
                        || url.Contains(".jpg", StringComparison.OrdinalIgnoreCase)
                        || url.Contains(".jpeg", StringComparison.OrdinalIgnoreCase)
                        || url.Contains(".webp", StringComparison.OrdinalIgnoreCase)));
                if (!isImage) continue;

                string? caption = TryGetString(item, "caption") ?? TryGetString(item, "title") ?? TryGetString(item, "alt");
                if (!string.IsNullOrWhiteSpace(b64) && MuseDeviceTools.TryDecodeBase64Image(b64) is { Length: > 0 } decoded)
                {
                    Log($"AutoImage inline ({decoded.Length} bytes)");
                    _ = _tools.TryExecuteAsync("ui.show_image", JsonDocument.Parse(JsonSerializer.Serialize(new { image_base64 = b64, caption })).RootElement, _cts.Token);
                    return;
                }
                if (!string.IsNullOrWhiteSpace(url))
                {
                    string capturedUrl = url;
                    string? capturedCaption = caption;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(new { url = capturedUrl, caption = capturedCaption }));
                            await _tools.TryExecuteAsync("ui.show_image", doc.RootElement, _cts.Token).ConfigureAwait(false);
                        }
                        catch
                        {
                        }
                    }, _cts.Token);
                    return;
                }
            }
        }
    }

    private bool TryMarkCompleted(string messageId)
    {
        lock (_seenLock)
        {
            if (!_completedMessageIds.Add(messageId)) return false;
            _completedOrder.Enqueue(messageId);
            while (_completedOrder.Count > 256)
            {
                _completedMessageIds.Remove(_completedOrder.Dequeue());
            }
            return true;
        }
    }

    internal static string NormalizeForDedup(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool prevSpace = false;
        foreach (char c in text.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c);
                prevSpace = false;
            }
            else if (!prevSpace && sb.Length > 0)
            {
                sb.Append(' ');
                prevSpace = true;
            }
        }
        return sb.ToString().Trim();
    }

    private bool IsRecentDuplicateReplyText(string text)
    {
        string norm = NormalizeForDedup(text);
        if (norm.Length < 4) return false;
        DateTime now = DateTime.UtcNow;
        lock (_seenLock)
        {
            while (_recentReplyTexts.Count > 0 && (now - _recentReplyTexts.Peek().Utc).TotalSeconds > 22.0)
            {
                _recentReplyTexts.Dequeue();
            }
            foreach (var item in _recentReplyTexts)
            {
                if (string.Equals(item.NormText, norm, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            _recentReplyTexts.Enqueue((norm, now));
            return false;
        }
    }

    internal static Dictionary<string, object?> BuildRegisterMessage(string requestId, string nodeId, string displayName) =>
        new()
        {
            ["type"] = "req",
            ["id"] = requestId,
            ["method"] = "link.register",
            ["params"] = new Dictionary<string, object?>
            {
                ["node_id"] = nodeId,
                ["display_name"] = displayName,
                ["platform"] = "linux",
                ["version"] = "0.1.0",
                ["device_family"] = "gadget",
                ["model_id"] = "muse-tablet-win",
                ["metadata"] = new Dictionary<string, object?>
                {
                    ["model_name"] = "Dell Venue 8 Pro MuseTablet",
                },
                ["is_wakeup_supported"] = false,
                ["commands_v2"] = new Dictionary<string, object?>
                {
                    ["device.guide"] = new Dictionary<string, object?>
                    {
                        ["description"] = "This device's usage guide (Markdown): what it is, its controls, personality for this side chat, and limits.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>(),
                    },
                    ["face.set_expression"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Change the animated EVE face expression on the user's MuseTablet screen. Call this naturally during replies to match your mood (happy, laugh, love, kawaii, santa, wink, thinking, shocked, mean, dizzy, tired, sleep, dead, busy, neutral).",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["emotion"] = new Dictionary<string, object?>
                            {
                                ["type"] = "string",
                                ["description"] = "Target expression name: neutral, happy, laugh, love, kawaii, santa, wink, thinking, shocked, mean, dizzy, tired, sleep, dead, busy.",
                            },
                        },
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 10000,
                    },
                    ["device.time"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Get the tablet's exact local date, day of week, time and timezone in French.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 5000,
                    },
                    ["device.location"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Get the tablet's approximate city/region/country via Windows location (never street address).",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 12000,
                    },
                    ["device.weather"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Get real-time local or city weather (Open-Meteo) with apparent temperature, rain/snow, and school clothing guide for mornings or tomorrow.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["city"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional city name (defaults to tablet location)." },
                            ["day"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "'today' (default) or 'tomorrow' / 'demain'." },
                        },
                        ["timeout_ms"] = 15000,
                    },
                    ["device.battery"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Get the tablet's current battery percentage, whether it is plugged in/charging, low-battery status, and estimated remaining minutes when on battery.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 5000,
                    },
                    ["uno.new_game"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Start a new Uno Express game and display the Uno card table on the tablet screen (8 secret cards dealt to Patate).",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["players"] = new Dictionary<string, object?> { ["type"] = "integer", ["description"] = "Total player count including Patate (>= 2). Omit if not stated yet." },
                        },
                        ["timeout_ms"] = 10000,
                    },
                    ["uno.set_players"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Set or update the total number of Uno players including Patate (e.g. 2 or 3).",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["players"] = new Dictionary<string, object?> { ["type"] = "integer", ["description"] = "Total player count including Patate (>= 2)." },
                        },
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 10000,
                    },
                    ["uno.play_turn"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Play Patate's Uno turn and update the Uno cards displayed on screen. ALWAYS call this instead of inventing cards. Pass 'top' when the user announces the card on the pile (e.g. '6 bleu', '+1 rouge', 'joker bleu', '+2 vert'), or omit 'top' when Patate starts or the player drew/passed.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["top"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "French card on top of the pile (e.g. '0 bleu', '6 vert', '+1 rouge', 'passe ton tour jaune', 'inverser bleu', 'joker', '+2')." },
                            ["color"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Chosen color if top is a wild/joker ('rouge', 'jaune', 'vert', 'bleu')." },
                            ["stack"] = new Dictionary<string, object?> { ["type"] = "integer", ["description"] = "Accumulated +1/+2 draw penalty count if stacked (default 0)." },
                            ["players"] = new Dictionary<string, object?> { ["type"] = "integer", ["description"] = "Optional updated player count (>= 2)." },
                        },
                        ["timeout_ms"] = 10000,
                    },
                    ["uno.undo_turn"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Undo Patate's last Uno move and restore the cards on screen (and optionally replay corrected turn if retry=true).",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["players"] = new Dictionary<string, object?> { ["type"] = "integer", ["description"] = "Optional corrected player count (>= 2)." },
                            ["retry"] = new Dictionary<string, object?> { ["type"] = "boolean", ["description"] = "True to immediately replay the corrected turn after undoing." },
                            ["top"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional corrected top card for retry." },
                            ["color"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional corrected wild color for retry." },
                        },
                        ["timeout_ms"] = 10000,
                    },
                    ["uno.end_game"] = new Dictionary<string, object?>
                    {
                        ["description"] = "End the current Uno game, hide the cards on the tablet screen, and return to the animated EVE face.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 10000,
                    },
                    ["ui.show_html"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Render an interactive HTML/CSS/JS mini-app, game, letter, or briefing full-screen on the 8-inch touchscreen (big touch-friendly buttons for a 7-year-old). External safe CDN assets are allowed (ads/unsafe domains are blocked). The page can call window.patate.send(text) or window.patate.close(). Returns initial JS errors (`error_count`, `errors`) and `dom_summary` after loading — ALWAYS inspect them and fix/re-invoke if there are JS errors or a blank screen.",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["html"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Complete HTML/CSS/JS document (touch-friendly for an 8-inch tablet)." },
                        },
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["title"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Short French title displayed in the top bar." },
                            ["save_as"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional short name to also save this mini-app on the tablet for later reuse. If it is a game, ALWAYS use the 'patate-' prefix so it appears in the 🎮 Jeux menu." },
                        },
                        ["timeout_ms"] = 15000,
                    },
                    ["ui.open_url"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Open a real child-safe HTTPS website or web game full-screen inside the tablet's supervised WebView2 browser (filtered with Cloudflare Family DNS + ad/social/video-streaming blocker: YouTube, Netflix, Crunchyroll, Disney+, Twitch, etc. are blocked + locked to the opened site's domain, no popups or downloads). Use this when the user asks to open an existing website or online game; use ui.show_html when building a custom mini-app. Returns initial JS/navigation errors and dom_summary.",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["url"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Child-safe HTTPS URL to open (e.g. https://...)." },
                        },
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["title"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional short French title for the top bar." },
                        },
                        ["timeout_ms"] = 15000,
                    },
                    ["ui.get_logs"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Read captured console logs, runtime JS errors, failed resource loads, blocked URLs, and a DOM summary (viewport, canvas/svg/img counts, broken images) from the currently open WebView2 mini-app or webpage. Call this a few seconds after launching a game or whenever the user reports a bug/blank screen so you can diagnose and fix it.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["clear"] = new Dictionary<string, object?> { ["type"] = "boolean", ["description"] = "Clear the log buffer after reading (default false)." },
                        },
                        ["timeout_ms"] = 8000,
                    },
                    ["ui.save_app"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Save a self-contained HTML mini-app on the tablet under a short name so it can be reopened later. ALWAYS prefix game/mini-app names with 'patate-' (e.g. 'patate-memoire') so they appear in the 🎮 Jeux menu (ui.show_games).",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["name"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Short app name ALWAYS starting with 'patate-' (e.g. 'patate-memory-pokemon', 'patate-aquarium')." },
                            ["html"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Complete self-contained HTML/CSS/JS document." },
                        },
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 10000,
                    },
                    ["ui.set_app_thumbnail"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Set or replace the thumbnail image (card cover) shown in the 🎮 Jeux menu for a saved mini-app (e.g. 'patate-uno'). Accepts PNG, JPEG or WebP via image_base64 or url/path (HTTPS or Muse-relative /api/... or /fs/raw/...). Takes priority over built-in/default icons immediately.",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["name"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Saved app slug (from ui.list_apps), e.g. 'patate-uno'." },
                        },
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["image_base64"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Base64-encoded PNG/JPEG/WebP image (or data:image/... URI)." },
                            ["url"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "HTTPS image URL or Muse-relative file path (e.g. /api/...)." },
                        },
                        ["timeout_ms"] = 15000,
                    },
                    ["ui.open_app"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Open a previously saved HTML mini-app on the tablet screen (returns {name, source, bytes, sha256}). Set force_refresh=true after updating a Muse Space so the tablet re-fetches /fs/raw/workspace/ts-spaces/{name}/index.html instead of reusing the local cached copy.",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["name"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Saved app name (from ui.list_apps)." },
                        },
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["title"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional display title." },
                            ["force_refresh"] = new Dictionary<string, object?> { ["type"] = "boolean", ["description"] = "Default false. Set true to re-fetch the latest HTML from the Muse Space and overwrite the local copy." },
                        },
                        ["timeout_ms"] = 10000,
                    },
                    ["webapp.call_action"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Invoke a voice action declared by the currently open interactive HTML webapp (via window.patate.registerActions). Returns the webapp's JSON result. If `spokenLine` is present in the result, speak it verbatim. If `needsInput` is present, ask the question (`spokenLine`), listen to the reply, and call the action again with the completed params.",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["name"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Action name declared by the active webapp (e.g. 'human_played', 'undo', 'state')." },
                        },
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["params"] = new Dictionary<string, object?> { ["type"] = "object", ["description"] = "Optional JSON object of parameters matching the action declaration." },
                        },
                        ["timeout_ms"] = 8000,
                    },
                    ["webapp.get_state"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Shortcut for webapp.call_action(name='state') to read the current public state of the active interactive webapp.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 8000,
                    },
                    ["ui.reload_app"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Force-reload the currently open (or named) mini-app by re-fetching /fs/raw/workspace/ts-spaces/{name}/index.html, overwriting the local copy in apps/, redisplaying it immediately, and returning {name, source, bytes, sha256} plus initial web diagnostics so you can confirm the exact version loaded.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["name"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional app slug (defaults to the currently open app)." },
                            ["title"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional display title." },
                        },
                        ["timeout_ms"] = 12000,
                    },
                    ["ui.list_apps"] = new Dictionary<string, object?>
                    {
                        ["description"] = "List all interactive HTML mini-apps saved on the tablet.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 5000,
                    },
                    ["ui.delete_app"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Delete a saved HTML mini-app from the tablet by name (its file and folder under apps/ are removed). Idempotent: deleting a missing app returns ok with 'déjà absente'. If the app is currently on screen, it is closed first and the Patate face returns. The name must contain only lowercase letters, digits and hyphens. Use ui.list_apps first to see exact names.",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["name"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Saved app name (from ui.list_apps), e.g. 'patate-runner-pixel'." },
                        },
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 8000,
                    },
                    ["ui.show_games"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Open the 🎮 Games menu (Jeux) on the tablet screen. It lists ONLY the saved webapps whose file name starts with the 'patate-' prefix — the games library. Call it when the user asks to play a game, open the games menu, or choose a game. Tapping a game in the menu opens it. Returns {games, count}.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 8000,
                    },
                    ["ui.close"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Close the currently open HTML mini-app and return to the animated EVE face.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 5000,
                    },
                    ["ui.show_image"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Display a generated or fetched image full-height on a pure black background on the tablet screen. Auto-closes after duration_seconds (default 15s). Set keep_open=true (or duration_seconds=0) ONLY when the user EXPLICITLY asks to keep/leave the image on screen (e.g. 'laisse-la affichée', 'garde l'image à l'écran'). NEVER set keep_open=true by default.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["image_base64"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Base64-encoded PNG/JPEG/WebP image (or data:image/... URI)." },
                            ["url"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "HTTPS image URL or Muse-relative file path (e.g. /api/...)." },
                            ["caption"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional short French caption." },
                            ["keep_open"] = new Dictionary<string, object?> { ["type"] = "boolean", ["description"] = "Default false (auto-closes after timer). Set true ONLY when the user explicitly asks to keep/leave the image displayed indefinitely without a timer." },
                            ["duration_seconds"] = new Dictionary<string, object?> { ["type"] = "number", ["description"] = "Seconds before auto-returning to the EVE face (default 15, range 3..120; set 0 ONLY when the user explicitly asks to keep the image open)." },
                        },
                        ["timeout_ms"] = 15000,
                    },
                    ["printer.print_image"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Print an image on the home physical color printer (EPSON ET-2980, US Letter paper, color by default, auto portrait/landscape). If url and image_base64 are omitted, prints the last displayed image. If the user asks to print a 'coloring page version' ('imprimer la version coloriage') of a color image, FIRST generate a black-and-white line-art coloring page version (crisp black outlines on pure white background, no color or shading), display it with ui.show_image, then print it with printer.print_image(color=false).",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["url"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional image URL or Muse workspace path (omit to print the last displayed image)." },
                            ["image_base64"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional Base64-encoded PNG/JPEG/WebP image." },
                            ["color"] = new Dictionary<string, object?> { ["type"] = "boolean", ["description"] = "Print in color (default true; set false for grayscale/B&W)." },
                            ["copies"] = new Dictionary<string, object?> { ["type"] = "integer", ["description"] = "Number of copies (default 1, max 3)." },
                            ["title"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional short French job title." },
                        },
                        ["timeout_ms"] = 25000,
                    },
                    ["cast.list_devices"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Discover Google TV / Chromecast devices available on the home Wi-Fi (e.g. 'Télé du haut', 'Télé du bas').",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["refresh"] = new Dictionary<string, object?> { ["type"] = "boolean", ["description"] = "Force fresh LAN discovery (default true)." },
                        },
                        ["timeout_ms"] = 10000,
                    },
                    ["cast.show_image"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Cast an image full-screen to a Google TV / Chromecast on the home Wi-Fi (e.g. device='Télé du haut' or device='Télé du bas'). If url and image_base64 are omitted, casts the last image displayed on the tablet.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["device"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Target TV name (e.g. 'Télé du haut', 'Télé du bas', 'en haut', 'en bas')." },
                            ["url"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional image URL or Muse workspace path (omit to cast the last displayed image)." },
                            ["image_base64"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional Base64-encoded PNG/JPEG/WebP image." },
                            ["title"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional short French title shown on the TV." },
                        },
                        ["timeout_ms"] = 25000,
                    },
                    ["cast.stop"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Stop the active Chromecast image display on a home TV (e.g. 'Télé du haut' or 'Télé du bas').",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["device"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Target TV name (e.g. 'Télé du haut', 'Télé du bas')." },
                        },
                        ["timeout_ms"] = 15000,
                    },
                    ["ui.show_video"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Download and play a generated MP4/WebM video full-screen with sound on a pure black background on the tablet. Automatically returns to the EVE face when finished (or when tapping '← Retour Patate').",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["url"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Muse sandbox/workspace video path (e.g. sandbox://workspace/imagine_media/....mp4 or /fs/raw/...) or HTTPS video URL." },
                            ["video_base64"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional Base64-encoded MP4/WebM video." },
                            ["title"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional short French title displayed in the top bar." },
                            ["auto_close"] = new Dictionary<string, object?> { ["type"] = "boolean", ["description"] = "Auto-return to the EVE face right after playback ends (default true)." },
                        },
                        ["timeout_ms"] = 45000,
                    },
                    ["sound.play"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Play a real sound effect directly on the tablet speaker! ALWAYS call sound.play(sound='prout') to play a real random fart WAV whenever asked to fart / faire un prout (NEVER imitate a fart with your voice!). Also supports: giggle, wow, oops, curious, sad, snore.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["sound"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Sound name: 'prout' (default, plays a real random fart WAV), 'giggle', 'wow', 'oops', 'curious', 'sad', 'snore'." },
                        },
                        ["timeout_ms"] = 5000,
                    },
                    ["voice.set_tone"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Change Patate's speaking voice immediately (applied starting on this very reply and kept until changed again). Allowed presets: 'tres_grave' (very deep voice, pitch 0.76), 'patate' (default normal Patate voice, pitch 1.28), 'ecureuil' (funny high-pitched squirrel/chipmunk voice, pitch 1.78), 'helium' (ultra high-pitched squeaky helium voice, higher than ecureuil, pitch 2.35), 'robot' (cute computer channel vocoder at 165 Hz).",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["tone"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Voice tone preset: 'tres_grave', 'patate', 'ecureuil', 'helium', or 'robot'." },
                        },
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 5000,
                    },
                    ["camera.capture"] = new Dictionary<string, object?>
                    {
                        ["description"] = "ONLY call when the user EXPLICITLY asks to take a photo/selfie ('prends-moi en photo', 'fais une photo') OR asks you to view a physical drawing/object ('regarde mon dessin', 'regarde ce que je tiens'). NEVER call camera.capture for a simple 'regarde-moi' — use head.look_at_face instead (no photo!). Capture one max-resolution still JPEG frame from the tablet camera (front facing the user by default, or back camera behind the tablet). Returns jpeg-base64 with a fresh capture_id and captured_at_utc (ALWAYS decode this brand-new capture, NEVER an older file). Because the tablet camera sensor is modest, ALWAYS use your AI image editing/enhancement tool after capturing to produce a sharper, better-lit, faithful version without inventing details; if the photo shows a hand-held drawing on paper, extract ONLY the cropped/straightened drawing (remove hands, person, and background completely) and clean up shadows/creases on a clean page, then show it via ui.show_image(url=...) (default auto-close timer; set keep_open=true ONLY if explicitly asked).",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["facing"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "'front' (default, facing the child/user) or 'back' (behind the tablet)." },
                            ["show_preview"] = new Dictionary<string, object?> { ["type"] = "boolean", ["description"] = "Briefly show the captured photo on the tablet screen (default true)." },
                            ["frame_face"] = new Dictionary<string, object?> { ["type"] = "boolean", ["description"] = "When true (with facing='front'), runs local real-time ONNX YuNet face detection and smoothly turns the robot head to center the person before snapping the photo (e.g. 'prends-moi en photo' / selfie). Keep false (default) for drawings or objects." },
                        },
                        ["timeout_ms"] = 30000,
                    },
                    ["head.gesture"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Play an expressive 3-DOF gesture on the motorized robot head (Robot Controller / Godot sim) coupled with the matching EVE face expression: nod_yes (ALREADY performs 2 nods in a single call — call ONLY ONCE), shake_no (ALREADY shakes twice — call ONLY ONCE), tilt_curious, greet_wake, look_away_shy, excited_wiggle, sleepy_bow, listening, sleep (lower safely and relax motors), wake_up (rise to active rest pitch +45). Gestures are played relative to the current posture (default active rest pitch +45). NEVER call this while an interactive webapp/game (ui.show_html/ui.open_app/ui.open_url/games menu) or the Settings panel is open on screen: keep the head still at active rest so the child can touch the screen; head movement resumes only when the webapp/settings are closed and the EVE face is back.",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["gesture"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Gesture name (nod_yes, shake_no, tilt_curious, greet_wake, look_away_shy, excited_wiggle, sleepy_bow, listening, sleep, wake_up)." },
                        },
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 5000,
                    },
                    ["head.move"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Move the motorized robot head directly to a target angle in degrees (yaw left/right, pitch up/down, roll tilt). NEVER call this while an interactive webapp/game or the Settings panel is open on screen: keep the head still at active rest so the child can touch the screen undisturbed.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["yaw"] = new Dictionary<string, object?> { ["type"] = "number", ["description"] = "Horizontal turn in degrees (positive=left from the robot's perspective, negative=right)." },
                            ["pitch"] = new Dictionary<string, object?> { ["type"] = "number", ["description"] = "Vertical nod OFFSET in degrees from the active rest posture (pitch +45, 0=horizon, +90=ceiling): omit or 0 = stay at active rest, negative = tilt down/forward from there, positive = tilt up/back. To sleep (lower and relax motors), use head.gesture sleep instead." },
                            ["roll"] = new Dictionary<string, object?> { ["type"] = "number", ["description"] = "Side head tilt in degrees (positive=tilt to the robot's right, negative=left)." },
                        },
                        ["timeout_ms"] = 5000,
                    },
                    ["head.look_at_face"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Turn the motorized robot head (Pan + Tilt) via local real-time face detection to look at the person speaking WITHOUT taking, previewing, enhancing, or displaying any photo. ALWAYS use this tool (and NEVER camera.capture) for 'regarde-moi', 'tourne-toi vers moi', 'fais-moi face', or 'trouve mon visage' when no photo or object/drawing was requested. NEVER call while an interactive webapp/game or Settings panel is open.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 20000,
                    },
                    ["head.get_pose"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Read the current motorized robot head position (pan/yaw, tilt/pitch, roll in degrees, offset from active rest +45°, axis limits, relaxed/off state, and dock_state). Safe read-only query.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 5000,
                    },
                    ["head.check_dock"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Check whether the tablet is physically attached to its motorized arm using a quick ±4° micro-pan correlated with the tablet's 60 Hz gyroscope (requires AC power). Updates dock_state ('docked_unknown', 'docked_mapped', or 'detached').",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 10000,
                    },
                    ["head.idle_scan"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Read or configure the autonomous idle presence head scan (disabled by default, persisted locally). Call with no arguments to read state without changing settings. Disable during games, stories, sleep, or when asked not to move. Never takes photos or speaks on ordinary detection.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["enabled"] = new Dictionary<string, object?> { ["type"] = "boolean", ["description"] = "Enable or disable autonomous idle presence scanning." },
                            ["after_minutes"] = new Dictionary<string, object?> { ["type"] = "number", ["description"] = "Minutes of inactivity before first scan (default 3, range 0.1..120)." },
                            ["interval_minutes"] = new Dictionary<string, object?> { ["type"] = "number", ["description"] = "Minutes between repeated scans with ±30% jitter (default 5, range 0.2..240)." },
                            ["quiet_hours"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Local quiet hours 'HH:mm-HH:mm' (default '21:00-07:00', '' = never)." },
                        },
                        ["timeout_ms"] = 5000,
                    },
                    ["head.reflexes"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Read or toggle the native speech-synchronized head reflexes (automatic nod_yes/shake_no/tilt_curious/excited_wiggle on obvious reply openings, at most one per reply, never during a webapp/game or the Settings panel, persisted locally, enabled by default). Call with no arguments to read state. You do NOT need to call head.gesture for ordinary yes/no replies — the reflexes handle it in sync with the voice; still call head.gesture explicitly when the child asks you to move your head.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["enabled"] = new Dictionary<string, object?> { ["type"] = "boolean", ["description"] = "Enable or disable the native gesture reflexes." },
                        },
                        ["timeout_ms"] = 5000,
                    },
                    ["thought.set"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Store ONE pending thought (a short sentence ready to say later) shown as a small thought bubble icon on Patate's face. The thought is NEVER spoken spontaneously: the child hears it only by tapping the bubble or by asking. Setting a new thought replaces the previous one. Use sparingly (a few per day at most), only when there is something genuinely worth saying later (weather change, something noticed, a follow-up). Check thought.journal() first to avoid repeats.",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["text"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "The exact short sentence Patate will say later (child-friendly French, one short sentence)." },
                        },
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["type"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Thought category (e.g. 'weather', 'memory', 'morning'); the same type as the previous thought is refused (variety)." },
                            ["expires_hours"] = new Dictionary<string, object?> { ["type"] = "number", ["description"] = "Hours before the thought expires silently (default 2)." },
                            ["source_event"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "What triggered this thought (e.g. 'weather.snow_started')." },
                        },
                        ["timeout_ms"] = 5000,
                    },
                    ["thought.get"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Read the current pending thought (or null if none). Call it when the child taps the thought bubble or asks what you want to tell them ('qu'est-ce que tu veux me dire ?'), say it aloud in your own tone (1-2 short sentences), then call thought.clear(reason='said'). If there is no pending thought, answer honestly and briefly — never invent one on the spot.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 5000,
                    },
                    ["thought.clear"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Clear the pending thought without speaking it (reason omitted or 'cancelled'), or consume it after speaking it aloud (reason='said', which arms a cooldown for that thought type).",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["reason"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "'said' after speaking it aloud, or any other string to discard it silently." },
                        },
                        ["timeout_ms"] = 5000,
                    },
                    ["thought.journal"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Read the interaction journal summary (counts by type/outcome, active cooldowns, recent entries; types and dates only, no conversation content). Check it before thought.set to avoid repeating what was ignored or said recently.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["days"] = new Dictionary<string, object?> { ["type"] = "number", ["description"] = "Lookback window in days (default 7, max 30)." },
                        },
                        ["timeout_ms"] = 5000,
                    },
                    ["room.scan"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Sweep the motorized head across 5 yaw angles (-80°, -40°, 0°, +40°, +80°) at a safe pitch (>= +24°, default +26° horizon), capture front and back 640x480 frames (10 tiles), and return ONE labeled 5x2 panoramic mosaic JPEG. Run pitch=26 for horizon/walls/furniture and pitch=45 for ceiling/desk, then call room.save_map(room_name?, landmarks).",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["pitch"] = new Dictionary<string, object?> { ["type"] = "number", ["description"] = "Safe tilt/pitch in degrees (clamped to [24, 80], default 26 for horizon; use 45 for ceiling/desk)." },
                        },
                        ["timeout_ms"] = 45000,
                    },
                    ["room.save_map"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Persist a mapped room, its short summary, and its visible landmarks into local rooms.json (along with the cached 32x24 reference thumbnail from the last room check/scan), and mark dock_state='docked_mapped'.",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["landmarks"] = new Dictionary<string, object?> { ["type"] = "array", ["description"] = "Array of landmarks: {label, camera ('front'|'back'), yaw, pitch, description}." },
                        },
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["room_name"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Human-readable room name (e.g. 'Cuisine', 'Salon'). Optional if unknown." },
                            ["room_id"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Existing room id to update silently." },
                            ["summary"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Short 1-sentence description of the room layout and atmosphere." },
                            ["ceiling_pitch"] = new Dictionary<string, object?> { ["type"] = "number", ["description"] = "Optional pitch angle (degrees, 24–90) where the ceiling starts. Stored as a reference ONLY — never limits looking up at a standing person." },
                        },
                        ["timeout_ms"] = 5000,
                    },
                    ["room.set_ceiling"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Memorize the pitch angle where the ceiling is in the current room (or room_id) without overwriting landmarks or summary. If pitch is omitted, reads the current head servo pitch via ping. Informational reference ONLY — does NOT limit looking up at a tall/standing person.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["pitch"] = new Dictionary<string, object?> { ["type"] = "number", ["description"] = "Ceiling pitch in degrees (clamped to [24, 90]). Omit to capture the head's current pitch." },
                            ["room_id"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional target room id (defaults to current room)." },
                        },
                        ["timeout_ms"] = 5000,
                    },
                    ["room.list"] = new Dictionary<string, object?>
                    {
                        ["description"] = "List all mapped rooms saved locally in rooms.json along with the current room, summary, landmarks, and dock_state.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 5000,
                    },
                    ["room.look_at"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Turn the motorized robot head directly to a mapped landmark in the current room using its exact absolute (yaw, pitch) coordinates from rooms.json plus any detected base yaw offset (safe >= +24°). Verifies alignment locally (0 AI tokens); if local verification is uncertain (visual_fallback=true, or return_photo=true), attaches a verification JPEG (capture_id + data_base64) — inspect it and silently fine-tune with head.move if the landmark is off-center or missing (never show it with ui.show_image). Returns behind=true without moving if the landmark is behind the tablet (back camera).",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["landmark"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Name or keyword of the landmark (e.g. 'TV', 'fenêtre', 'plante', 'foyer')." },
                        },
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["return_photo"] = new Dictionary<string, object?> { ["type"] = "boolean", ["description"] = "If true, always attach the quick verification JPEG even when local alignment succeeds. Default false." },
                        },
                        ["timeout_ms"] = 12000,
                    },
                    ["room.recenter"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Quickly recalibrate the base horizontal yaw offset (Δyaw) against the stored panoramic reference strip using 1 front frame at pitch=26° (local, zero AI vision tokens). Use if the tablet was slightly rotated/shifted on the desk.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 8000,
                    },
                    ["conversation.stop"] = new Dictionary<string, object?>
                    {
                        ["description"] = "End the active voice conversation and return the tablet immediately to wake-word standby (no follow-up listening). Call with silent=false (default) when the user says 'bye bye', 'au revoir', 'stop', 'bonne nuit' and reply briefly 'Bye bye !'. Call with silent=true ONLY when the audio is a false wake-word trigger, background noise, TV, gibberish, or conversation not addressed to you — the tablet immediately suppresses any spoken reply and returns silently to standby. NEVER call silent=true after playing a game turn, calling webapp.call_action, or announcing a move/reply (use silent=false or let the turn finish normally).",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["silent"] = new Dictionary<string, object?> { ["type"] = "boolean", ["description"] = "If true, suppress any spoken reply/bye-bye on the tablet (ONLY for false wake-word triggers or background noise with nothing to say; NEVER after a game turn or webapp.call_action). Default false." },
                        },
                        ["timeout_ms"] = 5000,
                    },
                    ["ui.show_settings"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Open the native touch 'Settings' panel on the tablet screen (four tabs: 'audio', 'stt', 'routines', and 'spotify').",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["tab"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Initial tab to display: 'audio' (default), 'stt', 'tv', 'routines', 'spotify', or 'head'." },
                        },
                        ["timeout_ms"] = 5000,
                    },
                    ["routine.list"] = new Dictionary<string, object?>
                    {
                        ["description"] = "List all proactive scheduled routines stored locally on the tablet (routines.json).",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 5000,
                    },
                    ["routine.set"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Create or update a local automation/routine stored on the tablet (routines.json). Supports scheduled routines (trigger='schedule' with time/days), event-driven routines (trigger='tv_youtube' when a Google TV plays YouTube), AND on-demand command skills/automations (trigger='command' with triggers=['démarrer roblox', ...] and a prompt Patate executes when asked), plus delivery mode ('immediate' or 'queue').",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["id"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Short slug identifier (e.g. 'briefing-matin', 'demarrer-roblox', 'lancer-crunchyroll')." },
                            ["prompt"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Instruction executed by Patate when the routine/command triggers." },
                        },
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["trigger"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "'schedule' (default, time-based), 'tv_youtube' (Google TV playing YouTube >= 90s), or 'command' (on-demand skill/automation invoked by voice)." },
                            ["triggers"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Comma-separated or array of voice trigger phrases for trigger='command' (e.g. 'démarrer roblox, jouer à roblox')." },
                            ["delivery"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "'immediate' (default, speak now or orange pending face) or 'queue' (run silently and queue message into inbox with blinking notification badge, offered at end of conversation or on tap)." },
                            ["time"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Local time in HH:mm format (required for trigger='schedule', e.g. '07:15', '17:00')." },
                            ["days"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "'weekdays', 'weekend', 'daily', 'once', or comma-separated/array of day names (mon..sun)." },
                            ["label"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Human-readable French label." },
                            ["enabled"] = new Dictionary<string, object?> { ["type"] = "boolean", ["description"] = "Enable or pause the routine (default true)." },
                            ["require_light"] = new Dictionary<string, object?> { ["type"] = "boolean", ["description"] = "Wait until the room is lit via LightSensor before speaking (default true)." },
                            ["window_minutes"] = new Dictionary<string, object?> { ["type"] = "integer", ["description"] = "Catch-up window in minutes for scheduled routines (default 20)." },
                            ["cooldown_minutes"] = new Dictionary<string, object?> { ["type"] = "integer", ["description"] = "Cooldown in minutes between triggers for event routines like 'tv_youtube' (default 30)." },
                            ["expires_at"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Local expiration time HH:mm (e.g. '08:00' for morning briefing)." },
                            ["expires_after_minutes"] = new Dictionary<string, object?> { ["type"] = "integer", ["description"] = "Alternative expiration duration in minutes when expires_at is not set (default 120)." },
                        },
                        ["timeout_ms"] = 5000,
                    },
                    ["routine.delete"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Delete a proactive routine from the tablet by id.",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["id"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Routine id to delete." },
                        },
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 5000,
                    },
                    ["inbox.add"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Queue a notification message into Patate's local inbox (triggers a blinking envelope badge on the tablet face; Patate will ask 'J'ai des messages pour toi, veux-tu les écouter ?' at the end of a conversation or read them when tapped/asked).",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["title"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Short French title (e.g. 'Nouvel épisode VF', 'Rappel école')." },
                            ["message"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Natural French message (1-2 sentences) to be spoken later when the user wants to listen." },
                        },
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["expires_after_hours"] = new Dictionary<string, object?> { ["type"] = "number", ["description"] = "Auto-expiration in hours (default 48)." },
                            ["source_routine_id"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional originating routine id." },
                        },
                        ["timeout_ms"] = 5000,
                    },
                    ["inbox.list"] = new Dictionary<string, object?>
                    {
                        ["description"] = "List all pending non-expired notification messages in Patate's inbox without removing them.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 5000,
                    },
                    ["inbox.consume"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Pop and remove pending message(s) from Patate's inbox so they are read aloud once and never repeated. Omit id to consume all pending messages.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["id"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional specific message id to consume; omit to consume all messages." },
                        },
                        ["timeout_ms"] = 5000,
                    },
                    ["tv.now_playing"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Inspect what is currently playing on the home Google TV Streamers (Télé du bas / Télé du haut) via local ADB, including active app and exact YouTube video title + channel.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["device"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional TV name (e.g. 'Télé du bas' or 'Télé du haut'). Omit to inspect all Google TVs." },
                        },
                        ["timeout_ms"] = 25000,
                    },
                    ["tv.launch_show"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Launch a specific Netflix or Crunchyroll series/episode directly in the native Google TV app on 'Télé du bas' or 'Télé du haut' via local ADB deep-link.",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["device"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Target TV name: 'Télé du bas' or 'Télé du haut'." },
                            ["url"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Direct HTTPS URL: https://www.netflix.com/title/<id> or /watch/<id>, or https://www.crunchyroll.com/series/<id> or /watch/<id>." },
                        },
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["platform"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "'netflix' or 'crunchyroll'." },
                            ["title"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Human-readable show title." },
                        },
                        ["timeout_ms"] = 25000,
                    },
                    ["tv.list_devices"] = new Dictionary<string, object?>
                    {
                        ["description"] = "List all registered Samsung and Google TV devices saved in Settings -> TV (tv-devices.json) with their name, type, IP, Wake-on-LAN MAC availability, and pairing status.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 5000,
                    },
                    ["tv.switch_input"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Power on a registered Samsung TV if it is off/in standby (Wake-on-LAN using saved MAC and/or KEY_POWER when safe) and switch it to a specific HDMI input (MobileBFF first, remote fallback). Uses the TV saved in Settings -> TV (or falls back to the Frame).",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["input"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Target input: 'hdmi1', 'hdmi2', 'hdmi3' or 'hdmi4'." },
                        },
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["device"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional TV name or id registered in Settings -> TV (defaults to the default Samsung TV)." },
                            ["power_on"] = new Dictionary<string, object?> { ["type"] = "boolean", ["description"] = "Whether to wake the TV first if off/in standby (default true)." },
                        },
                        ["timeout_ms"] = 60000,
                    },
                    ["tv.launch_app"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Launch an installed app on a home Google TV (« Télé du bas » / « Télé du haut ») via local ADB (e.g. Moonlight to stream games from the iMac, Steam Link, YouTube, Netflix). Checks the package is installed first.",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["app"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "App name: 'moonlight', 'steamlink', 'youtube', 'netflix', 'crunchyroll', or a full Android package id (e.g. 'com.limelight')." },
                        },
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["device"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Target TV name: 'Télé du bas' (default) or 'Télé du haut'." },
                        },
                        ["timeout_ms"] = 25000,
                    },
                    ["game.play_roblox"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Play Roblox on the big TV: ensures Roblox is running on the iMac (SSH, native app or browser fallback), then switches the Samsung Frame to HDMI2 (the iMac input). Use when the user asks to play Roblox on the TV.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 60000,
                    },
                    ["game.play_switch"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Play Nintendo Switch games on the big TV: ensures the streaming source on the iMac (Sunshine by default, or Steam Big Picture per imac.json switchMode), launches Moonlight on the « Télé du bas » Google TV, then switches the Samsung Frame to HDMI1 (the Google TV input). The gamepad paired to the Google TV is forwarded by Moonlight to the iMac.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 60000,
                    },
                    ["patate.sing"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Make Patate perform its signature song 'La Patate' on Spotify directly on the tablet while keeping Patate's EVE face visible (background playback synced with the Spotify buffer). Use action='stop' to stop singing.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["action"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "'start' (default) to start singing, or 'stop' to stop." },
                        },
                        ["timeout_ms"] = 45000,
                    },
                    ["spotify.play_story"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Play a French kids audio story from Spotify Podcasts directly on the tablet (read-only). Without topic: picks a random kids story from 'histoire enfant' podcasts. With topic (e.g. 'Passe-Partout'): searches 'histoire enfant <topic>' and plays the most relevant episode.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["topic"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional story theme/character (e.g. 'Passe-Partout', 'dinosaure', 'princesse'). Omit for a random French kids story." },
                            ["device"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional Spotify Connect device name; omit to play directly on the tablet." },
                        },
                        ["timeout_ms"] = 25000,
                    },
                    ["spotify.play"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Play music on Spotify directly on the tablet (read-only). Omit query & uri to shuffle Mayssam's default playlists. Pass query to search and play any song/artist on Spotify.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["query"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Song/artist/playlist to search and play immediately." },
                            ["uri"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional Spotify URI or open.spotify.com URL." },
                            ["type"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Search type: 'track' (default), 'playlist', 'episode', or 'show'." },
                            ["shuffle"] = new Dictionary<string, object?> { ["type"] = "boolean", ["description"] = "Enable shuffle for playlists (default false, true for default playlists)." },
                            ["device"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional Spotify Connect target device name; omit for tablet." },
                        },
                        ["timeout_ms"] = 25000,
                    },
                    ["spotify.search"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Search Spotify (read-only) for tracks, playlists, podcasts (shows) or episodes.",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["query"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Search query." },
                        },
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["type"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "'track' (default), 'playlist', 'episode', 'show', or comma-separated." },
                            ["limit"] = new Dictionary<string, object?> { ["type"] = "integer", ["description"] = "Max results (1-10, default 6)." },
                        },
                        ["timeout_ms"] = 20000,
                    },
                    ["spotify.control"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Control Spotify playback (read-only): pause, resume, next, previous, volume, or now_playing.",
                        ["required"] = new Dictionary<string, object?>
                        {
                            ["action"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "'pause', 'resume', 'next', 'previous', 'volume', or 'now_playing'." },
                        },
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["volume"] = new Dictionary<string, object?> { ["type"] = "integer", ["description"] = "Volume 0-100 when action='volume'." },
                        },
                        ["timeout_ms"] = 10000,
                    },
                    ["spotify.add_favorite_playlist"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Add a Spotify playlist to the tablet's local favorites list (read-only on the Spotify account). Accepts an open.spotify.com/playlist/... URL, a spotify:playlist:... URI, or a search query.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["url"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Spotify playlist URL (https://open.spotify.com/playlist/...) or URI (spotify:playlist:...)." },
                            ["query"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Search query to find a playlist by name when no URL is provided." },
                            ["name"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Optional friendly display name (fetched automatically from Spotify if omitted)." },
                        },
                        ["timeout_ms"] = 15000,
                    },
                    ["spotify.list_favorite_playlists"] = new Dictionary<string, object?>
                    {
                        ["description"] = "List all favorite Spotify playlists saved locally on the tablet.",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>(),
                        ["timeout_ms"] = 5000,
                    },
                    ["spotify.remove_favorite_playlist"] = new Dictionary<string, object?>
                    {
                        ["description"] = "Remove a playlist from the tablet's local favorites list (does NOT modify the Spotify account).",
                        ["required"] = new Dictionary<string, object?>(),
                        ["optional"] = new Dictionary<string, object?>
                        {
                            ["uri"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Playlist URI or URL." },
                            ["name"] = new Dictionary<string, object?> { ["type"] = "string", ["description"] = "Playlist name (partial match)." },
                        },
                        ["timeout_ms"] = 5000,
                    },
                },
            },
        };

    internal static byte[] EncodeLengthPrefixedJson(object payload)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(payload);
        byte[] framed = new byte[4 + json.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(framed.AsSpan(0, 4), (uint)json.Length);
        Buffer.BlockCopy(json, 0, framed, 4, json.Length);
        return framed;
    }

    internal sealed class LengthPrefixedDecoder
    {
        private readonly MemoryStream _buf = new();

        public List<string> Feed(byte[] chunk)
        {
            var messages = new List<string>();
            if (chunk.Length == 0) return messages;
            _buf.Seek(0, SeekOrigin.End);
            _buf.Write(chunk, 0, chunk.Length);

            byte[] arr = _buf.ToArray();
            int offset = 0;
            while (arr.Length - offset >= 4)
            {
                uint len = BinaryPrimitives.ReadUInt32LittleEndian(arr.AsSpan(offset, 4));
                if (len == 0 || len > MaxControlMessageBytes)
                {
                    throw new IOException($"Trame contrôle Muse invalide ({len} octets).");
                }
                if (arr.Length - offset - 4 < len) break;
                messages.Add(Encoding.UTF8.GetString(arr, offset + 4, (int)len));
                offset += 4 + (int)len;
            }

            if (offset > 0)
            {
                int remaining = arr.Length - offset;
                _buf.SetLength(0);
                if (remaining > 0)
                {
                    _buf.Write(arr, offset, remaining);
                }
            }
            return messages;
        }
    }

    private static string? ExtractCompletedText(JsonElement payload, string messageId)
    {
        string? display = TryGetRawString(payload, "display_text");
        if (!string.IsNullOrEmpty(display)) return display;

        if (payload.TryGetProperty("transcript", out JsonElement trEl))
        {
            if (trEl.ValueKind == JsonValueKind.String) return trEl.GetString();
            if (trEl.ValueKind == JsonValueKind.Object
                && trEl.TryGetProperty("messages", out JsonElement msgsEl)
                && msgsEl.ValueKind == JsonValueKind.Array)
            {
                JsonElement? lastAssistant = null;
                foreach (JsonElement m in msgsEl.EnumerateArray())
                {
                    if (m.ValueKind != JsonValueKind.Object) continue;
                    if (TryGetString(m, "role") != "assistant") continue;
                    if (TryGetString(m, "id") == messageId || lastAssistant is null) lastAssistant = m;
                }
                if (lastAssistant is { } asst
                    && asst.TryGetProperty("content", out JsonElement contentEl)
                    && contentEl.ValueKind == JsonValueKind.Array)
                {
                    var parts = new List<string>();
                    foreach (JsonElement item in contentEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object && TryGetString(item, "type") == "text")
                        {
                            string? txt = TryGetRawString(item, "text");
                            if (!string.IsNullOrEmpty(txt)) parts.Add(txt);
                        }
                    }
                    if (parts.Count > 0) return string.Join("\n", parts);
                }
            }
        }

        return TryGetRawString(payload, "content");
    }

    private static string? TryGetString(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString())
            ? el.GetString()!.Trim()
            : null;

    private static string? TryGetRawString(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    public async ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch { }
        if (_runTask is not null)
        {
            try { await _runTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        }
        _subscribeWake.Dispose();
        _cts.Dispose();
    }
}
