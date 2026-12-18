[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Source,
    [Parameter(Mandatory)][ValidatePattern('^D365Exp_[A-Za-z0-9_]+$')][string]$Target,
    # SQL login to map as db_owner in the copy. Optional: the orchestrator maps it after creating the secrets.
    [ValidatePattern('^[A-Za-z0-9_-]+$')][string]$Login,
    [string]$SqlServer = 'localhost'
)
# Isolated copy of a database: COPY_ONLY backup (the source is only read) + restore under a new D365Exp_* name,
# (sqlcmd output is always wrapped in @() before indexing: one row would otherwise be a string.)
# then the container SQL login is mapped as db_owner in the copy only. Refuses to overwrite.
$ErrorActionPreference = 'Stop'
if ($Source -notmatch '^[A-Za-z0-9_-]+$') { throw "Invalid source database name: $Source" }

function Invoke-Sql([string]$Query, [string]$Database = 'master') {
    $out = & sqlcmd -S $SqlServer -E -b -h -1 -W -d $Database -Q "SET NOCOUNT ON; $Query" 2>&1
    if ($LASTEXITCODE -ne 0) { throw "SQL failed: $($out -join ' ')" }
    @($out | Where-Object { $_ -and $_ -notmatch '^\s*$' })
}

if (-not (Invoke-Sql "select 1 from sys.databases where name = N'$Source'")) { throw "Source database not found: $Source" }
if (Invoke-Sql "select 1 from sys.databases where name = N'$Target'") { throw "Target database already exists: $Target" }

$backupDir = @(Invoke-Sql "select cast(serverproperty('InstanceDefaultBackupPath') as nvarchar(400))")[0].TrimEnd('\')
$dataDir = @(Invoke-Sql "select cast(serverproperty('InstanceDefaultDataPath') as nvarchar(400))")[0].TrimEnd('\')
$logDir = @(Invoke-Sql "select cast(serverproperty('InstanceDefaultLogPath') as nvarchar(400))")[0].TrimEnd('\')
$bak = "$backupDir\${Source}_to_${Target}_$(Get-Date -Format yyyyMMddHHmmss).bak"

# type 1 = log file; numeric type avoids collation conflicts between sys.master_files columns.
$files = @(Invoke-Sql "SELECT name + N'|' + CAST(type AS nvarchar(3)) FROM sys.master_files WHERE database_id = DB_ID(N'$Source')")
if ($files.Count -lt 2) { throw "Unexpected file list for $Source" }
$sw = [Diagnostics.Stopwatch]::StartNew()
Invoke-Sql "BACKUP DATABASE [$Source] TO DISK=N'$bak' WITH COPY_ONLY, COMPRESSION, INIT, CHECKSUM" | Out-Null
try {
    $moves = foreach ($f in $files) {
        $name, $type = $f -split '\|'
        if ($type -eq '1') { "MOVE N'$name' TO N'$logDir\${Target}_$name.ldf'" } else { "MOVE N'$name' TO N'$dataDir\${Target}_$name.mdf'" }
    }
    Invoke-Sql "RESTORE DATABASE [$Target] FROM DISK=N'$bak' WITH $($moves -join ', '), CHECKSUM" | Out-Null
    # D365 databases (AxDB, the LCS bootstrap DB) come with AUTO_CLOSE ON. A copy used by an AOS must stay open:
    # with AUTO_CLOSE the long sync closes and reopens it, and a reopen under host memory pressure leaves it
    # RECOVERY_PENDING (seen on 2026-12-17: error 945 mid-sync).
    Invoke-Sql "ALTER DATABASE [$Target] SET AUTO_CLOSE OFF WITH NO_WAIT" | Out-Null
} finally {
    & sqlcmd -S $SqlServer -E -b -Q "EXEC master.sys.xp_delete_files N'$bak'" 2>$null | Out-Null
    if (Test-Path -LiteralPath $bak -ErrorAction SilentlyContinue) { Remove-Item -LiteralPath $bak -Force -ErrorAction SilentlyContinue }
}

if ($Login) {
    Invoke-Sql @"
IF USER_ID(N'$Login') IS NULL CREATE USER [$Login] FOR LOGIN [$Login];
ELSE ALTER USER [$Login] WITH LOGIN = [$Login];
IF IS_ROLEMEMBER(N'db_owner', N'$Login') <> 1 ALTER ROLE [db_owner] ADD MEMBER [$Login];
"@ $Target | Out-Null
}

[pscustomobject]@{
    Source = $Source; Target = $Target; Seconds = [int]$sw.Elapsed.TotalSeconds
    Platform = @(Invoke-Sql "if object_id('SchemaVersion') is not null select top 1 BuildVersion from SchemaVersion else select ''" $Target)[0]
}
