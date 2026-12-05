# Runs in the session's Windows session, as its user (runAs "user"): starts the player that brings
# the capture card's audio here while Veyra is open. The PC's own desktop hears the card directly.
if ($env:OSMS_LOCAL -eq '1') { exit 0 }
$exe = Join-Path (Split-Path $env:OSMS_EXTENSION_DIR -Parent) 'bin\osms-veyra.exe'
if (-not (Test-Path $exe)) { exit 2 }
Start-Process -FilePath $exe -ArgumentList 'watch' -WorkingDirectory (Split-Path $exe)
exit 0
