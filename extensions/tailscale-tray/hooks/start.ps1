# A session or seat started. Tailscale updates put the machine-wide autostart back: take it out
# again and close the tray app if it opened in this session. Runs as SYSTEM.
. (Join-Path (Split-Path $PSScriptRoot -Parent) 'common.ps1')
if ($env:OSMS_LOCAL -eq '1') { exit 0 }
$paths = Get-DefaultPaths
$state = Read-State $paths.StateDir
if (-not $state) { exit 0 }

$removed = Remove-MachineAutostart $paths $state
if ($removed) { Write-Output "Tailscale had put its autostart back: $removed entries moved to the backup." }

$session = 0
if (-not [int]::TryParse($env:OSMS_WINDOWS_SESSION_ID, [ref]$session) -or $session -le 0) { exit 0 }
# If the entry was still there at sign-in, the tray app can take a few seconds to open.
$tries = if ($removed) { 10 } else { 1 }
for ($i = 0; $i -lt $tries; $i++) {
    if ($i) { Start-Sleep -Seconds 2 }
    $closed = Close-OtherTrays $state.MainSid $session
    if ($closed) { Write-Output "Tray app closed in Windows session $session."; break }
}
exit 0
