[CmdletBinding()]
param(
    # Instance name; wildcards allowed. All instances when omitted.
    [string]$Name = '*',
    # Also measures each instance folder (slower: walks every file).
    [switch]$Size
)
# Lists the helper's instances: every <root>\Instances\<name> with an instance\deployment.json, with the state of its
# container, whether its database exists, its address and versions. Reads only; changes nothing.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'D365Fo.Common.ps1')
if (-not $env:DOCKER_HOST) { $env:DOCKER_HOST = Get-D365DockerHost }

$instancesRoot = Join-Path (Get-D365Root) 'Instances'
if (-not (Test-Path -LiteralPath $instancesRoot)) { return }

# Databases on the host SQL Server, read once.
$databases = @{}
$sql = Invoke-D365Native sqlcmd @('-S', 'localhost', '-E', '-b', '-h', '-1', '-W', '-Q', 'SET NOCOUNT ON; select name + ''|'' + state_desc collate database_default from sys.databases')
if ($sql.ExitCode -eq 0) { foreach ($l in $sql.Output) { if ($l -match '^(.+)\|(.+)$') { $databases[$Matches[1]] = $Matches[2] } } }

foreach ($dir in Get-ChildItem -LiteralPath $instancesRoot -Directory | Where-Object Name -like $Name | Sort-Object Name) {
    $descriptor = Join-Path $dir.FullName 'instance\deployment.json'
    if (-not (Test-Path -LiteralPath $descriptor)) { continue }
    $d = Get-Content -LiteralPath $descriptor -Raw | ConvertFrom-Json

    $state = 'missing'
    if ($env:DOCKER_HOST -and $d.container) {
        $r = Invoke-D365Native docker @('inspect', $d.container, '--format', '{{.State.Status}}|{{if .State.Health}}{{.State.Health.Status}}{{end}}')
        if ($r.ExitCode -eq 0) {
            $status, $health = (($r.Output -join '').Trim() -split '\|', 2)
            # A stopped container keeps its last health status; show it only while running.
            $state = $(if ($health -and $status -eq 'running') { "$status ($health)" } else { $status })
        }
    } elseif (-not $env:DOCKER_HOST) { $state = 'unknown (Docker not reachable)' }

    $dbState = $(if ($sql.ExitCode -ne 0) { 'unknown' } elseif ($databases.ContainsKey([string]$d.database)) { $databases[[string]$d.database] } else { 'missing' })
    $o = [ordered]@{
        Name        = $dir.Name
        Container   = $d.container
        State       = $state
        Url         = $(if ($d.hostname -and $d.httpsPort) { "https://$($d.hostname):$($d.httpsPort)/" })
        Application = $d.application
        Platform    = $d.platform
        Database    = $d.database
        DatabaseState = $dbState
        StorageVolume = $d.storageVolume
        Created     = $(if ($d.createdUtc) { ([DateTime]$d.createdUtc).ToLocalTime() })
        Path        = $dir.FullName
    }
    if ($Size) {
        # Hard-linked files (WebRoot, packages) count in full here, so the total overstates what removal frees.
        $bytes = (Get-ChildItem -LiteralPath $dir.FullName -Recurse -Force -File -ErrorAction SilentlyContinue | Measure-Object Length -Sum).Sum
        $o.SizeGB = [math]::Round($bytes / 1GB, 1)
    }
    [pscustomobject]$o
}
