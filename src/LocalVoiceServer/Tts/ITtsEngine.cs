namespace LocalVoiceServer.Tts;

public interface ITtsEngine
{
    string Name { get; }

    /// <summary>Synthétise le texte en PCM 24 kHz mono 16 bits brut (format attendu par TabletApp).</summary>
    Task<byte[]> SynthesizePcm24kAsync(string text, string? voiceHint, CancellationToken ct);
}

/// <summary>
/// Moteur TTS capable d'envoyer les tranches PCM 24 kHz au fil de l'eau (streaming),
/// réduisant fortement le délai avant le premier son entendu sur la tablette.
/// </summary>
public interface IStreamingTtsEngine : ITtsEngine
{
    Task<int> SynthesizeStreamingPcm24kAsync(
        string text,
        string? voiceHint,
        Func<byte[], CancellationToken, Task> onChunk,
        CancellationToken ct);
}

/// <summary>Moteur TTS supportant un préchauffage asynchrone au démarrage du serveur.</summary>
public interface IWarmupTtsEngine
{
    void StartWarmupInBackground();
}
