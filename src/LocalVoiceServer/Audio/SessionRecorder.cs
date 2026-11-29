using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace LocalVoiceServer.Audio;

/// <summary>
/// Enregistre en local l'audio micro brut d'une session (raw-mic.wav), chaque énoncé VAD
/// (utt-001.wav, ...) et un journal JSONL horodaté (events.jsonl) pour pouvoir rejouer
/// et comparer les réglages VAD / SpeakerLock / STT hors-ligne.
/// </summary>
public sealed class SessionRecorder : IDisposable
{
    private readonly object _sync = new();
    private readonly FileStream _rawWavStream;
    private readonly StreamWriter _eventsWriter;
    private readonly DateTime _startedUtc;
    private long _rawDataBytes;
    private int _utteranceSeq;
    private bool _disposed;

    public string SessionDir { get; }

    private SessionRecorder(string sessionDir)
    {
        SessionDir = sessionDir;
        Directory.CreateDirectory(sessionDir);
        _startedUtc = DateTime.UtcNow;

        string rawPath = Path.Combine(sessionDir, "raw-mic.wav");
        _rawWavStream = new FileStream(rawPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
        // En-tête WAV RIFF 44 octets mis à jour à la fermeture.
        _rawWavStream.Write(PcmAudio.WrapWav(ReadOnlySpan<byte>.Empty, PcmAudio.InputSampleRate));

        string eventsPath = Path.Combine(sessionDir, "events.jsonl");
        _eventsWriter = new StreamWriter(
            new FileStream(eventsPath, FileMode.Create, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
        };
    }

    public static string DefaultRootDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LocalVoiceServer", "recordings");

    public static SessionRecorder? TryStart(RecordingOptions options, ILogger? logger = null)
    {
        if (!options.Enabled)
        {
            return null;
        }
        try
        {
            string root = string.IsNullOrWhiteSpace(options.Directory)
                ? DefaultRootDir
                : options.Directory.Trim();
            Directory.CreateDirectory(root);
            PruneOldSessions(root, Math.Max(1, options.MaxSessionsToKeep));

            string dirName = $"session-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}";
            string sessionDir = Path.Combine(root, dirName);
            var rec = new SessionRecorder(sessionDir);
            logger?.LogInformation("Enregistrement session activé : {Dir}", sessionDir);
            return rec;
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Impossible de démarrer l'enregistrement de session : {Msg}", ex.Message);
            return null;
        }
    }

    public void AppendRawMic(ReadOnlySpan<byte> pcm16k)
    {
        if (pcm16k.Length == 0)
        {
            return;
        }
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _rawWavStream.Write(pcm16k);
            _rawDataBytes += pcm16k.Length;
        }
    }

    public string? SaveUtterance(byte[] pcm16k, string prefix = "utt")
    {
        if (pcm16k.Length == 0)
        {
            return null;
        }
        int seq;
        lock (_sync)
        {
            if (_disposed)
            {
                return null;
            }
            seq = ++_utteranceSeq;
        }
        string safePrefix = string.IsNullOrWhiteSpace(prefix) ? "utt" : prefix.Trim();
        string fileName = $"{safePrefix}-{seq:D3}.wav";
        try
        {
            File.WriteAllBytes(Path.Combine(SessionDir, fileName), PcmAudio.WrapWav(pcm16k, PcmAudio.InputSampleRate));
            return fileName;
        }
        catch
        {
            return null;
        }
    }

    public void LogEvent(string type, object payload)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            try
            {
                string line = JsonSerializer.Serialize(new
                {
                    tSec = Math.Round((DateTime.UtcNow - _startedUtc).TotalSeconds, 2),
                    type,
                    data = payload,
                });
                _eventsWriter.WriteLine(line);
            }
            catch
            {
            }
        }
    }

    internal static void PruneOldSessions(string root, int maxKeep)
    {
        try
        {
            var dirs = Directory.GetDirectories(root, "session-*")
                .Select(d => new DirectoryInfo(d))
                .OrderByDescending(d => d.CreationTimeUtc)
                .ToList();
            for (int i = Math.Max(0, maxKeep - 1); i < dirs.Count; i++)
            {
                try
                {
                    dirs[i].Delete(recursive: true);
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            try
            {
                // Met à jour les tailles RIFF et data dans l'en-tête WAV.
                uint dataSize = (uint)Math.Min(_rawDataBytes, uint.MaxValue - 44);
                Span<byte> buf = stackalloc byte[4];
                _rawWavStream.Seek(4, SeekOrigin.Begin);
                BinaryPrimitives.WriteUInt32LittleEndian(buf, 36 + dataSize);
                _rawWavStream.Write(buf);
                _rawWavStream.Seek(40, SeekOrigin.Begin);
                BinaryPrimitives.WriteUInt32LittleEndian(buf, dataSize);
                _rawWavStream.Write(buf);
                _rawWavStream.Flush();
            }
            catch
            {
            }
            finally
            {
                _rawWavStream.Dispose();
                _eventsWriter.Dispose();
            }
        }
    }
}
