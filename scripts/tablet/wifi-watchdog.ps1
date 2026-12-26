$ErrorActionPreference = 'SilentlyContinue'
$logDir = 'C:\Users\mathi\AppData\Local\MuseTablet'
$logPath = Join-Path $logDir 'wifi-watchdog.log'
$gateway = '192.168.0.1'

function Write-WdLog([string]$msg) {
    if (-not (Test-Path $logDir)) { New-Item -ItemType Directory -Force -Path $logDir | Out-Null }
    $line = "{0:yyyy-MM-dd HH:mm:ss} {1}" -f (Get-Date), $msg
    Add-Content -Path $logPath -Value $line -Encoding UTF8
    if ((Test-Path $logPath) -and ((Get-Item $logPath).Length -gt 32768)) {
        $tail = Get-Content $logPath -Tail 120
        Set-Content -Path $logPath -Value $tail -Encoding UTF8
    }
}

for ($i = 0; $i -lt 3; $i++) {
    & ping.exe -n 1 -w 1500 $gateway | Out-Null
    if ($LASTEXITCODE -eq 0) { exit 0 }
    if ($i -lt 2) { Start-Sleep -Seconds 2 }
}

Write-WdLog "Gateway $gateway unreachable (3/3) -> Restart-NetAdapter 'Wi-Fi'"
Restart-NetAdapter -Name 'Wi-Fi' -Confirm:$false
Start-Sleep -Seconds 8
& ping.exe -n 1 -w 1500 $gateway | Out-Null
if ($LASTEXITCODE -eq 0) {
    Write-WdLog "Recovered after Restart-NetAdapter"
    exit 0
}

Write-WdLog "Still unreachable -> netsh disable/enable 'Wi-Fi'"
& netsh.exe interface set interface "Wi-Fi" admin=disabled | Out-Null
Start-Sleep -Seconds 3
& netsh.exe interface set interface "Wi-Fi" admin=enabled | Out-Null
Start-Sleep -Seconds 8
& ping.exe -n 1 -w 1500 $gateway | Out-Null
if ($LASTEXITCODE -eq 0) {
    Write-WdLog "Recovered after netsh reset"
} else {
    Write-WdLog "Recovery failed (still unreachable)"
}
exit 0