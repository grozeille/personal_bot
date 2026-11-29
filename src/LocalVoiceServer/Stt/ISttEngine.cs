namespace LocalVoiceServer.Stt;

public interface ISttEngine
{
    string Name { get; }
    Task<string?> TranscribeAsync(byte[] pcm16k, CancellationToken ct);
}
