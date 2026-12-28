// AgOpenWeb
// Copyright (C) 2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.Services.Update;

/// <summary>
/// The helper that swaps the program's files once the program has closed (Windows, PowerShell, which
/// every Windows 10 and 11 has). A running program cannot replace its own files, so the program
/// writes this script beside the new files, starts it hidden and exits. The script:
/// waits for the program to end; copies the program's whole folder to a backup; lays the new files
/// over it (nothing else in the folder is deleted); starts the new program and waits for its page to
/// answer; and if any of that fails puts the backup back and starts the old program again.
/// Everything it does is written to <c>update.log</c> in the updates folder.
/// Thread: none of ours; it is its own process, and the program never reads from it.
/// </summary>
public static class UpdateScript
{
    /// <summary>The script's file name.</summary>
    public const string FileName = "apply-update.ps1";

    /// <summary>The script's text. Parameters: the program's process id, its folder, the staged new
    /// files, the backup folder, the program's name, the log file and the web port to wait for.</summary>
    public const string Text = @"param(
  [int]$ProcessId, [string]$AppDir, [string]$Staged, [string]$Backup,
  [string]$ExeName, [string]$Log, [int]$Port
)
$ErrorActionPreference = 'Stop'
function Say($m) { Add-Content -LiteralPath $Log -Value (""{0:u} {1}"" -f (Get-Date), $m) }
function Copy-Tree($from, $to, [switch]$Mirror) {
  $opts = @('/E', '/R:3', '/W:1', '/NFL', '/NDL', '/NJH', '/NJS', '/NP')
  if ($Mirror) { $opts = @('/MIR', '/R:3', '/W:1', '/NFL', '/NDL', '/NJH', '/NJS', '/NP') }
  & robocopy $from $to @opts | Out-Null
  if ($LASTEXITCODE -ge 8) { throw ""robocopy failed ($LASTEXITCODE) copying $from to $to"" }
}
function Start-App { Start-Process -FilePath (Join-Path $AppDir $ExeName) -WorkingDirectory $AppDir }
function Page-Answers {
  for ($i = 0; $i -lt 40; $i++) {
    Start-Sleep -Seconds 1
    try {
      $r = Invoke-WebRequest -Uri (""http://localhost:{0}/"" -f $Port) -UseBasicParsing -TimeoutSec 3
      if ($r.StatusCode -eq 200) { return $true }
    } catch { }
  }
  return $false
}
Say ""Update started: waiting for process $ProcessId to end""
try {
  $p = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
  if ($p) { if (-not $p.WaitForExit(60000)) { Say 'The program did not close within 60 s; nothing was changed.'; exit 1 } }
} catch { }
Start-Sleep -Seconds 1
$swapped = $false
try {
  if (Test-Path -LiteralPath $Backup) { Remove-Item -LiteralPath $Backup -Recurse -Force }
  Say ""Backing up $AppDir to $Backup""
  Copy-Tree $AppDir $Backup
  $swapped = $true
  Say 'Laying the new files over the program folder'
  Copy-Tree $Staged $AppDir
  Say 'Starting the new version'
  Start-App
  if (Page-Answers) {
    Say 'The new version is running. Update done.'
    Remove-Item -LiteralPath $Staged -Recurse -Force -ErrorAction SilentlyContinue
    exit 0
  }
  throw 'The new version did not come up within 40 s.'
} catch {
  Say (""Update failed: "" + $_.Exception.Message)
  if ($swapped) {
    try {
      Get-Process | Where-Object { $_.Path -and $_.Path -eq (Join-Path $AppDir $ExeName) } | Stop-Process -Force -ErrorAction SilentlyContinue
      Start-Sleep -Seconds 2
      Say 'Putting the old version back'
      Copy-Tree $Backup $AppDir -Mirror
      Say 'Old version restored'
    } catch { Say (""Restore failed: "" + $_.Exception.Message + "" The old files are in $Backup"") }
  }
  try { Start-App; Say 'Old version started again' } catch { Say (""Could not start: "" + $_.Exception.Message) }
  exit 1
}
";
}
