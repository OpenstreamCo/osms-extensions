# Installed = the program is built and its service is registered.
$exe = Join-Path (Split-Path $env:OSMS_EXTENSION_DIR -Parent) 'bin\osms-veyra.exe'
if ((Test-Path $exe) -and (Get-Service 'OsmsVeyraAudio' -ErrorAction SilentlyContinue)) { exit 0 }
exit 1
