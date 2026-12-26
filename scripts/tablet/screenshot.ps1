try {
  Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class DpiAware { [DllImport("user32.dll")] public static extern bool SetProcessDPIAware(); }'
  [void][DpiAware]::SetProcessDPIAware()
  Add-Type -AssemblyName System.Windows.Forms
  Add-Type -AssemblyName System.Drawing
  try { [System.Windows.Forms.SendKeys]::SendWait("{ESC}") } catch {}
  Start-Sleep -Milliseconds 500
  Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class Win32Mouse { [DllImport("user32.dll")] public static extern bool SetCursorPos(int X, int Y); [DllImport("user32.dll")] public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo); }'
  [void][Win32Mouse]::SetCursorPos(75, 772)
  Start-Sleep -Milliseconds 200
  [Win32Mouse]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 120
  [Win32Mouse]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
  Start-Sleep -Milliseconds 900
  Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class Win32Focus { [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd); [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr hWnd); }'
  $proc = Get-Process MuseTablet -ErrorAction SilentlyContinue | Select-Object -First 1
  if ($proc -and $proc.MainWindowHandle -ne [IntPtr]::Zero) { [void][Win32Focus]::BringWindowToTop($proc.MainWindowHandle); [void][Win32Focus]::SetForegroundWindow($proc.MainWindowHandle); Start-Sleep -Milliseconds 700 }
  $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
  $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
  $out = Join-Path $env:LOCALAPPDATA 'MuseTablet\screenshot.png'
  $bmp.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
  $g.Dispose(); $bmp.Dispose()
  "OK $(Get-Date -Format HH:mm:ss) size=$((Get-Item $out).Length) session=$((Get-Process -Id $PID).SessionId)" | Out-File (Join-Path $env:LOCALAPPDATA 'MuseTablet\screenshot-log.txt') -Append -Encoding UTF8
} catch {
  "ERR $(Get-Date -Format HH:mm:ss) $($_.Exception.Message)" | Out-File (Join-Path $env:LOCALAPPDATA 'MuseTablet\screenshot-log.txt') -Append -Encoding UTF8
}
