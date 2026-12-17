[CmdletBinding()]
param([int]$StopTimeoutSeconds = 30)
# Restarts IIS (WAS/W3SVC) and the AOSService app pool inside the container.
# iisreset fails in this image, and the pool can hang in Stopping, so w3wp is killed after a timeout.
$ErrorActionPreference = 'Stop'
Import-Module WebAdministration
Stop-WebAppPool AOSService -ErrorAction SilentlyContinue
$t = 0
while ((Get-WebAppPoolState AOSService).Value -ne 'Stopped' -and $t -lt $StopTimeoutSeconds) { Start-Sleep 1; $t++ }
if ((Get-WebAppPoolState AOSService).Value -ne 'Stopped') {
    Get-Process w3wp -ErrorAction SilentlyContinue | Stop-Process -Force
    "AOSService pool did not stop in ${StopTimeoutSeconds}s; w3wp killed."
} else { "AOSService pool stopped in ${t}s." }
Stop-Service W3SVC -Force -ErrorAction SilentlyContinue
Get-Process w3wp -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Service WAS, W3SVC
Start-WebAppPool AOSService -ErrorAction SilentlyContinue
Start-Website AOSService -ErrorAction SilentlyContinue
"W3SVC=$((Get-Service W3SVC).Status) pool=$((Get-WebAppPoolState AOSService).Value) site=$((Get-WebsiteState AOSService).Value) batch=$((Get-Service DynamicsAxBatch).Status)"
