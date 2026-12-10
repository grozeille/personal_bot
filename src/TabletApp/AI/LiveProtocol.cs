using System.Text.Json;

namespace TabletApp.AI;

/// <summary>Appel d'outil reçu (set_emotion : Emotion renseigné ; move_head : Yaw/Pitch/Roll ; uno_* : Cards/Top/Color/Stack/Count/Players/Retry ; get_weather : City/Day ; charm : Facing/Question/Title/Avatar/Outfit/Theme).</summary>
internal sealed record LiveToolCall(string Id, string Name, string? Emotion, string? Sound, string? Gesture,
    double? Yaw = null, double? Pitch = null, double? Roll = null, string? Query = null, string? Camera = null,
    string? Cards = null, string? Top = null, string? Color = null, double? Stack = null, double? Count = null,
    double? Players = null, bool? Retry = null, string? City = null, string? Day = null,
    string? Facing = null, string? Question = null, string? Avatar = null, string? Outfit = null, string? Theme = null);

/// <summary>Mise à jour serveur décodée (plusieurs aspects peuvent coexister).</summary>
internal sealed record LiveServerUpdate(
    bool SetupComplete,
    bool TurnComplete,
    bool Interrupted,
    bool GoAway,
    byte[]? Audio,
    string? InputTranscript,
    string? OutputTranscript,
    IReadOnlyList<LiveToolCall> ToolCalls,
    IReadOnlyList<string> CancelledIds)
{
    internal static LiveServerUpdate Empty { get; } = new(
        false, false, false, false, null, null, null,
        Array.Empty<LiveToolCall>(), Array.Empty<string>());
}

/// <summary>
/// Protocole brut Gemini Live (BidiGenerateContent JSON). Construit les
/// messages client et décode les messages serveur. Sans réseau : testé.
/// </summary>
internal static class LiveProtocol
{
    internal const string Endpoint =
        "wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1beta.GenerativeService.BidiGenerateContent";
    internal const string Model = "models/gemini-3.8-live";

    /// <summary>Langue imposée (transcription + réponses), sinon hallucinations (es/de).</summary>
    internal const string LanguageCode = "fr-FR";

    /// <summary>Endpoint Live effectif : variable LIVE_ENDPOINT, puis appsettings "Live":"Endpoint", sinon Google.</summary>
    internal static string ResolveEndpoint(string? configPath = null)
    {
        if (configPath is null)
        {
            string? env = Environment.GetEnvironmentVariable("LIVE_ENDPOINT");
            if (!string.IsNullOrWhiteSpace(env))
            {
                return env.Trim();
            }
        }
        try
        {
            string path = configPath ?? System.IO.Path.Combine(AppContext.BaseDirectory, "appsettings.json");
            if (System.IO.File.Exists(path))
            {
                using var doc = JsonDocument.Parse(System.IO.File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("Live", out JsonElement live)
                    && live.TryGetProperty("Endpoint", out JsonElement ep)
                    && ep.GetString() is { Length: > 0 } configured
                    && !string.IsNullOrWhiteSpace(configured))
                {
                    return configured.Trim();
                }
            }
        }
        catch
        {
        }
        return Endpoint;
    }

    /// <summary>Vrai si l'endpoint pointe vers un serveur autre que Google Gemini Live (ex. LocalVoiceServer).</summary>
    internal static bool IsCustomEndpoint(string? endpoint = null)
    {
        string target = string.IsNullOrWhiteSpace(endpoint) ? ResolveEndpoint() : endpoint.Trim();
        return !target.StartsWith("wss://generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Voix Live (appsettings "Live":"Voice", null = défaut API).</summary>
    internal static string? ResolveVoice(string? configPath = null)
    {
        try
        {
            string path = configPath ?? System.IO.Path.Combine(AppContext.BaseDirectory, "appsettings.json");
            if (!System.IO.File.Exists(path))
            {
                return null;
            }
            using var doc = JsonDocument.Parse(System.IO.File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("Live", out JsonElement live)
                || !live.TryGetProperty("Voice", out JsonElement voice)
                || voice.GetString() is not { Length: > 0 } name)
            {
                return null;
            }
            return name;
        }
        catch
        {
            return null;
        }
    }

    private static object BuildSpeechConfig(string? voiceName) =>
        string.IsNullOrWhiteSpace(voiceName)
            ? new { languageCode = LanguageCode }
            : new
            {
                languageCode = LanguageCode,
                voiceConfig = new { prebuiltVoiceConfig = new { voiceName } },
            };

    public static string BuildSetup(string systemPrompt, IReadOnlyList<string> emotions, IReadOnlyList<string> sounds, IReadOnlyList<string> gestures, string? voiceName = null) =>
        JsonSerializer.Serialize(new
        {
            setup = new
            {
                model = Model,
                generationConfig = new
                {
                    responseModalities = new[] { "AUDIO" },
                    speechConfig = BuildSpeechConfig(voiceName),
                },
                systemInstruction = new
                {
                    parts = new[] { new { text = systemPrompt } },
                },
                tools = new[]
                {
                    new
                    {
                        functionDeclarations = new object[]
                        {
                            new
                            {
                                name = "set_emotion",
                                description = "Change le visage du robot pour l'émotion ressentie.",
                                parameters = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        emotion = new
                                        {
                                            type = "STRING",
                                            description = "L'émotion à afficher sur le visage.",
                                            @enum = emotions,
                                        },
                                    },
                                    required = new[] { "emotion" },
                                },
                                behavior = "NON_BLOCKING",
                            },
                            new
                            {
                                name = "play_gesture",
                                description = "Joue un geste de la tete (bouge + expression + son eventuel).",
                                parameters = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        gesture = new
                                        {
                                            type = "STRING",
                                            description = "Le geste a jouer.",
                                            @enum = gestures,
                                        },
                                    },
                                    required = new[] { "gesture" },
                                },
                                behavior = "NON_BLOCKING",
                            },
                            new
                            {
                                name = "play_sound",
                                description = "Joue un petit son robot.",
                                parameters = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        sound = new
                                        {
                                            type = "STRING",
                                            description = "Le son voulu.",
                                            @enum = sounds,
                                        },
                                    },
                                    required = new[] { "sound" },
                                },
                                behavior = "NON_BLOCKING",
                            },
                            new
                            {
                                name = "play_fart",
                                description = "Joue un prout, sans parler.",
                                behavior = "NON_BLOCKING",
                            },
                            new
                            {
                                name = "end_conversation",
                                description = "Termine la discussion quand l'enfant dit au revoir ou demande d'arreter.",
                            },
                            new
                            {
                                name = "pause_conversation",
                                description = "Suspend la discussion quand l'enfant dit attends, pause ou tais-toi deux minutes. La reprise garde le contexte.",
                            },
                            new
                            {
                                name = "run_calibration",
                                description = "Relance la calibration du wake word quand on le demande.",
                            },
                            new
                            {
                                name = "search_wikipedia",
                                description = "Cherche un sujet sur Wikipédia en français et renvoie le résumé.",
                                parameters = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        query = new { type = "STRING", description = "Le sujet à chercher.", },
                                    },
                                    required = new[] { "query" },
                                },
                            },
                            new
                            {
                                name = "get_datetime",
                                description = "Renvoie la date, le jour de la semaine, l'heure locale et le moment de la journée sur la tablette. Appelle-le dès qu'on demande l'heure, la date ou le jour.",
                            },
                            new
                            {
                                name = "get_location",
                                description = "Localise la tablette (ville, région, pays uniquement — jamais d'adresse de rue). Appelle-le dès qu'on demande où on est ou dans quelle ville on se trouve.",
                            },
                            new
                            {
                                name = "get_weather",
                                description = "Renvoie la météo (température réelle et ressentie, ciel, vent, pluie/neige) et les prévisions d'aujourd'hui ou demain, ainsi que le guide d'habillement scolaire si on est le matin (aujourd'hui) ou pour demain. Appelle-le dès qu'on demande la météo, le temps qu'il fait ou comment s'habiller.",
                                parameters = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        city = new { type = "STRING", description = "Nom de la ville (optionnel). Laisse vide pour la météo locale autour de la tablette.", },
                                        day = new
                                        {
                                            type = "STRING",
                                            description = "Jour demandé : 'today' (aujourd'hui, par défaut) ou 'tomorrow' (demain).",
                                            @enum = new[] { "today", "tomorrow" },
                                        },
                                    },
                                },
                            },
                            new
                            {
                                name = "load_skill",
                                description = "Charge les règles d'une skill (jeu, savoir-faire) par son nom.",
                                parameters = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        query = new { type = "STRING", description = "Le nom de la skill (voir la liste).", },
                                    },
                                    required = new[] { "query" },
                                },
                            },
                            new
                            {
                                name = "search_pokemon",
                                description = "Cherche un Pokémon dans le Pokédex local (tolère les fautes) et renvoie sa fiche.",
                                parameters = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        query = new { type = "STRING", description = "Le nom entendu, même approximatif.", },
                                    },
                                    required = new[] { "query" },
                                },
                            },
                            new
                            {
                                name = "draw_pokemon",
                                description = "Tire un Pokémon mystère au sort pour un jeu de devinettes.",
                            },
                            new
                            {
                                name = "take_photo",
                                description = "Ouvre la caméra, prend une photo et l'envoie pour que tu puisses voir. Appelle-le dès qu'on te montre quelque chose ou qu'on te demande si tu vois quelque chose.",
                                parameters = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        camera = new
                                        {
                                            type = "STRING",
                                            description = "Caméra à utiliser : 'front' (face à l'enfant, par défaut) ou 'back' (arrière, vers la table).",
                                            @enum = new[] { "front", "back" },
                                        },
                                    },
                                },
                            },
                            new
                            {
                                name = "move_head",
                                description = "Tourne la tête vers une pose (yaw : + vers sa gauche ; pitch : + levée ; roll : + penchée à sa droite). Au moins un axe. La pose est tenue jusqu'au prochain mouvement.",
                                parameters = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        yaw = new { type = "NUMBER", description = "Rotation gauche/droite en degrés.", },
                                        pitch = new { type = "NUMBER", description = "Inclinaison haut/bas en degrés.", },
                                        roll = new { type = "NUMBER", description = "Inclinaison latérale en degrés.", },
                                    },
                                },
                            },
                            new
                            {
                                name = "uno_new_game",
                                description = "Démarre une nouvelle partie de Uno : distribue 8 cartes secrètes au robot et affiche le plateau. Appelle-le dès qu'on propose de jouer au Uno. Passe players si le nombre de joueurs (robot inclus) est déjà connu.",
                                parameters = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        players = new { type = "NUMBER", description = "Nombre total de joueurs en comptant le robot (ex. 2, 3, 4). Laisse vide si non précisé (le robot demandera).", },
                                    },
                                },
                            },
                            new
                            {
                                name = "uno_set_players",
                                description = "Définit ou corrige le nombre total de joueurs (robot inclus) pour la partie de Uno en cours. À 2 joueurs, passe ton tour et inverser font rejouer le robot ; à 3 joueurs ou plus, ils ne font plus rejouer le robot.",
                                parameters = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        players = new { type = "NUMBER", description = "Nombre total de joueurs en comptant le robot (ex. 2, 3, 4).", },
                                    },
                                    required = new[] { "players" },
                                },
                            },
                            new
                            {
                                name = "uno_play_turn",
                                description = "Joue automatiquement le tour du robot au Uno (le jeu choisit tout seul la meilleure carte ou pioche et affiche tout à l'écran). Passe simplement la carte annoncée sur la pile dans top (ex. '0 bleu', '6 bleu', '+1 rouge', 'joker', '+2'), ou laisse top vide si le robot commence.",
                                parameters = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        top = new { type = "STRING", description = "Carte que le joueur vient de poser sur la pile (ex. '0 bleu', '6 bleu', '+1 rouge', 'passe ton tour vert', 'joker', '+2'). Laisse vide si le robot commence OU si le joueur vient de piocher/passer son tour.", },
                                        color = new { type = "STRING", description = "Couleur choisie par le joueur si la pile est un joker ou un +2 : rouge, jaune, vert ou bleu.", },
                                        stack = new { type = "NUMBER", description = "Total du cumul +1/+2 en cours si plusieurs +1/+2 ont été empilés (0 sinon).", },
                                        players = new { type = "NUMBER", description = "Nombre total de joueurs (robot inclus) si le joueur le précise en même temps que sa carte (ex. 3).", },
                                    },
                                },
                            },
                            new
                            {
                                name = "uno_undo_turn",
                                description = "Annule le dernier coup joué par le robot au Uno : remet ses cartes en main et met à jour l'affichage à l'écran. Peut aussi corriger le nombre de joueurs (players) et rejouer immédiatement le coup corrigé (retry=true). Appelle TOUJOURS cet outil si le joueur dit que tu t'es trompé, que tu dois annuler, corriger ou reprendre tes cartes.",
                                parameters = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        players = new { type = "NUMBER", description = "Nouveau nombre total de joueurs (robot inclus) si le coup était faux à cause du nombre de joueurs (ex. 3).", },
                                        retry = new { type = "BOOLEAN", description = "true pour rejouer immédiatement le dernier tour après annulation (ex. pour ne poser qu'une seule carte à 3 joueurs ou avec la bonne carte top) ; false pour simplement annuler et reprendre les cartes en main.", },
                                        top = new { type = "STRING", description = "Nouvelle carte sur la pile si la pile précédente avait été mal comprise (utilisé avec retry=true).", },
                                        color = new { type = "STRING", description = "Couleur choisie si top est un joker (utilisé avec retry=true).", },
                                    },
                                },
                            },
                            new
                            {
                                name = "uno_end_game",
                                description = "Termine la partie de Uno, range les cartes et réaffiche le visage du robot. Appelle-le dès que l'enfant veut arrêter le Uno, enlever les cartes ou changer de jeu (sans couper la discussion).",
                                behavior = "NON_BLOCKING",
                            },
                            new
                            {
                                name = "schedule_reminder",
                                description = "Programme un rappel proactif ou un minuteur (ex. 'rappelle-moi dans 15 minutes de sortir le gâteau').",
                                parameters = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        title = new { type = "STRING", description = "Titre court du rappel.", },
                                        delay_minutes = new { type = "NUMBER", description = "Délai en minutes à partir de maintenant (ex. 5, 15).", },
                                        at_iso = new { type = "STRING", description = "Date/heure ISO-8601 locale si une heure précise est demandée (ex. '2026-12-10T08:00:00').", },
                                        spoken_message = new { type = "STRING", description = "Phrase amicale que l'avatar dira quand le rappel sonnera.", },
                                    },
                                    required = new[] { "title" },
                                },
                            },
                            new
                            {
                                name = "create_research_task",
                                description = "Lance une recherche asynchrone en arrière-plan (ex. 'cherche-moi des infos sur les volcans et préviens-moi quand c'est prêt').",
                                parameters = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        query = new { type = "STRING", description = "Sujet de recherche.", },
                                        title = new { type = "STRING", description = "Titre court affiché sur la notification.", },
                                    },
                                    required = new[] { "query" },
                                },
                            },
                            new
                            {
                                name = "list_tasks",
                                description = "Liste les rappels et tâches proactives en cours.",
                            },
                            new
                            {
                                name = "cancel_task",
                                description = "Annule un rappel ou une tâche proactive par son identifiant ou son titre.",
                                parameters = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        id_or_title = new { type = "STRING", description = "Identifiant ou mot-clé du titre de la tâche à annuler.", },
                                    },
                                    required = new[] { "id_or_title" },
                                },
                            },
                            new
                            {
                                name = "customize_avatar",
                                description = "Change l'apparence de l'avatar 3D Muse Charm (personnage, accessoire/tenue ou ambiance jour/nuit).",
                                parameters = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        avatar = new { type = "STRING", description = "Avatar 3D : 'squirtle' ou 'robot'.", @enum = new[] { "squirtle", "robot" }, },
                                        outfit = new { type = "STRING", description = "Accessoire : 'none', 'cap_red', 'glasses', 'crown', 'headphones'.", @enum = new[] { "none", "cap_red", "glasses", "crown", "headphones" }, },
                                        theme = new { type = "STRING", description = "Ambiance lumineuse : 'auto_time', 'morning', 'day', 'evening', 'night'.", @enum = new[] { "auto_time", "morning", "day", "evening", "night" }, },
                                    },
                                },
                            },
                            new
                            {
                                name = "capture_camera",
                                description = "Capture une photo avec la caméra frontale ou arrière de la tablette pour voir un objet ou un dessin et répondre à une question.",
                                parameters = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        facing = new { type = "STRING", description = "Caméra : 'front' ou 'back' (par défaut 'back' pour montrer un objet).", @enum = new[] { "front", "back" }, },
                                        question = new { type = "STRING", description = "Question ou élément à observer sur la photo.", },
                                    },
                                    required = new[] { "facing" },
                                },
                            },
                            new
                            {
                                name = "request_user_approval",
                                description = "Demande une confirmation tactile explicite ✗ / ✓ à l'utilisateur sur la tablette avant toute action sensible (expire automatiquement au bout de 30 s).",
                                parameters = new
                                {
                                    type = "OBJECT",
                                    properties = new
                                    {
                                        title = new { type = "STRING", description = "Titre court de la demande.", },
                                        summary = new { type = "STRING", description = "Explication claire de l'action proposée.", },
                                        action_payload = new { type = "STRING", description = "Détail technique optionnel de l'action à exécuter si approuvée.", },
                                    },
                                    required = new[] { "title", "summary" },
                                },
                            }
                        },
                    },
                },
                inputAudioTranscription = new { },
                outputAudioTranscription = new { },
            },
        });

    public static string BuildAudioChunk(byte[] pcm16k) => JsonSerializer.Serialize(new
    {
        realtimeInput = new
        {
            audio = new
            {
                data = Convert.ToBase64String(pcm16k),
                mimeType = "audio/pcm;rate=16000",
            },
        },
    });

    /// <summary>Envoie une image JPEG dans le flux vidéo Live pour que le modèle l'analyse.</summary>
    public static string BuildVideoFrame(byte[] jpegBytes) => JsonSerializer.Serialize(new
    {
        realtimeInput = new
        {
            video = new
            {
                data = Convert.ToBase64String(jpegBytes),
                mimeType = "image/jpeg",
            },
        },
    });

    public static string BuildTurnComplete() => JsonSerializer.Serialize(new
    {
        clientContent = new { turnComplete = true },
    });

    public static string BuildClientTurn(string text) => JsonSerializer.Serialize(new
    {
        clientContent = new
        {
            turns = new[]
            {
                new
                {
                    role = "user",
                    parts = new[] { new { text } },
                },
            },
            turnComplete = true,
        },
    });

    public static string BuildToolResponse(IEnumerable<(string Id, string Name)> calls) =>
        JsonSerializer.Serialize(new
        {
            toolResponse = new
            {
                functionResponses = calls.Select(call => new
                {
                    id = call.Id,
                    name = call.Name,
                    response = new { result = "ok" },
                }).ToArray(),
            },
        });

    /// <summary>Réponse de tool avec contenu (recherche, skill...).</summary>
    public static string BuildToolResponse(string id, string name, string result) =>
        JsonSerializer.Serialize(new
        {
            toolResponse = new
            {
                functionResponses = new[]
                {
                    new
                    {
                        id,
                        name,
                        response = new { result },
                    },
                },
            },
        });

    /// <summary>Réponse de tool multimodale avec image JPEG intégrée (parts.inlineData).</summary>
    public static string BuildToolResponse(string id, string name, string result, byte[] jpegBytes) =>
        JsonSerializer.Serialize(new
        {
            toolResponse = new
            {
                functionResponses = new[]
                {
                    new
                    {
                        id,
                        name,
                        response = new { result },
                        parts = new[]
                        {
                            new
                            {
                                inlineData = new
                                {
                                    mimeType = "image/jpeg",
                                    data = Convert.ToBase64String(jpegBytes),
                                },
                            },
                        },
                    },
                },
            },
        });

    public static LiveServerUpdate ParseUpdate(string json)
    {
        using var doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (root.TryGetProperty("setupComplete", out _))
        {
            return LiveServerUpdate.Empty with { SetupComplete = true };
        }
        if (root.TryGetProperty("toolCall", out JsonElement toolCall)
            && toolCall.TryGetProperty("functionCalls", out JsonElement calls))
        {
            var list = new List<LiveToolCall>();
            foreach (JsonElement call in calls.EnumerateArray())
            {
                string id = call.TryGetProperty("id", out JsonElement idEl)
                    ? idEl.GetString() ?? "" : "";
                string name = call.TryGetProperty("name", out JsonElement nameEl)
                    ? nameEl.GetString() ?? "" : "";
                list.Add(new LiveToolCall(id, name, ReadEmotion(call), ReadSound(call), ReadGesture(call),
                    ReadAxis(call, "yaw"), ReadAxis(call, "pitch"), ReadAxis(call, "roll"), ReadArg(call, "query"), ReadArg(call, "camera"),
                    ReadArg(call, "cards"), ReadArg(call, "top"), ReadArg(call, "color"), ReadAxis(call, "stack"), ReadAxis(call, "count"),
                    ReadAxis(call, "players"), ReadBool(call, "retry"), ReadArg(call, "city"), ReadArg(call, "day"),
                    ReadArg(call, "facing"), ReadArg(call, "question"), ReadArg(call, "avatar"), ReadArg(call, "outfit"), ReadArg(call, "theme")));
            }
            return LiveServerUpdate.Empty with { ToolCalls = list };
        }
        if (root.TryGetProperty("toolCallCancellation", out JsonElement cancel)
            && cancel.TryGetProperty("ids", out JsonElement ids))
        {
            var list = new List<string>();
            foreach (JsonElement id in ids.EnumerateArray())
            {
                if (id.GetString() is { } value)
                {
                    list.Add(value);
                }
            }
            return LiveServerUpdate.Empty with { CancelledIds = list };
        }
        if (root.TryGetProperty("goAway", out _))
        {
            return LiveServerUpdate.Empty with { GoAway = true };
        }
        if (root.TryGetProperty("serverContent", out JsonElement content))
        {
            byte[]? audio = null;
            if (content.TryGetProperty("modelTurn", out JsonElement turn)
                && turn.TryGetProperty("parts", out JsonElement parts))
            {
                var bytes = new List<byte>();
                foreach (JsonElement part in parts.EnumerateArray())
                {
                    if (part.TryGetProperty("inlineData", out JsonElement blob)
                        && blob.TryGetProperty("data", out JsonElement data)
                        && data.GetString() is { Length: > 0 } encoded)
                    {
                        try
                        {
                            bytes.AddRange(Convert.FromBase64String(encoded));
                        }
                        catch (FormatException)
                        {
                        }
                    }
                }
                if (bytes.Count > 0)
                {
                    audio = bytes.ToArray();
                }
            }
            return new LiveServerUpdate(
                SetupComplete: false,
                TurnComplete: Flag(content, "turnComplete"),
                Interrupted: Flag(content, "interrupted"),
                GoAway: false,
                Audio: audio,
                InputTranscript: Transcript(content, "inputTranscription"),
                OutputTranscript: Transcript(content, "outputTranscription"),
                ToolCalls: Array.Empty<LiveToolCall>(),
                CancelledIds: Array.Empty<string>());
        }
        return LiveServerUpdate.Empty;
    }

    private static bool Flag(JsonElement content, string name) =>
        content.TryGetProperty(name, out JsonElement flag)
        && flag.ValueKind == JsonValueKind.True;

    private static string? Transcript(JsonElement content, string name) =>
        content.TryGetProperty(name, out JsonElement node)
        && node.TryGetProperty("text", out JsonElement text)
        && text.GetString() is { Length: > 0 } value
            ? value
            : null;

    private static string? ReadGesture(JsonElement call)
    {
        if (!call.TryGetProperty("args", out JsonElement args))
        {
            return null;
        }
        if (args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty("gesture", out JsonElement direct)
            && direct.GetString() is { Length: > 0 } wanted)
        {
            return wanted;
        }
        if (args.ValueKind == JsonValueKind.String
            && args.GetString() is { Length: > 0 } encoded)
        {
            try
            {
                using var doc = JsonDocument.Parse(encoded);
                if (doc.RootElement.TryGetProperty("gesture", out JsonElement nested)
                    && nested.GetString() is { Length: > 0 } nestedWanted)
                {
                    return nestedWanted;
                }
            }
            catch (JsonException)
            {
            }
        }
        return null;
    }

    /// <summary>Lit un argument chaîne (args objet ou stringifiés).</summary>
    private static string? ReadArg(JsonElement call, string key)
    {
        if (!call.TryGetProperty("args", out JsonElement args))
        {
            return null;
        }
        if (args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty(key, out JsonElement direct)
            && direct.GetString() is { Length: > 0 } wanted)
        {
            return wanted;
        }
        if (args.ValueKind == JsonValueKind.String
            && args.GetString() is { Length: > 0 } encoded)
        {
            try
            {
                using var doc = JsonDocument.Parse(encoded);
                if (doc.RootElement.TryGetProperty(key, out JsonElement nested)
                    && nested.GetString() is { Length: > 0 } nestedWanted)
                {
                    return nestedWanted;
                }
            }
            catch (JsonException)
            {
            }
        }
        return null;
    }

    private static string? ReadSound(JsonElement call)
    {
        if (!call.TryGetProperty("args", out JsonElement args))
        {
            return null;
        }
        if (args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty("sound", out JsonElement direct)
            && direct.GetString() is { Length: > 0 } wanted)
        {
            return wanted;
        }
        if (args.ValueKind == JsonValueKind.String
            && args.GetString() is { Length: > 0 } encoded)
        {
            try
            {
                using var doc = JsonDocument.Parse(encoded);
                if (doc.RootElement.TryGetProperty("sound", out JsonElement nested)
                    && nested.GetString() is { Length: > 0 } nestedWanted)
                {
                    return nestedWanted;
                }
            }
            catch (JsonException)
            {
            }
        }
        return null;
    }

    /// <summary>Lit un axe move_head (nombre ou chaîne numérique, args objet ou stringifiés).</summary>
    private static double? ReadAxis(JsonElement call, string axis)
    {
        if (!call.TryGetProperty("args", out JsonElement args))
        {
            return null;
        }
        if (args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty(axis, out JsonElement direct)
            && ReadDouble(direct) is { } value)
        {
            return value;
        }
        if (args.ValueKind == JsonValueKind.String
            && args.GetString() is { Length: > 0 } encoded)
        {
            try
            {
                using var doc = JsonDocument.Parse(encoded);
                if (doc.RootElement.TryGetProperty(axis, out JsonElement nested)
                    && ReadDouble(nested) is { } nestedValue)
                {
                    return nestedValue;
                }
            }
            catch (JsonException)
            {
            }
        }
        return null;
    }

    private static bool? ReadBool(JsonElement call, string key)
    {
        if (!call.TryGetProperty("args", out JsonElement args))
        {
            return null;
        }
        if (args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty(key, out JsonElement direct)
            && TryReadBoolElement(direct) is { } value)
        {
            return value;
        }
        if (args.ValueKind == JsonValueKind.String
            && args.GetString() is { Length: > 0 } encoded)
        {
            try
            {
                using var doc = JsonDocument.Parse(encoded);
                if (doc.RootElement.TryGetProperty(key, out JsonElement nested)
                    && TryReadBoolElement(nested) is { } nestedValue)
                {
                    return nestedValue;
                }
            }
            catch (JsonException)
            {
            }
        }
        return null;
    }

    private static bool? TryReadBoolElement(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.True)
        {
            return true;
        }
        if (element.ValueKind == JsonValueKind.False)
        {
            return false;
        }
        if (element.ValueKind == JsonValueKind.String
            && bool.TryParse(element.GetString(), out bool parsed))
        {
            return parsed;
        }
        return null;
    }

    private static double? ReadDouble(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Number
            && element.TryGetDouble(out double value)
            && double.IsFinite(value))
        {
            return value;
        }
        if (element.ValueKind == JsonValueKind.String
            && double.TryParse(element.GetString(),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double parsed)
            && double.IsFinite(parsed))
        {
            return parsed;
        }
        return null;
    }

    private static string? ReadEmotion(JsonElement call)
    {
        if (!call.TryGetProperty("args", out JsonElement args))
        {
            return null;
        }
        if (args.ValueKind == JsonValueKind.Object
            && args.TryGetProperty("emotion", out JsonElement direct)
            && direct.GetString() is { Length: > 0 } feeling)
        {
            return feeling;
        }
        if (args.ValueKind == JsonValueKind.String
            && args.GetString() is { Length: > 0 } encoded)
        {
            try
            {
                using var doc = JsonDocument.Parse(encoded);
                if (doc.RootElement.TryGetProperty("emotion", out JsonElement nested)
                    && nested.GetString() is { Length: > 0 } nestedFeeling)
                {
                    return nestedFeeling;
                }
            }
            catch (JsonException)
            {
            }
        }
        return null;
    }
}
