# Lists the dialogs of a running Bannerlord editor and, with -Dismiss, answers the known harmless ones. Prints JSON.
# Works from outside the editor, so it also covers dialogs shown before the bridge module is loaded.
# Known: RGL ... WARNING / Always Ignore / Mod change -> OK; Safe Mode / "application faced a problem" -> No.
# Every other dialog is only reported. ASCII only: Windows PowerShell 5.1 misreads UTF-8 without a BOM.
param([switch]$Dismiss, [int]$WatchSeconds = 0, [int]$OnlyPid = 0, [string]$PathPattern = '\\Win64_Shipping_wEditor\\')
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false
Add-Type @"
using System;using System.Collections.Generic;using System.Runtime.InteropServices;using System.Text;
public static class Dlg {
  delegate bool E(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumWindows(E e, IntPtr l);
  [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr p, E e, IntPtr l);
  [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
  [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr h);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int InternalGetWindowText(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
  public static string Text(IntPtr h) { var s = new StringBuilder(4000); InternalGetWindowText(h, s, 4000); return s.ToString(); }
  public static string Cls(IntPtr h) { var s = new StringBuilder(256); GetClassName(h, s, 256); return s.ToString(); }
  public static bool Open(IntPtr h) { return IsWindowVisible(h); }
  public static bool Enabled(IntPtr h) { return IsWindowEnabled(h); }
  public static IntPtr[] Top(uint pid) { var r = new List<IntPtr>(); EnumWindows((h, l) => { uint p; GetWindowThreadProcessId(h, out p); if (p == pid && IsWindowVisible(h)) r.Add(h); return true; }, IntPtr.Zero); return r.ToArray(); }
  public static IntPtr[] Kids(IntPtr d) { var r = new List<IntPtr>(); EnumChildWindows(d, (h, l) => { r.Add(h); return true; }, IntPtr.Zero); return r.ToArray(); }
  public static bool Click(IntPtr b) { return PostMessage(b, 0xF5, IntPtr.Zero, IntPtr.Zero); }
}
"@
$okText = '^(OK|' + [char]0x786E + [char]0x5B9A + ')'
$noText = '^(No\b|' + [char]0x5426 + ')'

function Read-Dialog($h) {
  $buttons = @(); $lines = @()
  foreach ($k in [Dlg]::Kids($h)) {
    $t = [Dlg]::Text($k)
    if (-not $t) { continue }
    if ([Dlg]::Cls($k) -eq 'Button') { $buttons += [pscustomobject]@{ h = $k; t = $t.Replace('&', '') } } else { $lines += $t }
  }
  [pscustomobject]@{ h = $h; title = [Dlg]::Text($h); text = ($lines -join "`n"); buttons = $buttons }
}
function Get-Editors {
  @(Get-Process | Where-Object { ($OnlyPid -eq 0 -or $_.Id -eq $OnlyPid) -and $_.Path -match $PathPattern })
}
function Find-Dialogs($editors) {
  foreach ($e in $editors) {
    $top = [Dlg]::Top([uint32]$e.Id)
    $blocked = @($top | Where-Object { -not [Dlg]::Enabled($_) }).Count -gt 0
    foreach ($h in $top) {
      if ([Dlg]::Text($h) -eq 'Scene Saving') { continue }   # a progress bar, not a question
      $c = [Dlg]::Cls($h)
      # Qt message boxes have no child windows, so only their title can be read
      if ($c -eq '#32770' -or ($blocked -and $c -like 'Qt5QWindow*' -and [Dlg]::Enabled($h))) { Read-Dialog $h }
    }
  }
  # The crash question belongs to csrss, so it cannot be traced to a process: skip it while the game itself is running too
  if ($editors.Count -gt 0 -and $OnlyPid -eq 0) {
    $game = @(Get-Process Bannerlord*, TaleWorlds* -ErrorAction SilentlyContinue | Where-Object { $_.Path -notmatch $PathPattern })
    if ($game.Count -eq 0) {
      foreach ($c in Get-Process csrss) { foreach ($h in [Dlg]::Top([uint32]$c.Id)) {
        $d = Read-Dialog $h
        if ($d.text -match 'application faced a problem') { $d }
      } }
    }
  }
}
function Get-Answer($d) {
  if ($d.title -match '^RGL .*WARNING|^Always Ignore|^Mod change') { return $okText }
  if ($d.title -eq 'Safe Mode' -or $d.text -match 'application faced a problem') { return $noText }
}

$dismissed = @(); $left = @(); $clicks = @{}; $sawEditor = $false
$clock = [Diagnostics.Stopwatch]::StartNew()
do {
  $editors = Get-Editors
  if ($editors.Count -gt 0) { $sawEditor = $true } elseif ($sawEditor) { $left = @(); break }
  $left = @()
  foreach ($d in @(Find-Dialogs $editors)) {
    $want = Get-Answer $d
    $b = if ($want) { $d.buttons | Where-Object { $_.t -match $want } | Select-Object -First 1 }
    $key = "$($d.h)"
    if ($Dismiss -and $b -and [int]$clicks[$key] -lt 5) {
      $clicks[$key] = [int]$clicks[$key] + 1
      [void][Dlg]::Click($b.h)
      for ($i = 0; $i -lt 10 -and [Dlg]::Open($d.h); $i++) { Start-Sleep -Milliseconds 100 }
      if (-not [Dlg]::Open($d.h)) {
        $clicks.Remove($key)
        $dismissed += [pscustomobject]@{ title = $d.title; text = $d.text; clicked = $b.t }
        continue
      }
    }
    $left += [pscustomobject]@{ title = $d.title; text = $d.text; buttons = @($d.buttons | ForEach-Object { $_.t }); known = [bool]$b }
  }
  if ($clock.Elapsed.TotalSeconds -ge $WatchSeconds) { break }
  Start-Sleep -Milliseconds 400
} while ($true)

[pscustomobject]@{
  editorRunning = (@(Get-Editors).Count -gt 0)
  dismissed = @($dismissed)
  remaining = @($left)
} | ConvertTo-Json -Depth 5 -Compress
