# Shared by install, hook and uninstall. Paths are parameters so they can be tested on fake ones.
$ErrorActionPreference = 'Stop'
$RunSubKey = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Run'

function Get-DefaultPaths {
    @{
        MachineRun = @("Registry::HKEY_LOCAL_MACHINE\$RunSubKey",
                       'Registry::HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run')
        Startup    = [Environment]::GetFolderPath('CommonStartup')
        StateDir   = Join-Path (Split-Path $env:OSMS_EXTENSION_DIR -Parent) 'state'
    }
}

function Read-State($StateDir) {
    $file = Join-Path $StateDir 'state.json'
    if (Test-Path -LiteralPath $file) { Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json }
}

function Save-State($StateDir, $State) {
    New-Item -ItemType Directory -Path $StateDir -Force | Out-Null
    ConvertTo-Json $State -Depth 5 | Set-Content -LiteralPath (Join-Path $StateDir 'state.json') -Encoding UTF8
}

# Autostart entries that open the Tailscale tray app for every user.
function Find-MachineEntries($Paths) {
    foreach ($key in $Paths.MachineRun) {
        if (-not (Test-Path -LiteralPath $key)) { continue }
        $item = Get-Item -LiteralPath $key
        foreach ($name in $item.GetValueNames()) {
            $value = $item.GetValue($name, $null, 'DoNotExpandEnvironmentNames')
            if ("$value" -match 'tailscale-ipn\.exe') {
                [pscustomobject]@{ Key = $key; Name = $name; Value = "$value"; Kind = "$($item.GetValueKind($name))" }
            }
        }
    }
}

function Find-StartupFiles($Paths) {
    if (Test-Path -LiteralPath $Paths.Startup) {
        Get-ChildItem -LiteralPath $Paths.Startup -File | Where-Object { $_.Name -match '^tailscale.*\.lnk$' }
    }
}

# Backs up and removes the machine-wide entries. The backup is saved before anything is removed.
# Returns how many it removed. Tailscale updates can put them back, so this also runs on each start.
function Remove-MachineAutostart($Paths, $State) {
    $found = @(Find-MachineEntries $Paths)
    $files = @(Find-StartupFiles $Paths)
    if ($found.Count + $files.Count -eq 0) { return 0 }

    $kept = @($State.Entries | Where-Object { $_ } | Where-Object {
        $old = $_; -not ($found | Where-Object { $_.Key -eq $old.Key -and $_.Name -eq $old.Name }) })
    $State.Entries = @($kept + $found)
    $State.Files = @(@($State.Files | Where-Object { $_ }) + @($files | ForEach-Object { $_.Name }) | Select-Object -Unique)
    New-Item -ItemType Directory -Path $Paths.StateDir -Force | Out-Null
    foreach ($f in $files) { Copy-Item -LiteralPath $f.FullName -Destination $Paths.StateDir -Force }
    Save-State $Paths.StateDir $State

    foreach ($e in $found) { Remove-ItemProperty -LiteralPath $e.Key -Name $e.Name }
    foreach ($f in $files) { Remove-Item -LiteralPath $f.FullName -Force }
    return $found.Count + $files.Count
}

# Puts back what Remove-MachineAutostart took, unless Tailscale already did.
function Restore-MachineAutostart($Paths, $State) {
    foreach ($e in @($State.Entries | Where-Object { $_ })) {
        if (-not (Test-Path -LiteralPath $e.Key)) { New-Item -Path $e.Key -Force | Out-Null }
        if ((Get-Item -LiteralPath $e.Key).GetValueNames() -notcontains $e.Name) {
            New-ItemProperty -LiteralPath $e.Key -Name $e.Name -Value $e.Value -PropertyType $e.Kind | Out-Null
        }
    }
    foreach ($name in @($State.Files | Where-Object { $_ })) {
        $backup = Join-Path $Paths.StateDir $name
        $target = Join-Path $Paths.Startup $name
        if ((Test-Path -LiteralPath $backup) -and -not (Test-Path -LiteralPath $target)) {
            Copy-Item -LiteralPath $backup -Destination $target
        }
    }
}

# The main user's own autostart. Returns $true if it added it; an existing one is left alone.
function Add-UserAutostart($UserRun, $Command) {
    if (-not (Test-Path -LiteralPath $UserRun)) { New-Item -Path $UserRun -Force | Out-Null }
    $item = Get-Item -LiteralPath $UserRun
    foreach ($name in $item.GetValueNames()) {
        if ("$($item.GetValue($name))" -match 'tailscale-ipn\.exe') { return $false }
    }
    New-ItemProperty -LiteralPath $UserRun -Name 'Tailscale' -Value $Command -PropertyType String | Out-Null
    return $true
}

function Remove-UserAutostart($UserRun, $Command) {
    if (-not (Test-Path -LiteralPath $UserRun)) { return }
    if ((Get-Item -LiteralPath $UserRun).GetValue('Tailscale') -eq $Command) {
        Remove-ItemProperty -LiteralPath $UserRun -Name 'Tailscale'
    }
}

function Get-ProcessSid($ProcessId) {
    $p = Get-CimInstance Win32_Process -Filter "ProcessId=$ProcessId" -ErrorAction SilentlyContinue
    if ($p) { (Invoke-CimMethod -InputObject $p -MethodName GetOwnerSid -ErrorAction SilentlyContinue).Sid }
}

# Closes the tray app of everyone but the main user. The Tailscale service is never touched.
# With -SessionId, only in that Windows session.
function Close-OtherTrays($MainSid, $SessionId = $null) {
    $closed = 0
    foreach ($p in @(Get-Process -Name 'tailscale-ipn' -ErrorAction SilentlyContinue)) {
        if ($null -ne $SessionId -and $p.SessionId -ne $SessionId) { continue }
        $sid = Get-ProcessSid $p.Id
        if (-not $sid -or $sid -eq $MainSid) { continue }
        Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        $closed++
    }
    return $closed
}
