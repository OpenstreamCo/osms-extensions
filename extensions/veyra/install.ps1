# Builds osms-veyra.exe with the .NET Framework C# compiler that comes with Windows and installs
# the OsmsVeyraAudio service (SYSTEM), which hands the capture card's audio to the sessions.
# The program goes to extensions\veyra\bin, outside the package: an update replaces the package
# folder while the service runs.
$ErrorActionPreference = 'Stop'
$root = Split-Path $env:OSMS_EXTENSION_DIR -Parent
$bin  = Join-Path $root 'bin'
$exe  = Join-Path $bin 'osms-veyra.exe'
$svc  = 'OsmsVeyraAudio'

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) {
    Write-Output "The .NET Framework 4 C# compiler isn't on this PC ($csc)."
    exit 1
}

# Stop what runs the previous build: the service, and the players of open sessions (they come
# back with the next session or the next time Veyra is opened from Moonlight).
if (Get-Service $svc -ErrorAction SilentlyContinue) {
    Stop-Service $svc -Force -ErrorAction SilentlyContinue
}
Get-Process -Name 'osms-veyra' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 500

New-Item -ItemType Directory -Force $bin | Out-Null
$new = Join-Path $bin 'osms-veyra.new.exe'
$src = Join-Path $env:OSMS_EXTENSION_DIR 'src\OsmsVeyra.cs'
& $csc -nologo -codepage:65001 -target:winexe -optimize "-out:$new" -r:System.ServiceProcess.dll -r:System.Core.dll $src
if ($LASTEXITCODE -ne 0) {
    Write-Output "Building osms-veyra.exe failed (csc exit $LASTEXITCODE)."
    exit 1
}
Move-Item -Force $new $exe
Write-Output "Built $exe"

# Settings for administrators; an update keeps them.
$config = Join-Path $root 'config.txt'
if (-not (Test-Path $config)) {
    @'
# Veyra extension settings (key=value). Changes apply the next time Veyra opens.
#
# Part of the name (or the id) of the capture card's audio input, when it can't be guessed from
# Veyra's capture device. The inputs are listed in logs\service.log when none matches.
#device=
#
# Extra delay for the audio, 0-1000 ms, to line it up with Veyra's picture.
#delayMs=0
#
# Full path of Veyra.exe, when it isn't in %LOCALAPPDATA%\Programs\Veyra* or Program Files.
#veyra=
'@ | Set-Content -Path $config -Encoding UTF8
}

$bin_path = "`"$exe`" service"
if (Get-Service $svc -ErrorAction SilentlyContinue) {
    & sc.exe config $svc binPath= $bin_path start= auto | Out-Null
} else {
    New-Service -Name $svc -BinaryPathName $bin_path -StartupType Automatic `
        -DisplayName 'OpenStreamMS Veyra capture card audio' `
        -Description 'Hands the capture card audio to the OpenStreamMS sessions where Veyra is open (extension veyra).' | Out-Null
}
& sc.exe failure $svc reset= 86400 actions= restart/5000/restart/5000/restart/30000 | Out-Null
Start-Service $svc
Write-Output "Service ${svc}: $((Get-Service $svc).Status)"
exit 0
