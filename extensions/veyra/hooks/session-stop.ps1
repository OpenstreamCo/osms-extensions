# Runs in the session's Windows session, as its user: asks the session's player to exit.
try {
    $stop = [System.Threading.EventWaitHandle]::OpenExisting('Local\osms-veyra-audio-stop')
    $stop.Set() | Out-Null
    $stop.Dispose()
} catch { }   # not running
exit 0
