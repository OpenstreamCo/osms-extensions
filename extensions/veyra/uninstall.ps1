# Removes the OsmsVeyraAudio service and stops the players in the sessions. OpenStreamMS then
# deletes the extension's folder (bin and config.txt included).
$svc = 'OsmsVeyraAudio'
if (Get-Service $svc -ErrorAction SilentlyContinue) {
    Stop-Service $svc -Force -ErrorAction SilentlyContinue
    & sc.exe delete $svc | Out-Null
    Write-Output "Service $svc removed"
}
Get-Process -Name 'osms-veyra' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
exit 0
