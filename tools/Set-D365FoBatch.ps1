[CmdletBinding()]
param(
    # Instance name (the container is d365fo-<Name>).
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9-]+$')][string]$Name,
    [Parameter(Mandatory)][ValidateSet('Enabled', 'Disabled')][string]$State
)
# Turns the Batch service of a running instance on or off, without recreating the container.
# Disabled: Batch.exe is stopped and its startup type set to Disabled, so it stays off after docker restart and
# after a deploy from the Visual Studio extension (its "sc start" leaves a disabled service alone).
# The health check ignores a disabled Batch. -ReplaceContainer recreates the container with New-D365FoInstance's
# -Batch value (default Enabled), so pass -Batch Disabled there too to keep it off.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'D365Fo.Common.ps1')
if (-not $env:DOCKER_HOST) { $env:DOCKER_HOST = Get-D365DockerHost }
$container = "d365fo-$Name"
$running = ((Invoke-D365Native docker @('inspect', $container, '--format', '{{.State.Running}}')).Output -join '').Trim()
if ($running -ne 'true') { throw "Container $container is not running (docker start $container)." }

$script = @'
$ErrorActionPreference = 'Stop'
$WarningPreference = 'SilentlyContinue'   # Stop-Service repeats "Waiting for service ... to stop" while Batch unloads
# Containers started before this option existed have the old health check: take the mounted one.
Copy-Item -LiteralPath 'C:\D365BootstrapScripts\Test-AosHealth.ps1' -Destination 'C:\D365Container\Test-AosHealth.ps1' -Force
$svc = 'DynamicsAxBatch'
if ('__STATE__' -eq 'Disabled') {
    Set-Service -Name $svc -StartupType Disabled
    Stop-Service -Name $svc -Force -ErrorAction SilentlyContinue
    Get-Process -Name Batch -ErrorAction SilentlyContinue | Stop-Process -Force
} else {
    Set-Service -Name $svc -StartupType Manual
    # Batch loads all metadata before it reports Running (minutes): ask the service manager without waiting.
    if ((Get-Service -Name $svc).Status -eq 'Stopped') { & sc.exe start $svc | Out-Null }
}
$s = Get-Service -Name $svc
"$($s.StartType)|$($s.Status)"
'@ -replace '__STATE__', $State

# -EncodedCommand: Windows PowerShell 5.1 does not escape quotes in arguments of native programs.
$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($script))
$r = Invoke-D365Native docker @('exec', $container, 'powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-EncodedCommand', $encoded)
if ($r.ExitCode -ne 0) { throw "Could not change Batch in ${container}: $($r.Output -join ' ')" }
$startType, $status = (($r.Output | Where-Object { $_ -match '\|' } | Select-Object -Last 1) -split '\|')
[pscustomobject]@{ Container = $container; Batch = $State; StartupType = $startType; Status = $status }
