# Installed = there is a backup of the original autostart to go back to.
. (Join-Path $PSScriptRoot 'common.ps1')
if (Read-State (Get-DefaultPaths).StateDir) { exit 0 }
exit 1
