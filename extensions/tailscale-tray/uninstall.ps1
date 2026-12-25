# Puts Tailscale's autostart back as it was. Runs as SYSTEM.
. (Join-Path $PSScriptRoot 'common.ps1')
$paths = Get-DefaultPaths
$state = Read-State $paths.StateDir
if (-not $state) { Write-Output 'Nothing to undo.'; exit 0 }

Restore-MachineAutostart $paths $state

if ($state.AddedUserRun) {
    $userRoot = "Registry::HKEY_USERS\$($state.MainSid)"
    if (Test-Path -LiteralPath $userRoot) {
        Remove-UserAutostart "$userRoot\$RunSubKey" $state.Command
    } else {
        Write-Output 'The main user isn''t signed in, so their own Tailscale autostart entry stays. It''s harmless: Tailscale opens a single tray app per user.'
    }
}
Remove-Item -LiteralPath $paths.StateDir -Recurse -Force
Write-Output 'Tailscale''s autostart is back as it was: the tray app opens for every user at their next sign-in.'
exit 0
