namespace LocalVoiceServer.Audio;

public readonly record struct VadResult(bool SpeechStarted, byte[]? CompletedUtterance);

public interface IVad
{
    string Name { get; }
    bool InSpeech { get; }
    VadResult Feed(ReadOnlySpan<byte> pcm16k);
    byte[]? Flush();
    void Reset();
}

/// <summary>
/// VAD local énergie + ZCR (même critères que TabletApp) avec tampon de
/// pré-roulement et découpage déterministe basé sur la durée PCM (16 kHz).
/// </summary>
public sealed class EnergyVad : IVad
{
    private const int BytesPerMs = PcmAudio.InputSampleRate * PcmAudio.BytesPerSample / 1000; // 32 o/ms

    private readonly VadOptions _options;
    private readonly Queue<byte[]> _preRoll = new();
    private int _preRollBytes;
    private readonly MemoryStream _speechBuffer = new();
    private int _speechChunks;
    private int _silenceMs;
    private int _turnMs;
    private bool _speechConfirmed;

    public EnergyVad(VadOptions? options = null)
    {
        _options = options ?? new VadOptions();
    }

    public string Name => "energy-rms-zcr";

    public bool InSpeech => _speechConfirmed;

    public VadResult Feed(ReadOnlySpan<byte> pcm16k)
    {
        if (pcm16k.Length < 2)
        {
            return default;
        }
        int chunkMs = Math.Max(1, pcm16k.Length / BytesPerMs);
        double rms = PcmAudio.ComputeRms(pcm16k);
        double zcr = PcmAudio.ComputeZcr(pcm16k);
        bool voiced = rms >= _options.SpeechRmsThreshold && zcr < _options.VoiceZcrThreshold;
        bool startedNow = false;

        if (!_speechConfirmed)
        {
            if (voiced)
            {
                if (_speechChunks == 0)
                {
                    DrainPreRollIntoSpeech();
                }
                _speechBuffer.Write(pcm16k);
                _turnMs += chunkMs;
                _speechChunks++;
                _silenceMs = 0;
                if (_speechChunks >= _options.MinSpeechChunks)
                {
                    _speechConfirmed = true;
                    startedNow = true;
                }
            }
            else
            {
                if (_speechChunks > 0)
                {
                    // Faux départ bref (bruit isolé) : on jette le tampon partiel.
                    _speechBuffer.SetLength(0);
                    _speechChunks = 0;
                    _turnMs = 0;
                }
                PushPreRoll(pcm16k);
            }
            return new VadResult(startedNow, null);
        }

        // Parole confirmée : on accumule jusqu'à silence prolongé ou durée max.
        _speechBuffer.Write(pcm16k);
        _turnMs += chunkMs;
        if (voiced)
        {
            _silenceMs = 0;
        }
        else
        {
            _silenceMs += chunkMs;
        }

        if (_silenceMs >= _options.SilenceTimeoutMs || _turnMs >= _options.MaxTurnMs)
        {
            byte[] utterance = _speechBuffer.ToArray();
            Reset();
            return new VadResult(false, utterance);
        }

        return default;
    }

    public byte[]? Flush()
    {
        if (!_speechConfirmed || _speechBuffer.Length == 0)
        {
            Reset();
            return null;
        }
        byte[] utterance = _speechBuffer.ToArray();
        Reset();
        return utterance;
    }

    public void Reset()
    {
        _speechBuffer.SetLength(0);
        _preRoll.Clear();
        _preRollBytes = 0;
        _speechChunks = 0;
        _silenceMs = 0;
        _turnMs = 0;
        _speechConfirmed = false;
    }

    private void PushPreRoll(ReadOnlySpan<byte> chunk)
    {
        int maxBytes = Math.Max(0, _options.PreRollMs) * BytesPerMs;
        if (maxBytes == 0)
        {
            return;
        }
        byte[] copy = chunk.ToArray();
        _preRoll.Enqueue(copy);
        _preRollBytes += copy.Length;
        while (_preRollBytes > maxBytes && _preRoll.Count > 1)
        {
            _preRollBytes -= _preRoll.Dequeue().Length;
        }
    }

    private void DrainPreRollIntoSpeech()
    {
        while (_preRoll.Count > 0)
        {
            byte[] chunk = _preRoll.Dequeue();
            _speechBuffer.Write(chunk, 0, chunk.Length);
        }
        _preRollBytes = 0;
    }
}
