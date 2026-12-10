<#
.SYNOPSIS
    Appairage BLE unique de MuseTablet via WSL2 + usbipd-win (SDK officiel facebookincubator/muse-gadget-sdk).

.DESCRIPTION
    Windows (WinRT GATT) ne permet pas d'annoncer un LocalName BLE "MuseGadgetXXXXXX" avec ManufacturerData 0xFFFF.
    Ce script passe temporairement votre dongle Bluetooth USB dans WSL2 (Ubuntu-24.04), lance l'appairage officiel
    `musegadget pair` avec l'application mobile Meta Muse, puis copie `identity.json`, `pairing.json` et `sdk_token`
    dans `%LOCALAPPDATA%\MuseTablet\` et rend IMMEDIATEMENT le dongle Bluetooth a Windows dans un bloc `finally`.

    Une fois ces deux fichiers recuperes, ni WSL2 ni le Bluetooth ne sont plus necessaires : MuseTablet fonctionne
    100% en natif Windows (et peut etre copie sur la Dell Venue 8 Pro win-x86).

.PARAMETER SdkToken
    Jeton SDK `mgst_...` genere sur https://gadgets.muse.ai/settings/sdk-tokens.
    Optionnel si un fichier `MUSE_GADGET_TOKEN` existe dans ce dossier (ou via la variable d'environnement MUSE_GADGET_TOKEN).

.PARAMETER TokenFile
    Chemin vers un fichier contenant le jeton SDK (par defaut : .\MUSE_GADGET_TOKEN).

.PARAMETER Distro
    Distribution WSL2 utilisee pour l'appairage (par defaut : Ubuntu-24.04).

.PARAMETER BusId
    BUSID usbipd du dongle Bluetooth (ex: "2-1"). Laisse vide pour auto-detecter un adaptateur Bluetooth.

.PARAMETER OutputDir
    Dossier Windows ou copier identity.json / pairing.json (par defaut : %LOCALAPPDATA%\MuseTablet).

.PARAMETER SkipAttach
    Ne manipule pas usbipd (utile si le dongle est deja attache a WSL2 ou deja configure).

.EXAMPLE
    .\Appairer-MuseWsl.cmd

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Appairer-MuseWsl.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Appairer-MuseWsl.ps1 -SdkToken "mgst_VOTRE_TOKEN" -BusId "1-12"
#>
[CmdletBinding()]
param(
    [string]$SdkToken = "",

    [string]$TokenFile = "",

    [string]$Distro = "Ubuntu-24.04",

    [string]$BusId = "",

    [string]$OutputDir = (Join-Path $env:LOCALAPPDATA "MuseTablet"),

    [switch]$SkipAttach
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function Write-Step([string]$Message) {
    Write-Host ""
    Write-Host "==> $Message" -ForegroundColor Cyan
}

function Test-IsAdmin {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Resolve-UsbipdExe {
    $cmd = Get-Command usbipd -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $fallback = Join-Path $env:ProgramFiles "usbipd-win\usbipd.exe"
    if (Test-Path $fallback) { return $fallback }
    return $null
}

function Invoke-NativeCaptured([string]$Exe, [string[]]$Arguments) {
    # En PowerShell 5.1 avec $ErrorActionPreference = "Stop", toute ecriture sur stderr
    # d'un exe natif (comme `usbipd: info: ...`) leve une NativeCommandError avec 2>&1 ou 2>$null.
    $prev = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $raw = & $Exe @Arguments 2>&1
        $code = $LASTEXITCODE
        $lines = @($raw | ForEach-Object { $_.ToString() })
        return [pscustomobject]@{
            ExitCode = $code
            Lines    = $lines
            Text     = ($lines -join "`n")
        }
    }
    finally {
        $ErrorActionPreference = $prev
    }
}

function Find-BluetoothBusId([string]$UsbipdExe) {
    $res = Invoke-NativeCaptured -Exe $UsbipdExe -Arguments @("list")
    if ($res.ExitCode -ne 0) {
        throw "Impossible d'executer 'usbipd list' : $($res.Text)"
    }

    foreach ($line in $res.Lines) {
        if ($line -match '^\s*(\d+-\d+)\s+([0-9a-fA-F]{4}:[0-9a-fA-F]{4})\s+(.+?)\s{2,}(.+)$') {
            $id = $Matches[1]
            $vidPid = $Matches[2]
            $desc = $Matches[3]
            $state = $Matches[4]
            if ($desc -match 'Bluetooth|TP-Link.*BT|Cambridge Silicon Radio|Realtek.*BT|Intel.*Wireless Bluetooth' -or
                $vidPid -ieq '2357:0604') {
                return [pscustomobject]@{
                    BusId       = $id
                    VidPid      = $vidPid
                    Description = $desc.Trim()
                    State       = $state.Trim()
                }
            }
        }
    }
    return $null
}

function Resolve-SdkToken([string]$ExplicitToken, [string]$ExplicitTokenFile) {
    $raw = $ExplicitToken
    $source = "parametre -SdkToken"

    if ([string]::IsNullOrWhiteSpace($raw)) {
        $candidates = @()
        if (-not [string]::IsNullOrWhiteSpace($ExplicitTokenFile)) {
            $candidates += $ExplicitTokenFile
        }
        else {
            $candidates += (Join-Path $PSScriptRoot "MUSE_GADGET_TOKEN")
            $candidates += (Join-Path (Get-Location).Path "MUSE_GADGET_TOKEN")
        }

        foreach ($path in ($candidates | Select-Object -Unique)) {
            if (Test-Path -LiteralPath $path) {
                $content = [System.IO.File]::ReadAllText($path, [System.Text.Encoding]::UTF8)
                $firstLine = ($content -split "`r?`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne "" -and -not $_.StartsWith("#") } | Select-Object -First 1)
                if (-not [string]::IsNullOrWhiteSpace($firstLine)) {
                    $raw = $firstLine
                    $source = "fichier $path"
                    break
                }
            }
        }
    }

    if ([string]::IsNullOrWhiteSpace($raw) -and -not [string]::IsNullOrWhiteSpace($env:MUSE_GADGET_TOKEN)) {
        $raw = $env:MUSE_GADGET_TOKEN
        $source = "variable d'environnement MUSE_GADGET_TOKEN"
    }
    elseif ([string]::IsNullOrWhiteSpace($raw) -and -not [string]::IsNullOrWhiteSpace($env:MUSE_SDK_TOKEN)) {
        $raw = $env:MUSE_SDK_TOKEN
        $source = "variable d'environnement MUSE_SDK_TOKEN"
    }

    if ([string]::IsNullOrWhiteSpace($raw)) {
        throw "Aucun token SDK trouve. Passez -SdkToken `"mgst_...`" ou placez votre token dans le fichier MUSE_GADGET_TOKEN a la racine du depot."
    }

    $cleaned = $raw.Trim().Trim([char]0xFEFF)
    if ($cleaned -match '^(?:export\s+)?(?:MUSE_GADGET_TOKEN|MUSE_SDK_TOKEN)\s*=\s*(.+)$') {
        $cleaned = $Matches[1].Trim()
    }
    $cleaned = $cleaned.Trim('"', "'")

    Write-Host "Token SDK charge depuis : $source" -ForegroundColor Green
    return $cleaned
}

$SdkToken = Resolve-SdkToken -ExplicitToken $SdkToken -ExplicitTokenFile $TokenFile

if (-not $SdkToken.StartsWith("mgst_")) {
    Write-Warning "Le token ne commence pas par 'mgst_'. Verifiez qu'il vient bien de https://gadgets.muse.ai/settings/sdk-tokens."
}

function Invoke-WslBashScript([string]$TargetDistro, [string]$ScriptText, [string]$ErrorLabel = "Execution WSL2") {
    $unix = $ScriptText -replace "`r`n", "`n"
    $tempWin = Join-Path ([System.IO.Path]::GetTempPath()) ("muse-pair-" + [Guid]::NewGuid().ToString("N") + ".sh")
    try {
        [System.IO.File]::WriteAllText($tempWin, $unix, [System.Text.UTF8Encoding]::new($false))
        $pathRes = Invoke-NativeCaptured -Exe "wsl.exe" -Arguments @("-d", $TargetDistro, "--", "wslpath", "-u", ($tempWin -replace '\\', '/'))
        $tempWsl = $pathRes.Text.Trim()
        if ($pathRes.ExitCode -ne 0 -or [string]::IsNullOrWhiteSpace($tempWsl)) {
            throw "Impossible de convertir le chemin temporaire '$tempWin' pour WSL."
        }
        $prev = $ErrorActionPreference
        $ErrorActionPreference = "Continue"
        try {
            & wsl.exe -d $TargetDistro -- bash $tempWsl | Out-Host
            $exitCode = $LASTEXITCODE
        }
        finally {
            $ErrorActionPreference = $prev
        }
        if ($exitCode -ne 0) {
            throw "$ErrorLabel a echoue (code $exitCode)."
        }
    }
    finally {
        Remove-Item -LiteralPath $tempWin -Force -ErrorAction SilentlyContinue
    }
}

# 1. Verifier WSL2
Write-Step "Verification de WSL2 ($Distro)"
$wslListRes = Invoke-NativeCaptured -Exe "wsl.exe" -Arguments @("-l", "-q")
if ($wslListRes.ExitCode -ne 0) {
    throw "WSL2 introuvable ou non fonctionnel."
}
$installedDistros = $wslListRes.Lines | ForEach-Object { ($_ -replace "`0", "").Trim() } | Where-Object { $_ -ne "" }
if ($installedDistros -notcontains $Distro) {
    throw "Distribution WSL '$Distro' introuvable. Distributions disponibles : $($installedDistros -join ', ')"
}
Write-Host "WSL2 OK : $Distro detectee." -ForegroundColor Green

# 2. Preparer l'environnement WSL2 AVANT de deconnecter le dongle Bluetooth de Windows
Write-Step "Preparation de l'environnement musegadget dans WSL2 (avant de toucher au Bluetooth)"
$prepScript = @'
set -euo pipefail
export DEBIAN_FRONTEND=noninteractive

if ! command -v bluetoothd >/dev/null 2>&1 || ! command -v hciconfig >/dev/null 2>&1 || ! python3 -c "import dbus, gi" >/dev/null 2>&1; then
    echo "[WSL] Installation de bluez et dependances Python (mot de passe sudo Ubuntu si demande)..."
    sudo apt-get update -qq
    sudo apt-get install -y -qq bluez python3 python3-pip python3-venv python3-dbus python3-gi git curl rfkill
fi

# Firmwares Realtek Bluetooth (requis pour TP-Link UB500 / RTL8761BU dans WSL2 qui n'inclut pas linux-firmware)
if [ ! -f /lib/firmware/rtl_bt/rtl8761bu_fw.bin ] || [ ! -f /lib/firmware/rtl_bt/rtl8761bu_config.bin ]; then
    echo "[WSL] Telechargement des firmwares Realtek RTL8761BU (/lib/firmware/rtl_bt/)..."
    sudo mkdir -p /lib/firmware/rtl_bt
    FW_BASE="https://git.kernel.org/pub/scm/linux/kernel/git/firmware/linux-firmware.git/plain/rtl_bt"
    for f in rtl8761bu_fw.bin rtl8761bu_config.bin rtl8761b_fw.bin rtl8761b_config.bin; do
        sudo curl -fsSL "$FW_BASE/$f" -o "/lib/firmware/rtl_bt/$f"
    done
    echo "[WSL] Firmwares rtl_bt installes."
fi

# Exposer les firmwares dans /mnt/wsl/firmware (mount namespace racine WSL2 visible par kworker)
mkdir -p /mnt/wsl/firmware/rtl_bt
cp -f /lib/firmware/rtl_bt/* /mnt/wsl/firmware/rtl_bt/ 2>/dev/null || true
if [ "$(cat /sys/module/firmware_class/parameters/path 2>/dev/null || true)" != "/mnt/wsl/firmware" ]; then
    printf '%s' "/mnt/wsl/firmware" | sudo tee /sys/module/firmware_class/parameters/path >/dev/null
    echo "[WSL] firmware_class.path configure sur /mnt/wsl/firmware."
fi

MUSE_DIR="$HOME/.local/share/muse-gadget-sdk"
VENV_DIR="$HOME/.local/share/musegadget-venv"
if [ ! -d "$MUSE_DIR/.git" ]; then
    echo "[WSL] Clonage de facebookincubator/muse-gadget-sdk..."
    git clone --depth 1 https://github.com/facebookincubator/muse-gadget-sdk.git "$MUSE_DIR"
fi

if [ ! -x "$VENV_DIR/bin/musegadget" ]; then
    echo "[WSL] Creation du venv Python (--system-site-packages pour dbus/gi)..."
    python3 -m venv --system-site-packages "$VENV_DIR"
    "$VENV_DIR/bin/pip" install --quiet --upgrade pip
    "$VENV_DIR/bin/pip" install --quiet -e "$MUSE_DIR/linux"
fi

echo "[WSL] Environnement musegadget pret."
'@
Invoke-WslBashScript -TargetDistro $Distro -ScriptText $prepScript -ErrorLabel "Preparation de l'environnement WSL2"

# 3. Verifier usbipd-win et attacher le dongle Bluetooth
$attachedByScript = $false
$forceBoundByScript = $false
$resolvedBusId = $BusId
$usbipdExe = Resolve-UsbipdExe

if (-not $SkipAttach) {
    Write-Step "Verification de usbipd-win et du dongle Bluetooth"
    if (-not $usbipdExe) {
        Write-Host "usbipd-win n'est pas encore installe sur ce PC." -ForegroundColor Yellow
        Write-Host "Installez-le une seule fois dans un terminal Administrateur puis relancez ce script :" -ForegroundColor Yellow
        Write-Host "    winget install --exact dorssel.usbipd-win" -ForegroundColor White
        exit 1
    }

    if ([string]::IsNullOrWhiteSpace($resolvedBusId)) {
        $bt = Find-BluetoothBusId -UsbipdExe $usbipdExe
        if (-not $bt) {
            Write-Host "Aucun adaptateur Bluetooth USB auto-detecte. Sortie de 'usbipd list' :" -ForegroundColor Yellow
            & $usbipdExe list
            throw "Relancez avec -BusId <BUSID> apres avoir identifie votre dongle Bluetooth."
        }
        $resolvedBusId = $bt.BusId
        Write-Host "Dongle detecte : BUSID=$($bt.BusId) ($($bt.VidPid) - $($bt.Description), etat=$($bt.State))" -ForegroundColor Green
    }

    Write-Host ""
    Write-Host "ATTENTION : Pendant les ~30-60 secondes de l'appairage, ce dongle Bluetooth USB va etre" -ForegroundColor Yellow
    Write-Host "temporairement deconnecte de Windows (ex: souris/clavier Bluetooth connectes dessus)." -ForegroundColor Yellow
    Write-Host "Le script le rendra automatiquement a Windows a la fin (meme en cas d'erreur ou Ctrl+C)." -ForegroundColor Yellow
    Write-Host ""
    $confirm = Read-Host "Continuer et attacher le BUSID $resolvedBusId a WSL2 ? (O/n)"
    if ($confirm -match '^[nN]') {
        Write-Host "Annule." -ForegroundColor Yellow
        exit 0
    }
}

try {
    if (-not $SkipAttach) {
        # Demarrer WSL avant attach
        Invoke-NativeCaptured -Exe "wsl.exe" -Arguments @("-d", $Distro, "--", "true") | Out-Null

        if (-not (Test-IsAdmin)) {
            Write-Host "Astuce : 'usbipd bind --force' necessite un terminal Administrateur." -ForegroundColor DarkYellow
        }

        Invoke-NativeCaptured -Exe $usbipdExe -Arguments @("bind", "--busid", $resolvedBusId) | Out-Null
        $attachRes = Invoke-NativeCaptured -Exe $usbipdExe -Arguments @("attach", "--wsl", "--busid", $resolvedBusId)
        if ($attachRes.ExitCode -ne 0) {
            if ($attachRes.Text -match 'Device busy|used by Windows|--force') {
                Write-Host ""
                Write-Host "Windows utilise activement le dongle Bluetooth (ex: casque/souris/telephone connecte)." -ForegroundColor Yellow
                Write-Host "Coupez temporairement le Bluetooth dans Windows (Win+A -> clic sur Bluetooth) puis appuyez sur Entree..." -ForegroundColor Cyan
                Read-Host "Appuyez sur Entree une fois le Bluetooth coupe dans Windows (ou Ctrl+C pour annuler)" | Out-Null
                Start-Sleep -Seconds 1
                $attachRes2 = Invoke-NativeCaptured -Exe $usbipdExe -Arguments @("attach", "--wsl", "--busid", $resolvedBusId)
                if ($attachRes2.ExitCode -ne 0) {
                    Write-Host $attachRes2.Text
                    throw "Echec de 'usbipd attach --wsl --busid $resolvedBusId'. Essayez de debrancher/rebrancher le dongle TP-Link puis relancez."
                }
            }
            else {
                Write-Host $attachRes.Text
                throw "Echec de 'usbipd attach --wsl --busid $resolvedBusId'. Lancez PowerShell en Administrateur si 'bind' n'a pas encore ete fait."
            }
        }
        $attachedByScript = $true
        Write-Host "Dongle Bluetooth attache a WSL2 ($Distro)." -ForegroundColor Green
    }

    # 4. Lancer l'appairage BLE dans WSL2
    Write-Step "Lancement de l'appairage BLE dans WSL2"
    Write-Host "Sur votre telephone dans l'app Meta Muse :" -ForegroundColor Cyan
    Write-Host "  1. Settings -> Devices -> Developer mode -> activer 'Allow community devices'" -ForegroundColor White
    Write-Host "  2. Appuyer sur 'Add Device' et selectionner 'MuseGadgetXXXXXX'" -ForegroundColor White
    Write-Host "  3. Valider l'appairage : des que WSL affiche le succes, le script copie vos identifiants." -ForegroundColor White
    Write-Host ""

    $pairScript = @'
set -euo pipefail

# Charger les modules noyau Bluetooth avant de demarrer bluetoothd
sudo modprobe bluetooth 2>/dev/null || true
sudo modprobe btusb 2>/dev/null || true

# Attendre l'apparition du controleur hci0 apres attachement USB/IP
for i in $(seq 1 10); do
    if hciconfig 2>/dev/null | grep -q "hci"; then
        break
    fi
    sleep 0.5
done

sudo rfkill unblock bluetooth 2>/dev/null || true

# Verifier presence d'un controleur HCI et l'activer AVANT bluetoothd
echo "[WSL] Controleurs Bluetooth detectes :"
hciconfig -a || true
if ! hciconfig 2>/dev/null | grep -q "hci"; then
    echo "[WSL] ERREUR : aucun controleur hci0 detecte."
    sudo dmesg | grep -iE "usb|btusb|bluetooth|rtl|firmware" | tail -n 20 || true
    exit 2
fi

if ! sudo hciconfig hci0 up; then
    echo "[WSL] ERREUR : impossible d'initialiser hci0. Journal noyau (dmesg) :"
    sudo dmesg | grep -iE "btusb|bluetooth|rtl|firmware|hci0" | tail -n 25 || true
    exit 2
fi

# Demarrer / redemarrer dbus & bluetoothd dans WSL2 apres activation de hci0
if command -v systemctl >/dev/null 2>&1 && systemctl is-system-running >/dev/null 2>&1; then
    sudo systemctl restart bluetooth || sudo systemctl start bluetooth || true
else
    sudo service dbus start || true
    if ! pgrep -x bluetoothd >/dev/null 2>&1; then
        sudo /usr/lib/bluetooth/bluetoothd --experimental >/tmp/bluetoothd.log 2>&1 &
        sleep 2
    fi
fi

# Attendre que BlueZ expose le controleur sur D-Bus
for i in $(seq 1 10); do
    if bluetoothctl list 2>/dev/null | grep -q "Controller"; then
        break
    fi
    sleep 0.5
done
echo "[WSL] Etat final hci0 / BlueZ :"
hciconfig hci0 || true
bluetoothctl list || true
sudo bluetoothctl power on >/dev/null 2>&1 || true

VENV_DIR="$HOME/.local/share/musegadget-venv"
STATE_DIR="$HOME/.local/share/musegadget-state"
mkdir -p "$STATE_DIR"
printf '%s' "$MUSE_SDK_TOKEN" > "$STATE_DIR/sdk_token"
chmod 600 "$STATE_DIR/sdk_token"

echo "[WSL] Lancement de 'musegadget pair' (Ctrl+C pour annuler)..."
sudo env "PATH=$VENV_DIR/bin:$PATH" \
    MUSEGADGET_STATE_DIR="$STATE_DIR" \
    MUSEGADGET_SDK_TOKEN="$MUSE_SDK_TOKEN" \
    "$VENV_DIR/bin/musegadget" pair

# Harmoniser les permissions pour export Windows
for candidate in "$STATE_DIR" "/var/lib/musegadget"; do
    if [ -f "$candidate/pairing.json" ]; then
        sudo chmod 644 "$candidate/identity.json" "$candidate/pairing.json" 2>/dev/null || true
        echo "EXPORT_DIR=$candidate"
        exit 0
    fi
done

echo "[WSL] ERREUR : pairing.json introuvable apres l'appairage."
exit 3
'@

    # Passer le token via env WSL (jamais affiche dans la ligne de commande Windows ni dans les logs)
    $env:MUSE_SDK_TOKEN = $SdkToken
    $env:WSLENV = if ([string]::IsNullOrEmpty($env:WSLENV)) { "MUSE_SDK_TOKEN/u" } else { "$($env:WSLENV):MUSE_SDK_TOKEN/u" }

    Invoke-WslBashScript -TargetDistro $Distro -ScriptText $pairScript -ErrorLabel "L'appairage dans WSL2"

    # 5. Copier identity.json et pairing.json vers Windows
    Write-Step "Copie des identifiants vers $OutputDir"
    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

    $outPathRes = Invoke-NativeCaptured -Exe "wsl.exe" -Arguments @("-d", $Distro, "--", "wslpath", "-u", ($OutputDir -replace '\\', '/'))
    $wslOutDir = $outPathRes.Text.Trim()
    if ($outPathRes.ExitCode -ne 0 -or [string]::IsNullOrWhiteSpace($wslOutDir)) {
        throw "Impossible de convertir le dossier de sortie '$OutputDir' pour WSL."
    }
    $copyCmd = @"
set -e
SRC=""
if [ -f "`$HOME/.local/share/musegadget-state/pairing.json" ]; then
    SRC="`$HOME/.local/share/musegadget-state"
elif [ -f "/var/lib/musegadget/pairing.json" ]; then
    SRC="/var/lib/musegadget"
else
    echo "pairing.json introuvable dans WSL2" >&2
    exit 1
fi
cp "`$SRC/identity.json" "$wslOutDir/identity.json"
cp "`$SRC/pairing.json" "$wslOutDir/pairing.json"
"@ -replace "`r`n", "`n"
    Invoke-WslBashScript -TargetDistro $Distro -ScriptText $copyCmd -ErrorLabel "Copie de identity.json / pairing.json vers $OutputDir"

    # Sauvegarder aussi le sdk_token cote Windows
    [System.IO.File]::WriteAllText((Join-Path $OutputDir "sdk_token"), $SdkToken.Trim(), [System.Text.UTF8Encoding]::new($false))

    Write-Host ""
    Write-Host "Appairage reussi !" -ForegroundColor Green
    Write-Host "Fichiers copies dans : $OutputDir" -ForegroundColor Green
    Get-ChildItem -Path $OutputDir -Filter "*.json" | ForEach-Object {
        Write-Host "  - $($_.FullName) ($($_.Length) octets)"
    }
    Write-Host ""
    Write-Host "Etapes suivantes :" -ForegroundColor Cyan
    Write-Host "  1. Tester sur ce PC : dotnet run --project src\MuseTablet\MuseTablet.csproj -- --size 1280x800" -ForegroundColor White
    Write-Host "  2. Deployer sur la Dell Venue 8 Pro (win-x86) :" -ForegroundColor White
    Write-Host "       dotnet publish src\MuseTablet\MuseTablet.csproj -c Release -r win-x86 --self-contained -o .\publish-musetablet" -ForegroundColor White
    Write-Host "     Copiez MuseTablet.exe + le dossier '$OutputDir' vers '%LOCALAPPDATA%\MuseTablet\' sur la tablette." -ForegroundColor White
}
finally {
    Remove-Item Env:MUSE_SDK_TOKEN -ErrorAction SilentlyContinue
    if ($usbipdExe -and -not [string]::IsNullOrWhiteSpace($resolvedBusId)) {
        if ($attachedByScript) {
            Write-Step "Restitution du dongle Bluetooth ($resolvedBusId) a Windows"
            Invoke-NativeCaptured -Exe $usbipdExe -Arguments @("detach", "--busid", $resolvedBusId) | Out-Null
        }
        if ($forceBoundByScript) {
            Invoke-NativeCaptured -Exe $usbipdExe -Arguments @("unbind", "--busid", $resolvedBusId) | Out-Null
        }
        if ($attachedByScript -or $forceBoundByScript) {
            Write-Host "Dongle Bluetooth rendu a Windows." -ForegroundColor Green
        }
    }
}
