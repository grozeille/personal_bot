using System.Text.Json;

namespace LocalVoiceServer;

public sealed class ServerOptions
{
    public string Host { get; set; } = "0.0.0.0";
    public int Port { get; set; } = 8765;
}

public sealed class VadOptions
{
    /// <summary>auto | silero | energy</summary>
    public string Provider { get; set; } = "auto";
    public string ModelPath { get; set; } = "";
    public float SileroThreshold { get; set; } = 0.50f;
    public float MinSpeechDurationSec { get; set; } = 0.25f;
    public bool AutoGain { get; set; } = false;
    public float MaxAutoGain { get; set; } = 2.0f;
    public double MinSpeechRms { get; set; } = 0.0;
    public bool AllowBargeIn { get; set; } = true;
    public double BargeInMinRms { get; set; } = 1000.0;
    public double SpeechRmsThreshold { get; set; } = 250.0;
    public double VoiceZcrThreshold { get; set; } = 0.35;
    public int MinSpeechChunks { get; set; } = 3;
    public int SilenceTimeoutMs { get; set; } = 1100;
    public int MaxTurnMs { get; set; } = 15000;
    public int PreRollMs { get; set; } = 300;
}

public sealed class EnhancementOptions
{
    /// <summary>Débruiteur temps réel avant verrouillage voix : gtcrn | dpdfnet | off</summary>
    public string Denoiser { get; set; } = "off";
    /// <summary>Chemin du modèle ONNX de débruitage (vide = auto-détection dans LocalApplicationData\LocalVoiceServer\models).</summary>
    public string DenoiserModelPath { get; set; } = "";
    /// <summary>Active VoxLock (Target-Speaker Extraction temps réel) dès que la voix du locuteur est captée sur la 1ère phrase.</summary>
    public bool VoxLockEnabled { get; set; } = false;
    /// <summary>Dossier contenant enroll.onnx et chunk_int8.onnx (vide = auto-détection sherpa-onnx-voxlock-int8).</summary>
    public string VoxLockModelDir { get; set; } = "";
    public int NumThreads { get; set; } = 1;
    /// <summary>Durée minimale (en secondes) d'un énoncé pour enrôler VoxLock.</summary>
    public double VoxLockMinEnrollSeconds { get; set; } = 0.8;
}

public sealed class SmartTurnOptions
{
    /// <summary>Active Pipecat Smart Turn v3 (détection sémantique/prosodique de fin de phrase sur ONNX CPU).</summary>
    public bool Enabled { get; set; } = false;
    /// <summary>Chemin vers smart-turn-v3.2-cpu.onnx (vide = auto-détection).</summary>
    public string ModelPath { get; set; } = "";
    /// <summary>Silence court Silero (ms) avant d'interroger Smart Turn (ex. 400 ms au lieu de 1100 ms).</summary>
    public int ShortSilenceMs { get; set; } = 400;
    /// <summary>Silence maximal (ms) si Smart Turn estime que la phrase est encore incomplète (filet anti-blocage).</summary>
    public int MaxIncompleteSilenceMs { get; set; } = 1800;
    /// <summary>Seuil de probabilité (0..1) au-dessus duquel la phrase est jugée complète.</summary>
    public float CompleteThreshold { get; set; } = 0.50f;
}

public sealed class SpeakerLockOptions
{
    /// <summary>Active le verrouillage sur la voix du locuteur de la session + filtre de proximité.</summary>
    public bool Enabled { get; set; } = false;
    /// <summary>Chemin du modèle ONNX d'empreinte vocale (vide = auto-détection dans LocalApplicationData\LocalVoiceServer\models).</summary>
    public string ModelPath { get; set; } = "";
    public int NumThreads { get; set; } = 2;
    /// <summary>Seuil minimal de similarité cosinus (0..1) pour reconnaître la voix verrouillée.</summary>
    public float SimilarityThreshold { get; set; } = 0.45f;
    /// <summary>Seuil assoupli pour les très courtes réponses (&lt; 0,7 s, ex. "oui"/"non").</summary>
    public float ShortUtteranceThreshold { get; set; } = 0.30f;
    /// <summary>Durée minimale (en secondes) d'un énoncé pour enregistrer l'empreinte vocale initiale.</summary>
    public double MinEnrollDurationSec { get; set; } = 0.6;
    /// <summary>Ratio RMS minimal par rapport au locuteur verrouillé (ex. 0.35 = rejette les voix &lt; 35 % du volume de référence ; 0 = désactivé).</summary>
    public double RelativeProximityRatio { get; set; } = 0.35;
    /// <summary>Plafond du plancher de proximité relatif (évite qu'un cri initial à RMS=10000 bloque une voix normale ensuite).</summary>
    public double MaxRelativeProximityFloorRms { get; set; } = 1100.0;
    /// <summary>Autorise un autre interlocuteur proche à reprendre la main s'il prononce le mot-clé (ex. "patate").</summary>
    public bool AllowWakeWordHandoff { get; set; } = true;
    public string HandoffKeyword { get; set; } = "patate";
    /// <summary>RMS minimal pour tenter une reprise de main par mot-clé (évite d'appeler le STT sur le bruit lointain).</summary>
    public double HandoffMinRms { get; set; } = 1000.0;
}

public sealed class RecordingOptions
{
    /// <summary>Enregistre en local l'audio micro brut (raw-mic.wav), les énoncés VAD et events.jsonl pour rejeu/diagnostic.</summary>
    public bool Enabled { get; set; } = false;
    /// <summary>Dossier racine des enregistrements (vide = %LOCALAPPDATA%\LocalVoiceServer\recordings).</summary>
    public string Directory { get; set; } = "";
    /// <summary>Nombre maximal de sessions conservées sur disque (purge automatique des plus anciennes).</summary>
    public int MaxSessionsToKeep { get; set; } = 20;
}

public sealed class SttOptions
{
    /// <summary>auto | parakeet | whisper_http | gemini | windows</summary>
    public string Provider { get; set; } = "auto";
    public string Language { get; set; } = "fr-FR";
    public string ModelDir { get; set; } = "";
    public int NumThreads { get; set; } = 4;
    public string WhisperUrl { get; set; } = "";
    public string WhisperModel { get; set; } = "whisper-1";
    public string GeminiModel { get; set; } = "gemini-4-hydrogen";
}

public sealed class LlmOptions
{
    /// <summary>Fournisseur texte : ollama (local) | meta | gemini</summary>
    public string Provider { get; set; } = "ollama";
    /// <summary>Nom du modèle pour le fournisseur choisi (ex. gemma4:12b, muse-spark-1.3-contributor, gemini-3.8-flash).</summary>
    public string Model { get; set; } = "gemma4:12b";
    /// <summary>Fournisseur multimodal/vision : ollama (local, ne partage pas les photos) | same | meta | gemini</summary>
    public string VisionProvider { get; set; } = "ollama";
    /// <summary>Modèle utilisé pour la vision lorsque VisionProvider != same (ou modèle vision Ollama).</summary>
    public string VisionModel { get; set; } = "gemma4:12b";
    public bool Think { get; set; } = true;
    /// <summary>Optionnel pour Meta si Think=true : "" | low | medium | high</summary>
    public string ReasoningEffort { get; set; } = "";
    public string OllamaUrl { get; set; } = "http://127.0.0.1:11434";
    public int NumCtx { get; set; } = 8192;
    public int TimeoutSeconds { get; set; } = 60;
    public int MaxToolRounds { get; set; } = 6;
    /// <summary>Autorise le LLM à renvoyer [IGNORE] (silence total) si la phrase ne s'adresse visiblement pas à lui.</summary>
    public bool AllowIgnoreResponse { get; set; } = false;
}

public sealed class QwenRustTtsOptions
{
    /// <summary>Chemin vers tts-server.exe (vide = auto-détection dans %LOCALAPPDATA%\LocalVoiceServer\qwen3-tts-rust).</summary>
    public string ExePath { get; set; } = "";
    /// <summary>Dossier modèle Qwen3-TTS (vide = auto-détection dans le cache Hugging Face 0.6B-CustomVoice).</summary>
    public string ModelPath { get; set; } = "";
    public string Url { get; set; } = "http://127.0.0.1:5051";
    public bool AutoStart { get; set; } = true;
    public string Voice { get; set; } = "aiden";
    public string Language { get; set; } = "french";
    /// <summary>cuda | cpu | auto</summary>
    public string Device { get; set; } = "cuda";
    /// <summary>Dossier des DLLs CUDA 13 (vide = auto-détection dans NVIDIA GPU Computing Toolkit\CUDA\v13.*).</summary>
    public string CudaBinDir { get; set; } = "";
    public int StartupTimeoutSeconds { get; set; } = 45;
}

public sealed class PiperTtsOptions
{
    /// <summary>Chemin vers piper.exe (vide = auto-détection %USERPROFILE%\.local\bin\piper.exe).</summary>
    public string ExePath { get; set; } = "";
    /// <summary>Chemin vers le modèle .onnx (vide = auto-détection vits-piper-fr_FR-siwis-medium).</summary>
    public string ModelPath { get; set; } = "";
    public int SampleRate { get; set; } = 22050;
    public int SpeakerId { get; set; } = 0;
    public double SentenceSilence { get; set; } = 0.15;
}

public sealed class GeminiTtsOptions
{
    public string Model { get; set; } = "gemini-3.8-flash-lite-tts";
    public string Voice { get; set; } = "Puck";
    /// <summary>Si vrai, la voix serveur prime sur la voix envoyée par le client dans setup (ex. Sadaltager).</summary>
    public bool OverrideClientVoice { get; set; } = true;
}

public sealed class TtsOptions
{
    /// <summary>qwen_rust (GPU) | piper (CPU) | gemini (Cloud) | supertonic | kokoro | sherpa_vits | windows | auto</summary>
    public string Provider { get; set; } = "auto";
    /// <summary>Repli automatique si le provider principal échoue : piper | supertonic | windows | "" (désactivé).</summary>
    public string FallbackProvider { get; set; } = "";
    public string ModelDir { get; set; } = "";
    public string Language { get; set; } = "fr";
    public int SpeakerId { get; set; } = 0;
    public float Speed { get; set; } = 1.0f;
    public int NumSteps { get; set; } = 5;
    public int NumThreads { get; set; } = 4;
    public string Voice { get; set; } = "Microsoft Hortense Desktop";
    public int Rate { get; set; } = 1;
    // Champs hérités conservés pour compatibilité ascendante :
    public string PiperExe { get; set; } = "";
    public string PiperModel { get; set; } = "";
    public int PiperSampleRate { get; set; } = 22050;
    public string GeminiModel { get; set; } = "";
    public string GeminiVoice { get; set; } = "";
    public int ChunkSizeBytes { get; set; } = 9600;
    public QwenRustTtsOptions QwenRust { get; set; } = new();
    public PiperTtsOptions Piper { get; set; } = new();
    public GeminiTtsOptions Gemini { get; set; } = new();
}

public sealed class CharmServerOptions
{
    public string AvatarControlHost { get; set; } = "127.0.0.1";
    public int AvatarControlPort { get; set; } = 9060;
    public string QuietHoursStart { get; set; } = "21:00";
    public string QuietHoursEnd { get; set; } = "07:30";
    public int ApprovalTimeoutSeconds { get; set; } = 30;
    public int MaxActiveTasks { get; set; } = 20;
    public int PollIntervalSeconds { get; set; } = 10;
    /// <summary>Dossier de persistance JSON (vide = %LOCALAPPDATA%\LocalVoiceServer).</summary>
    public string DataDirectory { get; set; } = "";
    /// <summary>Catégories d'actions sensibles exigeant une confirmation tactile ✗ / ✓.</summary>
    public List<string> RequireApprovalFor { get; set; } = new()
    {
        "webhook",
        "delete_all_tasks",
        "external_action",
    };
}

public sealed class VoiceServerConfig
{
    public ServerOptions Server { get; set; } = new();
    public VadOptions Vad { get; set; } = new();
    public EnhancementOptions Enhancement { get; set; } = new();
    public SmartTurnOptions SmartTurn { get; set; } = new();
    public SpeakerLockOptions SpeakerLock { get; set; } = new();
    public RecordingOptions Recording { get; set; } = new();
    public SttOptions Stt { get; set; } = new();
    public LlmOptions Llm { get; set; } = new();
    public TtsOptions Tts { get; set; } = new();
    public CharmServerOptions Charm { get; set; } = new();
    public string? GeminiApiKey { get; set; }
    public string? MetaApiKey { get; set; }
}

/// <summary>
/// Résout la clé Gemini dans le même ordre que TabletApp :
/// GEMINI_API_KEY → configuration appsettings → User Secrets partagé.
/// </summary>
public static class GeminiApiKeyResolver
{
    internal const string SharedUserSecretsId = "2845a56a-79cc-4c30-b8b0-654897b03861";

    public static string? Resolve(string? configuredKey = null, string? secretsPath = null) =>
        ResolveFromEnvOrSecrets("GEMINI_API_KEY", "Gemini:ApiKey", configuredKey, secretsPath);

    internal static string? ResolveFromEnvOrSecrets(
        string envVarName,
        string secretProperty,
        string? configuredKey,
        string? secretsPath)
    {
        string? env = Environment.GetEnvironmentVariable(envVarName);
        if (!string.IsNullOrWhiteSpace(env))
        {
            return env.Trim();
        }
        if (!string.IsNullOrWhiteSpace(configuredKey))
        {
            return configuredKey.Trim();
        }
        string path = secretsPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "UserSecrets", SharedUserSecretsId, "secrets.json");
        try
        {
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty(secretProperty, out JsonElement key)
                    && key.GetString() is { Length: > 0 } value)
                {
                    return value.Trim();
                }
            }
        }
        catch
        {
        }
        return null;
    }
}

/// <summary>
/// Résout la clé Meta Model API (Muse Spark) :
/// META_API_KEY → Meta:ApiKey (appsettings) → User Secrets partagé ("Meta:ApiKey").
/// </summary>
public static class MetaApiKeyResolver
{
    public static string? Resolve(string? configuredKey = null, string? secretsPath = null) =>
        GeminiApiKeyResolver.ResolveFromEnvOrSecrets("META_API_KEY", "Meta:ApiKey", configuredKey, secretsPath);
}
