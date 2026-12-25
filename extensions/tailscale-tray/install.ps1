# Keeps the Tailscale tray app only for the user signed in at the PC. Runs as SYSTEM; also on updates.
. (Join-Path $PSScriptRoot 'common.ps1')
$paths = Get-DefaultPaths

$exe = Join-Path $env:ProgramFiles 'Tailscale\tailscale-ipn.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw "Tailscale isn't installed ($exe not found). Install it first." }

$state = Read-State $paths.StateDir
if (-not $state) {
    # The main user is whoever has the PC's own desktop (the console session) right now.
    Add-Type -Namespace OsmsTray -Name Native -MemberDefinition '[DllImport("kernel32.dll")] public static extern uint WTSGetActiveConsoleSessionId();'
    $console = [OsmsTray.Native]::WTSGetActiveConsoleSessionId()
    $shell = Get-Process -Name explorer -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -eq $console } | Select-Object -First 1
    if (-not $shell) { throw "Nobody is signed in at the PC's own desktop. Sign in there with your main account and try again." }
    $sid = Get-ProcessSid $shell.Id
    if (-not $sid) { throw "Couldn't tell who is signed in at the PC's own desktop." }
    $user = (New-Object Security.Principal.SecurityIdentifier $sid).Translate([Security.Principal.NTAccount]).Value
    if ($user -match '\\osms-') { throw 'The PC''s own desktop is using an OpenStreamMS isolated user. Sign in with your main account and try again.' }
    if (@(Find-MachineEntries $paths).Count + @(Find-StartupFiles $paths).Count -eq 0) {
        throw 'No machine-wide Tailscale autostart was found (Run keys and common Startup folder), so nothing was changed. Please report it.'
    }
    $state = [pscustomobject]@{ MainSid = $sid; Command = "`"$exe`""; AddedUserRun = $false; Entries = @(); Files = @() }
    Save-State $paths.StateDir $state
}

# The main user's entry first: if something fails later, they still have their tray app.
$userRoot = "Registry::HKEY_USERS\$($state.MainSid)"
if (Test-Path -LiteralPath $userRoot) {
    if (Add-UserAutostart "$userRoot\$RunSubKey" $state.Command) {
        $state.AddedUserRun = $true
        Save-State $paths.StateDir $state
    }
} elseif (-not $state.AddedUserRun) {
    throw 'The main user isn''t signed in. Sign in with that account and try again.'
}

$removed = Remove-MachineAutostart $paths $state
$closed = Close-OtherTrays $state.MainSid
Write-Output "Machine-wide autostart entries moved to a backup: $removed. Tray apps closed in other users' sessions: $closed."
Write-Output 'The Tailscale tray app now starts only for the main user. The Tailscale service was not touched.'
Write-Output 'Recommended: turn on "Run unattended" in the main user''s Tailscale menu (Preferences), so the connection doesn''t depend on anyone''s session.'
exit 0
