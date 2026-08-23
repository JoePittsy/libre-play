# Captures top-level windows of LibrePlay.exe to PNG files (one per visible window).
# Usage: powershell -File capture-window.ps1 -OutDir C:\path\to\dir
param([string]$OutDir = ".", [switch]$Hover)

Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class Win32Cap {
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lp);
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lp);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern int GetWindowTextLength(IntPtr hWnd);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
}
"@

$procs = Get-Process -Name LibrePlay -ErrorAction SilentlyContinue
if (-not $procs) { Write-Output "NO-PROCESS"; exit 1 }
$pids = @($procs | ForEach-Object { $_.Id })

$found = 0
$cb = {
    param($hWnd, $lp)
    $wpid = 0
    [Win32Cap]::GetWindowThreadProcessId($hWnd, [ref]$wpid) | Out-Null
    if ($pids -contains [int]$wpid -and [Win32Cap]::IsWindowVisible($hWnd)) {
        $len = [Win32Cap]::GetWindowTextLength($hWnd)
        $sb = New-Object System.Text.StringBuilder ($len + 1)
        [Win32Cap]::GetWindowText($hWnd, $sb, $sb.Capacity) | Out-Null
        $title = $sb.ToString()
        $r = New-Object Win32Cap+RECT
        [Win32Cap]::GetWindowRect($hWnd, [ref]$r) | Out-Null
        $w = $r.R - $r.L; $h = $r.B - $r.T
        if ($w -gt 50 -and $h -gt 50) {
            if ($script:Hover) {
                # move the cursor into the window so hover-revealed overlays are captured
                [Win32Cap]::SetCursorPos($r.L + [int]($w/2), $r.T + [int]($h/2)) | Out-Null
                Start-Sleep -Milliseconds 700
            }
            $bmp = New-Object System.Drawing.Bitmap $w, $h
            $g = [System.Drawing.Graphics]::FromImage($bmp)
            $hdc = $g.GetHdc()
            # PW_RENDERFULLCONTENT (2) so D3D/WPF-composited content is included
            [Win32Cap]::PrintWindow($hWnd, $hdc, 2) | Out-Null
            $g.ReleaseHdc($hdc); $g.Dispose()
            $safe = ($title -replace '[^A-Za-z0-9 _-]', '_')
            if (-not $safe) { $safe = "window$hWnd" }
            $path = Join-Path $script:OutDir "$safe.png"
            $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
            $bmp.Dispose()
            Write-Output "SAVED: $path (${w}x${h})"
            $script:found++
        }
    }
    return $true
}
[Win32Cap]::EnumWindows($cb, [IntPtr]::Zero) | Out-Null
if ($found -eq 0) { Write-Output "NO-WINDOWS" }
