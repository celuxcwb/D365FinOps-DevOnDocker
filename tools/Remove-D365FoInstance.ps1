[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    # Instance name, as in <root>\Instances\<Name>.
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9-]+$')][string]$Name,
    # Keeps the instance database on the host SQL Server.
    [switch]$KeepDatabase
)
# Removes an instance: its container, its storage volume, its database and its folder (models, WebRoot, secrets,
# logs, checkpoint). Asks first; -WhatIf shows what would go, -Confirm:$false skips the question.
# The database is dropped only when its name starts with D365Exp_ and no other instance uses it, so AxDB, a UDE
# database or a database shared with another instance is never dropped. The version cache and the runtime scripts
# are shared and stay.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'D365Fo.Common.ps1')

$instancesRoot = Join-Path (Get-D365Root) 'Instances'
$folder = Join-Path $instancesRoot $Name
$descriptor = Join-Path $folder 'instance\deployment.json'
if (-not (Test-Path -LiteralPath $descriptor)) {
    throw "No instance $Name ($descriptor not found). Get-D365FoInstance lists the instances."
}
$d = Get-Content -LiteralPath $descriptor -Raw | ConvertFrom-Json
$container = [string]$d.container
$volume = [string]$d.storageVolume
$database = [string]$d.database

# Other instances that use the same database keep it.
$sharedWith = @(Get-ChildItem -LiteralPath $instancesRoot -Directory | Where-Object Name -ne $Name | ForEach-Object {
    $f = Join-Path $_.FullName 'instance\deployment.json'
    if ((Test-Path -LiteralPath $f) -and (Get-Content -LiteralPath $f -Raw | ConvertFrom-Json).database -eq $database) { $_.Name }
})
$dropDatabase = $false
$keepReason = $null
if ($KeepDatabase) { $keepReason = '-KeepDatabase' }
elseif (-not $database) { $keepReason = 'no database recorded' }
elseif ($database -notlike 'D365Exp_*') { $keepReason = 'not a D365Exp_* database' }
elseif ($sharedWith) { $keepReason = "also used by $($sharedWith -join ', ')" }
else { $dropDatabase = $true }

$what = @("container $container")
if ($volume) { $what += "volume $volume" }
if ($dropDatabase) { $what += "database $database" }
$what += "folder $folder"
if (-not $PSCmdlet.ShouldProcess($what -join ', ', "Remove instance $Name")) {
    Write-Host "Nothing removed. Removing $Name covers: $($what -join ', ')."
    if ($keepReason) { Write-Host "Database $database would be kept ($keepReason)." }
    return
}

if (-not $env:DOCKER_HOST) { $env:DOCKER_HOST = Get-D365DockerHost }
if (-not $env:DOCKER_HOST) { throw 'Docker (Windows containers) is not reachable; start Docker and try again.' }
$removed = [Collections.Generic.List[string]]::new()

if ($container) {
    if ((Invoke-D365Native docker @('inspect', $container, '--format', '{{.Id}}')).ExitCode -eq 0) {
        $r = Invoke-D365Native docker @('rm', '-f', $container)
        if ($r.ExitCode -ne 0) { throw "Could not remove container $container." }
        $removed.Add("container $container")
    }
}
if ($volume -and (Invoke-D365Native docker @('volume', 'inspect', $volume)).ExitCode -eq 0) {
    $r = Invoke-D365Native docker @('volume', 'rm', $volume)
    if ($r.ExitCode -ne 0) { throw "Could not remove volume $volume (is another container using it?)." }
    $removed.Add("volume $volume")
}
if ($dropDatabase) {
    $q = "if db_id(N'$database') is not null begin alter database [$database] set single_user with rollback immediate; drop database [$database]; select 'dropped' end"
    $r = Invoke-D365Native sqlcmd @('-S', 'localhost', '-E', '-b', '-h', '-1', '-W', '-Q', "SET NOCOUNT ON; $q")
    if ($r.ExitCode -ne 0) { throw "Could not drop database ${database}: $($r.Output -join ' ')" }
    if (($r.Output -join '') -match 'dropped') { $removed.Add("database $database") }
}
# rd /s removes junctions and symbolic links without following them, so linked caches stay intact.
cmd /c rd /s /q "$folder" 2>$null
if (Test-Path -LiteralPath $folder) { throw "Could not delete $folder completely (a file may be in use)." }
$removed.Add("folder $folder")

[pscustomobject]@{ Name = $Name; Removed = $removed.ToArray(); KeptDatabase = $(if (-not $dropDatabase -and $database) { "$database ($keepReason)" }) }
