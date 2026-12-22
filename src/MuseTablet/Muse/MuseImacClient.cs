using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseTablet.Muse;

internal sealed record MuseImacResult(bool Ok, string Message);

/// <summary>
/// Configuration locale de l'iMac de la maison (fichier `imac.json` dans le
/// dossier d'état MuseTablet) : hôte SSH, utilisateur, port, et commandes
/// optionnelles pour lancer Roblox / la source Switch. La clé SSH vit dans
/// le même dossier (`imac_key`, sans passphrase) — sa clé publique doit être
/// ajoutée aux `authorized_keys` du compte iMac (une fois, à la main).
/// </summary>
internal sealed class MuseImacConfig
{
    [JsonPropertyName("host")] public string Host { get; set; } = "";
    [JsonPropertyName("user")] public string User { get; set; } = "";
    [JsonPropertyName("port")] public int Port { get; set; } = 22;
    [JsonPropertyName("platform")] public string? Platform { get; set; }
    [JsonPropertyName("robloxCommand")] public string? RobloxCommand { get; set; }
    [JsonPropertyName("switchCommand")] public string? SwitchCommand { get; set; }
    [JsonPropertyName("switchMode")] public string? SwitchMode { get; set; }
}

/// <summary>
/// Pilote l'iMac de la maison via OpenSSH (`ssh.exe` de Windows) : lance
/// Roblox (app native si installée, sinon navigateur) et vérifie/lance la
/// source de streaming Switch (Sunshine par défaut, ou Steam Big Picture
/// selon `switchMode` dans imac.json). Aucune commande arbitraire exposée
/// aux tools : seules les actions nommées ci-dessous existent.
/// </summary>
internal sealed class MuseImacClient
{
    private readonly string _stateDirectory;
    private readonly Func<string, CancellationToken, Task<string>>? _runOverride;

    public MuseImacClient(
        string? stateDirectory = null,
        Func<string, CancellationToken, Task<string>>? runOverride = null)
    {
        _stateDirectory = string.IsNullOrWhiteSpace(stateDirectory)
            ? MuseCredentialStore.DefaultStateDirectory
            : stateDirectory.Trim();
        _runOverride = runOverride;
    }

    public string ConfigPath => Path.Combine(_stateDirectory, "imac.json");
    public string KeyPath => Path.Combine(_stateDirectory, "imac_key");

    public MuseImacConfig LoadConfig()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                return JsonSerializer.Deserialize<MuseImacConfig>(File.ReadAllText(ConfigPath)) ?? new MuseImacConfig();
            }
        }
        catch
        {
        }
        return new MuseImacConfig();
    }

    private string SetupHint =>
        $"Crée {ConfigPath} avec {{\"host\":\"<IP ou nom de l'iMac>\",\"user\":\"<compte>\",\"port\":22,\"platform\":\"windows\"}} " +
        $"et ajoute la clé publique de {KeyPath} aux authorized_keys du compte iMac (Remote Login / OpenSSH Server activé).";

    private static bool IsWindows(MuseImacConfig cfg) =>
        string.Equals((cfg.Platform ?? "").Trim(), "windows", StringComparison.OrdinalIgnoreCase);

    /// <summary>Encapsule un script PowerShell pour le shell distant Windows (cmd) sans problèmes de quoting.</summary>
    private static string WindowsPowerShellCommand(string script) =>
        $"powershell -NoProfile -EncodedCommand {Convert.ToBase64String(Encoding.Unicode.GetBytes(script))}";

    public async Task<MuseImacResult> EnsureRobloxAsync(CancellationToken ct = default)
    {
        MuseImacConfig cfg = LoadConfig();
        const string checkInstalled = "ls -d /Applications/RobloxPlayer.app /Applications/Roblox.app 2>/dev/null | head -1";
        string command = !string.IsNullOrWhiteSpace(cfg.RobloxCommand)
            ? cfg.RobloxCommand
            : IsWindows(cfg)
                ? WindowsPowerShellCommand("""
                    if (Get-Process RobloxPlayerLauncher, RobloxPlayer -ErrorAction SilentlyContinue) { 'RUNNING'; exit }
                    $launcher = Get-ChildItem "$env:LOCALAPPDATA\Roblox\Versions" -Recurse -Filter 'RobloxPlayerLauncher.exe' -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
                    if (-not $launcher) { $launcher = Get-ChildItem "$env:LOCALAPPDATA\Roblox\Versions" -Recurse -Filter 'RobloxPlayerBeta.exe' -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName }
                    if (-not $launcher) { $launcher = Get-ChildItem 'C:\Program Files (x86)\Roblox\Versions' -Recurse -Filter 'RobloxPlayerLauncher.exe' -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName }
                    if ($launcher) { Start-Process $launcher; 'LAUNCHED_APP' } else { Start-Process 'https://www.roblox.com/home'; 'LAUNCHED_WEB' }
                    """)
                : "if pgrep -f 'RobloxPlayer|Roblox' >/dev/null 2>&1; then echo RUNNING; elif [ -d /Applications/RobloxPlayer.app ]; then open -a RobloxPlayer; echo LAUNCHED_APP; elif [ -d /Applications/Roblox.app ]; then open -a Roblox; echo LAUNCHED_APP; else open https://www.roblox.com/home; echo LAUNCHED_WEB; fi";
        try
        {
            string output = await RunRemoteAsync(command, ct).ConfigureAwait(false);
            if (output.Contains("RUNNING", StringComparison.Ordinal))
            {
                return new MuseImacResult(true, "Roblox tourne déjà sur l'iMac.");
            }
            if (output.Contains("LAUNCHED_APP", StringComparison.Ordinal))
            {
                return new MuseImacResult(true, "Roblox lancé sur l'iMac (app native).");
            }
            if (output.Contains("LAUNCHED_WEB", StringComparison.Ordinal))
            {
                return new MuseImacResult(true, "Roblox ouvert dans le navigateur sur l'iMac (app native absente).");
            }
            _ = checkInstalled;
            return new MuseImacResult(false, $"Roblox : réponse inattendue de l'iMac : {output.Trim()}");
        }
        catch (Exception ex)
        {
            return new MuseImacResult(false, $"iMac injoignable pour Roblox : {ex.Message} {SetupHint}");
        }
    }

    public async Task<MuseImacResult> EnsureSwitchSourceAsync(CancellationToken ct = default)
    {
        MuseImacConfig cfg = LoadConfig();
        string mode = (cfg.SwitchMode ?? "sunshine").Trim().ToLowerInvariant();
        string command = !string.IsNullOrWhiteSpace(cfg.SwitchCommand)
            ? cfg.SwitchCommand
            : IsWindows(cfg)
                ? WindowsPowerShellCommand(mode == "steam"
                    ? """
                        if (Get-Process steam -ErrorAction SilentlyContinue) { 'RUNNING'; exit }
                        if (Test-Path 'C:\Program Files (x86)\Steam\steam.exe') { Start-Process 'C:\Program Files (x86)\Steam\steam.exe' -ArgumentList '-bigpicture'; 'LAUNCHED_STEAM' } else { 'NOT_INSTALLED' }
                        """
                    : """
                        if (Get-Process sunshine -ErrorAction SilentlyContinue) { 'RUNNING'; exit }
                        if (Test-Path 'C:\Program Files\Sunshine\Sunshine.exe') { Start-Service SunshineService -ErrorAction SilentlyContinue; Start-Process 'C:\Program Files\Sunshine\Sunshine.exe'; 'LAUNCHED_SUNSHINE' } else { 'NOT_INSTALLED' }
                        """)
                : mode == "steam"
                    ? "if pgrep -f 'Steam' >/dev/null 2>&1; then echo RUNNING; else open -a Steam --args -bigpicture; echo LAUNCHED_STEAM; fi"
                    : "if pgrep -x Sunshine >/dev/null 2>&1 || pgrep -f Sunshine >/dev/null 2>&1; then echo RUNNING; elif [ -d /Applications/Sunshine.app ]; then open -a Sunshine; echo LAUNCHED_SUNSHINE; else echo NOT_INSTALLED; fi";
        try
        {
            string output = await RunRemoteAsync(command, ct).ConfigureAwait(false);
            if (output.Contains("RUNNING", StringComparison.Ordinal))
            {
                return new MuseImacResult(true, mode == "steam" ? "Steam tourne déjà sur l'iMac." : "Sunshine tourne déjà sur l'iMac.");
            }
            if (output.Contains("LAUNCHED_SUNSHINE", StringComparison.Ordinal))
            {
                return new MuseImacResult(true, "Sunshine lancé sur l'iMac (hôte Moonlight).");
            }
            if (output.Contains("LAUNCHED_STEAM", StringComparison.Ordinal))
            {
                return new MuseImacResult(true, "Steam lancé en Big Picture sur l'iMac.");
            }
            if (output.Contains("NOT_INSTALLED", StringComparison.Ordinal))
            {
                return new MuseImacResult(false, mode == "steam"
                    ? "Steam n'est pas installé sur l'iMac."
                    : "Sunshine n'est pas installé sur l'iMac (installe-le, ou mets \"switchMode\":\"steam\" dans imac.json).");
            }
            return new MuseImacResult(false, $"Source Switch : réponse inattendue de l'iMac : {output.Trim()}");
        }
        catch (Exception ex)
        {
            return new MuseImacResult(false, $"iMac injoignable pour la source Switch : {ex.Message} {SetupHint}");
        }
    }

    /// <summary>Exécute une commande distante prédéfinie (jamais fournie par l'appelant du tool).</summary>
    public async Task<string> RunRemoteAsync(string remoteCommand, CancellationToken ct = default)
    {
        if (_runOverride is not null)
        {
            return await _runOverride(remoteCommand, ct).ConfigureAwait(false);
        }
        MuseImacConfig cfg = LoadConfig();
        if (string.IsNullOrWhiteSpace(cfg.Host) || string.IsNullOrWhiteSpace(cfg.User))
        {
            throw new InvalidOperationException($"iMac non configuré. {SetupHint}");
        }
        if (!File.Exists(KeyPath))
        {
            throw new InvalidOperationException($"Clé SSH absente ({KeyPath}). {SetupHint}");
        }
        string sshExe = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", "ssh.exe");
        if (!File.Exists(sshExe)) sshExe = "ssh.exe";

        var psi = new ProcessStartInfo(sshExe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(KeyPath);
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add((cfg.Port is > 0 and <= 65535 ? cfg.Port : 22).ToString(System.Globalization.CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("BatchMode=yes");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("ConnectTimeout=8");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add("StrictHostKeyChecking=accept-new");
        psi.ArgumentList.Add($"{cfg.User.Trim()}@{cfg.Host.Trim()}");
        psi.ArgumentList.Add(remoteCommand);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Impossible de lancer ssh.exe.");
        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("Délai SSH iMac dépassé (30 s).");
        }
        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"SSH iMac exit {proc.ExitCode} : {CapForError(stderr)} {CapForError(stdout)}".Trim());
        }
        return stdout;
    }

    private static string CapForError(string s)
    {
        s = s.Trim();
        return s.Length <= 300 ? s : s[..300] + "…";
    }
}
