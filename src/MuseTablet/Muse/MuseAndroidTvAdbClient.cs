using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MuseTablet.Muse;

internal sealed record MuseTvNowPlaying(
    bool Reachable,
    string DeviceName,
    string IpAddress,
    string? ForegroundPackage = null,
    string? MediaPackage = null,
    string? PlaybackState = null,
    string? Title = null,
    string? ChannelOrArtist = null,
    string? Error = null)
{
    public bool IsYouTubePlaying =>
        string.Equals(MediaPackage, "com.google.android.youtube.tv", StringComparison.OrdinalIgnoreCase)
        && string.Equals(PlaybackState, "PLAYING", StringComparison.OrdinalIgnoreCase);

    public string VideoKey =>
        $"{IpAddress}|{MediaPackage}|{Title}|{ChannelOrArtist}";
}

internal sealed record MuseTvLaunchResult(
    bool Ok,
    string Message,
    string? DeviceName = null,
    string? DeviceIp = null,
    string? Platform = null,
    string? Url = null);

/// <summary>
/// Client ADB TCP 100 % natif .NET 8 (port 5555, zéro adb.exe, zéro NuGet externe, compatible win-x86)
/// pour piloter les Google TV Streamer sur le réseau local :
/// - Lecture en direct de la session média (`dumpsys media_session`) : titre + chaîne YouTube en cours
/// - Lancement direct d'une série/épisode dans les apps natives Netflix (`com.netflix.ninja`) et Crunchyroll (`com.crunchyroll.crunchyroid`)
/// - Gestion automatique de la clé RSA ADB (`%LocalAppData%\MuseTablet\adbkey` ou fallback `~/.android/adbkey`).
/// </summary>
internal sealed class MuseAndroidTvAdbClient
{
    public const int DefaultAdbPort = 5555;
    private const uint A_CNXN = 0x4e584e43;
    private const uint A_AUTH = 0x48545541;
    private const uint A_OPEN = 0x4e45504f;
    private const uint A_OKAY = 0x59414b4f;
    private const uint A_CLSE = 0x45534c43;
    private const uint A_WRTE = 0x45545257;

    private static readonly Regex SafeUrlCharsRegex = new(
        @"^[A-Za-z0-9._~:/?#\[\]@!$&'()*+,;=%-]+$",
        RegexOptions.Compiled);

    private static readonly Regex PlaybackStateRegex = new(
        @"state=([A-Z_]+)\(\d+\)",
        RegexOptions.Compiled);

    private static readonly Regex TopActivityPkgRegex = new(
        @"u\d+\s+([a-zA-Z0-9._]+)/",
        RegexOptions.Compiled);

    private readonly string _keyDirectory;
    private readonly Func<string, string, CancellationToken, Task<string>>? _shellOverride;
    private readonly object _keyLock = new();
    private string? _cachedPrivatePem;
    private string? _cachedPublicKey;

    public MuseAndroidTvAdbClient(
        string? keyDirectory = null,
        Func<string, string, CancellationToken, Task<string>>? shellOverride = null)
    {
        _keyDirectory = string.IsNullOrWhiteSpace(keyDirectory)
            ? MuseCredentialStore.DefaultStateDirectory
            : keyDirectory.Trim();
        _shellOverride = shellOverride;
    }

    /// <summary>
    /// Valide strictement qu'une URL de streaming est un deep-link Netflix ou Crunchyroll sûr (anti-injection shell).
    /// </summary>
    public static bool TryValidateStreamingUrl(string? rawUrl, string? platformHint, out string normalizedUrl, out string platform, out string packageName, out string error)
    {
        normalizedUrl = "";
        platform = "";
        packageName = "";
        error = "";

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            error = "URL de la série/vidéo manquante.";
            return false;
        }

        string trimmed = rawUrl.Trim();
        if (!SafeUrlCharsRegex.IsMatch(trimmed) || trimmed.Contains('\'') || trimmed.Contains('"') || trimmed.Contains('`'))
        {
            error = "URL invalide (caractères non autorisés).";
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "Seules les URLs HTTPS Netflix ou Crunchyroll sont autorisées.";
            return false;
        }

        string host = uri.Host.ToLowerInvariant();
        string path = uri.AbsolutePath;

        if (host is "netflix.com" or "www.netflix.com")
        {
            if (!Regex.IsMatch(path, @"^/(?:[a-z]{2}(?:-[a-z]{2})?/)?(?:title|watch)/\d+/?$", RegexOptions.IgnoreCase))
            {
                error = "URL Netflix attendue au format https://www.netflix.com/title/<id> ou /watch/<id>.";
                return false;
            }
            normalizedUrl = uri.AbsoluteUri;
            platform = "netflix";
            packageName = "com.netflix.ninja";
            return true;
        }

        if (host is "crunchyroll.com" or "www.crunchyroll.com")
        {
            if (!Regex.IsMatch(path, @"^/(?:[a-z]{2}(?:-[a-z]{2})?/)?(?:series|watch)/[A-Za-z0-9_-]+(?:/[A-Za-z0-9._-]+)?/?$", RegexOptions.IgnoreCase))
            {
                error = "URL Crunchyroll attendue au format https://www.crunchyroll.com/series/<id> ou /watch/<id>.";
                return false;
            }
            normalizedUrl = uri.AbsoluteUri;
            platform = "crunchyroll";
            packageName = "com.crunchyroll.crunchyroid";
            return true;
        }

        error = $"Plateforme non supportée ({host}) : uniquement Netflix et Crunchyroll.";
        return false;
    }

    public async Task<MuseTvLaunchResult> TestConnectionAsync(string deviceName, string ipAddress, CancellationToken ct = default)
    {
        try
        {
            string outText = await RunShellAsync(ipAddress, "echo MUSE_ADB_OK", ct).ConfigureAwait(false);
            if (outText.Contains("MUSE_ADB_OK", StringComparison.Ordinal))
            {
                return new MuseTvLaunchResult(true, $"ADB OK sur « {deviceName} » ({ipAddress}).", deviceName, ipAddress);
            }
            return new MuseTvLaunchResult(false, $"Réponse ADB inattendue sur « {deviceName} » ({ipAddress}).", deviceName, ipAddress);
        }
        catch (Exception ex)
        {
            return new MuseTvLaunchResult(false, $"ADB injoignable sur « {deviceName} » ({ipAddress}) : {ex.Message}", deviceName, ipAddress);
        }
    }

    public async Task<MuseTvNowPlaying> GetNowPlayingAsync(string deviceName, string ipAddress, CancellationToken ct = default)
    {
        try
        {
            string combined = await RunShellAsync(
                ipAddress,
                "dumpsys activity activities | grep -E 'topResumedActivity|mResumedActivity' | head -n 3; echo '===MS==='; dumpsys media_session | grep -E 'package=|active=|state=PlaybackState|description=' | head -n 60",
                ct).ConfigureAwait(false);

            return ParseNowPlaying(deviceName, ipAddress, combined);
        }
        catch (Exception ex)
        {
            return new MuseTvNowPlaying(false, deviceName, ipAddress, Error: ex.Message);
        }
    }

    public async Task<MuseTvLaunchResult> LaunchStreamingUrlAsync(
        string deviceName,
        string ipAddress,
        string rawUrl,
        string? platformHint = null,
        string? title = null,
        CancellationToken ct = default)
    {
        if (!TryValidateStreamingUrl(rawUrl, platformHint, out string url, out string platform, out string pkg, out string err))
        {
            return new MuseTvLaunchResult(false, err, deviceName, ipAddress, platformHint, rawUrl);
        }

        try
        {
            string extra = platform == "netflix" ? " -e source 30" : "";
            string cmd = $"input keyevent KEYCODE_WAKEUP; am start -a android.intent.action.VIEW -d '{url}'{extra} -p {pkg}";
            string output = await RunShellAsync(ipAddress, cmd, ct).ConfigureAwait(false);
            if (output.Contains("Error:", StringComparison.OrdinalIgnoreCase)
                && !output.Contains("Starting: Intent", StringComparison.OrdinalIgnoreCase))
            {
                return new MuseTvLaunchResult(false, $"La TV « {deviceName} » n'a pas pu lancer {platform} : {output.Trim()}", deviceName, ipAddress, platform, url);
            }

            string label = string.IsNullOrWhiteSpace(title) ? platform : $"« {title.Trim()} » ({platform})";
            return new MuseTvLaunchResult(
                Ok: true,
                Message: $"{label} lancé sur « {deviceName} » !",
                DeviceName: deviceName,
                DeviceIp: ipAddress,
                Platform: platform,
                Url: url);
        }
        catch (Exception ex)
        {
            return new MuseTvLaunchResult(false, $"ADB indisponible sur « {deviceName} » ({ipAddress}) : {ex.Message}", deviceName, ipAddress, platform, url);
        }
    }

    /// <summary>Nom convivial -> package Android TV, ou le package lui-même s'il est déjà valide. Null si inconnu.</summary>
    internal static string? ResolveTvAppPackage(string? app)
    {
        if (string.IsNullOrWhiteSpace(app)) return null;
        string normalized = app.Trim().ToLowerInvariant().Replace(" ", "", StringComparison.Ordinal);
        return normalized switch
        {
            "moonlight" => "com.limelight",
            "steamlink" or "steam" or "steam-link" => "com.valvesoftware.steamlink",
            "youtube" => "com.google.android.youtube.tv",
            "netflix" => "com.netflix.ninja",
            "crunchyroll" => "com.crunchyroll.crunchyroid",
            _ => Regex.IsMatch(app.Trim(), @"^[A-Za-z][A-Za-z0-9_.]*$") ? app.Trim() : null,
        };
    }

    /// <summary>
    /// Lance une application installée sur la Google TV via ADB (`monkey` LAUNCHER),
    /// après vérification de sa présence (`pm list packages`). Réveil auto de la TV.
    /// </summary>
    public async Task<MuseTvLaunchResult> LaunchAppAsync(
        string deviceName,
        string ipAddress,
        string packageName,
        string? label = null,
        CancellationToken ct = default)
    {
        packageName = packageName?.Trim() ?? "";
        if (!Regex.IsMatch(packageName, @"^[A-Za-z][A-Za-z0-9_.]*$"))
        {
            return new MuseTvLaunchResult(false, $"Package invalide : « {packageName} ».", deviceName, ipAddress, label, packageName);
        }
        string display = string.IsNullOrWhiteSpace(label) ? packageName : label.Trim();
        try
        {
            string installed = await RunShellAsync(ipAddress, $"pm list packages {packageName}", ct).ConfigureAwait(false);
            if (!installed.Contains($"package:{packageName}", StringComparison.OrdinalIgnoreCase))
            {
                return new MuseTvLaunchResult(false,
                    $"Application {display} ({packageName}) non installée sur « {deviceName} ». Installe-la d'abord sur la TV.",
                    deviceName, ipAddress, display, packageName);
            }
            string cmd = $"input keyevent KEYCODE_WAKEUP; monkey -p {packageName} -c android.intent.category.LAUNCHER 1";
            string output = await RunShellAsync(ipAddress, cmd, ct).ConfigureAwait(false);
            bool launched = output.Contains("Events injected: 1", StringComparison.OrdinalIgnoreCase)
                || output.Contains("Starting: Intent", StringComparison.OrdinalIgnoreCase);
            if (!launched)
            {
                return new MuseTvLaunchResult(false, $"La TV « {deviceName} » n'a pas pu lancer {display} : {output.Trim()}", deviceName, ipAddress, display, packageName);
            }
            return new MuseTvLaunchResult(true, $"{display} lancé sur « {deviceName} » !", deviceName, ipAddress, display, packageName);
        }
        catch (Exception ex)
        {
            return new MuseTvLaunchResult(false, $"ADB indisponible sur « {deviceName} » ({ipAddress}) : {ex.Message}", deviceName, ipAddress, display, packageName);
        }
    }

    internal static MuseTvNowPlaying ParseNowPlaying(string deviceName, string ipAddress, string rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput))
        {
            return new MuseTvNowPlaying(true, deviceName, ipAddress);
        }

        string[] parts = rawOutput.Split("===MS===", 2, StringSplitOptions.None);
        string topPart = parts[0];
        string msPart = parts.Length > 1 ? parts[1] : "";

        string? foregroundPkg = null;
        Match topMatch = TopActivityPkgRegex.Match(topPart);
        if (topMatch.Success)
        {
            foregroundPkg = topMatch.Groups[1].Value;
        }

        // Parse chaque bloc package=... dans media_session et choisit la session PLAYING active (sinon la 1re active)
        string? curPkg = null;
        bool curActive = false;
        string? curState = null;
        string? curTitle = null;
        string? curChannel = null;

        MuseTvNowPlaying? bestPlaying = null;
        MuseTvNowPlaying? bestActive = null;

        void CommitBlock()
        {
            if (string.IsNullOrWhiteSpace(curPkg)) return;
            var candidate = new MuseTvNowPlaying(
                Reachable: true,
                DeviceName: deviceName,
                IpAddress: ipAddress,
                ForegroundPackage: foregroundPkg,
                MediaPackage: curPkg,
                PlaybackState: curState,
                Title: curTitle,
                ChannelOrArtist: curChannel);

            if (curActive && string.Equals(curState, "PLAYING", StringComparison.OrdinalIgnoreCase))
            {
                if (bestPlaying is null || string.Equals(curPkg, foregroundPkg, StringComparison.OrdinalIgnoreCase))
                {
                    bestPlaying = candidate;
                }
            }
            else if (curActive && bestActive is null)
            {
                bestActive = candidate;
            }
        }

        foreach (string rawLine in msPart.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith("package=", StringComparison.Ordinal))
            {
                CommitBlock();
                curPkg = line["package=".Length..].Trim();
                curActive = false;
                curState = null;
                curTitle = null;
                curChannel = null;
            }
            else if (line.StartsWith("active=", StringComparison.Ordinal))
            {
                curActive = line.Equals("active=true", StringComparison.OrdinalIgnoreCase);
            }
            else if (line.StartsWith("state=PlaybackState", StringComparison.Ordinal))
            {
                Match sm = PlaybackStateRegex.Match(line);
                if (sm.Success) curState = sm.Groups[1].Value;
            }
            else
            {
                int descIdx = line.IndexOf("description=", StringComparison.Ordinal);
                if (descIdx >= 0)
                {
                    string desc = line[(descIdx + "description=".Length)..].Trim();
                    ParseMediaDescription(desc, out curTitle, out curChannel);
                }
            }
        }
        CommitBlock();

        return bestPlaying ?? bestActive ?? new MuseTvNowPlaying(true, deviceName, ipAddress, ForegroundPackage: foregroundPkg);
    }

    internal static void ParseMediaDescription(string desc, out string? title, out string? channelOrArtist)
    {
        title = null;
        channelOrArtist = null;
        if (string.IsNullOrWhiteSpace(desc) || string.Equals(desc, "null", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Format Android MediaDescription.toString(): "<title>, <subtitle/channel>, <description>"
        // Le titre lui-même peut contenir une virgule (ex. "O Come, All Ye Faithful, Pentatonix, null")
        // -> on enlève le dernier segment (", null" ou description) puis l'avant-dernier = chaîne/artiste.
        string[] segs = desc.Split(", ");
        if (segs.Length >= 3)
        {
            string last = segs[^1].Trim();
            string secondLast = segs[^2].Trim();
            string first = string.Join(", ", segs.Take(segs.Length - 2)).Trim();
            title = CleanNullToken(first);
            channelOrArtist = CleanNullToken(secondLast) ?? CleanNullToken(last);
        }
        else if (segs.Length == 2)
        {
            title = CleanNullToken(segs[0]);
            channelOrArtist = CleanNullToken(segs[1]);
        }
        else
        {
            title = CleanNullToken(desc);
        }
    }

    private static string? CleanNullToken(string s)
    {
        string t = s.Trim();
        return t.Length == 0 || string.Equals(t, "null", StringComparison.OrdinalIgnoreCase) ? null : t;
    }

    public async Task<string> RunShellAsync(string ipAddress, string shellCommand, CancellationToken ct = default)
    {
        if (_shellOverride is not null)
        {
            return await _shellOverride(ipAddress, shellCommand, ct).ConfigureAwait(false);
        }

        (string privPem, string pubKey) = EnsureRsaKeys();
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privPem);

        using var tcp = new TcpClient();
        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectCts.CancelAfter(TimeSpan.FromSeconds(3));
            await tcp.ConnectAsync(ipAddress, DefaultAdbPort, connectCts.Token).ConfigureAwait(false);
        }

        using NetworkStream stream = tcp.GetStream();
        using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ioCts.CancelAfter(TimeSpan.FromSeconds(6));

        await SendPacketAsync(stream, A_CNXN, 0x01000001u, 256 * 1024, Encoding.ASCII.GetBytes("host::\0"), ioCts.Token).ConfigureAwait(false);

        bool sentSig = false;
        while (true)
        {
            var (cmd, arg0, _, data) = await ReadPacketAsync(stream, ioCts.Token).ConfigureAwait(false);
            if (cmd == A_CNXN)
            {
                break;
            }
            if (cmd == A_AUTH && arg0 == 1)
            {
                if (!sentSig)
                {
                    sentSig = true;
                    byte[] sig = rsa.SignHash(data, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1);
                    await SendPacketAsync(stream, A_AUTH, 2, 0, sig, ioCts.Token).ConfigureAwait(false);
                }
                else
                {
                    await SendPacketAsync(stream, A_AUTH, 3, 0, Encoding.ASCII.GetBytes(pubKey + "\0"), ioCts.Token).ConfigureAwait(false);
                    throw new IOException("Clé ADB non encore autorisée sur cette TV (valide la pop-up sur l'écran TV).");
                }
            }
            else
            {
                throw new IOException($"Réponse ADB inattendue (0x{cmd:X8}).");
            }
        }

        const uint localId = 1;
        await SendPacketAsync(stream, A_OPEN, localId, 0, Encoding.UTF8.GetBytes($"shell:{shellCommand}\0"), ioCts.Token).ConfigureAwait(false);

        var sb = new StringBuilder();
        while (true)
        {
            var (cmd, arg0, arg1, data) = await ReadPacketAsync(stream, ioCts.Token).ConfigureAwait(false);
            if (cmd == A_WRTE && arg1 == localId)
            {
                sb.Append(Encoding.UTF8.GetString(data));
                await SendPacketAsync(stream, A_OKAY, localId, arg0, Array.Empty<byte>(), ioCts.Token).ConfigureAwait(false);
            }
            else if (cmd == A_CLSE && arg1 == localId)
            {
                try
                {
                    await SendPacketAsync(stream, A_CLSE, localId, arg0, Array.Empty<byte>(), ioCts.Token).ConfigureAwait(false);
                }
                catch
                {
                }
                break;
            }
        }

        return sb.ToString();
    }

    private (string privPem, string pubKey) EnsureRsaKeys()
    {
        lock (_keyLock)
        {
            if (_cachedPrivatePem is not null && _cachedPublicKey is not null)
            {
                return (_cachedPrivatePem, _cachedPublicKey);
            }

            string localPriv = Path.Combine(_keyDirectory, "adbkey");
            string localPub = Path.Combine(_keyDirectory, "adbkey.pub");
            string userAndroid = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".android");
            string userPriv = Path.Combine(userAndroid, "adbkey");
            string userPub = Path.Combine(userAndroid, "adbkey.pub");

            if (File.Exists(localPriv) && File.Exists(localPub))
            {
                _cachedPrivatePem = File.ReadAllText(localPriv);
                _cachedPublicKey = File.ReadAllText(localPub).Trim();
                return (_cachedPrivatePem, _cachedPublicKey);
            }

            if (File.Exists(userPriv) && File.Exists(userPub))
            {
                _cachedPrivatePem = File.ReadAllText(userPriv);
                _cachedPublicKey = File.ReadAllText(userPub).Trim();
                return (_cachedPrivatePem, _cachedPublicKey);
            }

            Directory.CreateDirectory(_keyDirectory);
            using var rsa = RSA.Create(2048);
            string privPem = rsa.ExportPkcs8PrivateKeyPem();
            string pubKey = ExportAndroidAdbPublicKey(rsa.ExportParameters(false), "musetablet@windows");
            File.WriteAllText(localPriv, privPem);
            File.WriteAllText(localPub, pubKey + "\n");
            _cachedPrivatePem = privPem;
            _cachedPublicKey = pubKey;
            return (privPem, pubKey);
        }
    }

    internal static string ExportAndroidAdbPublicKey(RSAParameters pub, string label)
    {
        // Struct RSAPublicKey Android ADB : len(64), n0inv, n[64], rr[64], exponent (524 octets)
        const int wordCount = 64;
        BigInteger n = new BigInteger(pub.Modulus!, isUnsigned: true, isBigEndian: true);
        BigInteger e = new BigInteger(pub.Exponent!, isUnsigned: true, isBigEndian: true);
        BigInteger r32 = BigInteger.One << 32;
        BigInteger r = BigInteger.One << 2048;
        BigInteger rr = (r * r) % n;

        BigInteger n0 = n % r32;
        BigInteger n0inv = (r32 - ModInverse(n0, r32)) % r32;

        byte[] buf = new byte[524];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), wordCount);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)n0inv);

        BigInteger tmpN = n;
        for (int i = 0; i < wordCount; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8 + i * 4, 4), (uint)(tmpN & 0xFFFFFFFF));
            tmpN >>= 32;
        }

        BigInteger tmpRr = rr;
        for (int i = 0; i < wordCount; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8 + wordCount * 4 + i * 4, 4), (uint)(tmpRr & 0xFFFFFFFF));
            tmpRr >>= 32;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(520, 4), (uint)e);
        return Convert.ToBase64String(buf) + " " + label;
    }

    private static BigInteger ModInverse(BigInteger a, BigInteger m)
    {
        BigInteger m0 = m, x0 = 0, x1 = 1;
        while (a > 1)
        {
            BigInteger q = a / m;
            (m, a) = (a % m, m);
            (x0, x1) = (x1 - q * x0, x0);
        }
        return x1 < 0 ? x1 + m0 : x1;
    }

    private static uint Checksum(byte[] data)
    {
        uint sum = 0;
        foreach (byte b in data) sum += b;
        return sum;
    }

    private static async Task SendPacketAsync(Stream stream, uint cmd, uint arg0, uint arg1, byte[] data, CancellationToken ct)
    {
        byte[] hdr = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0, 4), cmd);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4, 4), arg0);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(8, 4), arg1);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(12, 4), (uint)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(16, 4), Checksum(data));
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(20, 4), cmd ^ 0xffffffffu);
        await stream.WriteAsync(hdr, ct).ConfigureAwait(false);
        if (data.Length > 0) await stream.WriteAsync(data, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<(uint cmd, uint arg0, uint arg1, byte[] data)> ReadPacketAsync(Stream stream, CancellationToken ct)
    {
        byte[] hdr = new byte[24];
        await ReadExactAsync(stream, hdr, ct).ConfigureAwait(false);
        uint cmd = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(0, 4));
        uint arg0 = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(4, 4));
        uint arg1 = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(8, 4));
        uint len = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(12, 4));
        if (len > 4 * 1024 * 1024) throw new IOException($"Paquet ADB trop grand ({len} octets).");
        byte[] data = len > 0 ? new byte[len] : Array.Empty<byte>();
        if (len > 0) await ReadExactAsync(stream, data, ct).ConfigureAwait(false);
        return (cmd, arg0, arg1, data);
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(read, buffer.Length - read), ct).ConfigureAwait(false);
            if (n <= 0) throw new EndOfStreamException("Connexion ADB fermée par la TV.");
            read += n;
        }
    }
}
