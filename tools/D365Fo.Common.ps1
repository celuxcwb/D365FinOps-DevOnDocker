# Shared helpers: step status, action history (JSON lines), tokens and local configuration.
# Dot-source it: . (Join-Path $PSScriptRoot 'D365Fo.Common.ps1')
# Nothing here writes secrets: tokens stay in memory, SAS URLs are never logged.

if (-not (Test-Path variable:global:D365Run)) { $global:D365Run = $null }

function Get-D365Root {
    if ($env:D365FO_ROOT) { $env:D365FO_ROOT } else { 'C:\D365Finops' }
}

function Invoke-D365Native {
    # Runs a native command without letting its stderr turn into a terminating error under
    # $ErrorActionPreference = 'Stop' (Windows PowerShell 5.1). Returns the stdout lines and the exit code.
    param([Parameter(Mandatory)][string]$FilePath, [string[]]$Arguments = @())
    $eap = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try {
        $out = @(& $FilePath @Arguments 2>$null)
        [pscustomobject]@{ Output = $out; ExitCode = $LASTEXITCODE }
    } catch {
        [pscustomobject]@{ Output = @(); ExitCode = -1 }
    } finally { $ErrorActionPreference = $eap }
}

function Get-D365DockerHost {
    # The Windows-containers engine endpoint. Docker Desktop exposes it at docker_engine_windows (whatever mode the
    # default context is in); Docker Engine (dockerd as a service) at docker_engine. DOCKER_HOST wins when set.
    if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { return $null }
    $candidates = @($env:DOCKER_HOST, 'npipe:////./pipe/docker_engine_windows', 'npipe:////./pipe/docker_engine') | Where-Object { $_ } | Select-Object -Unique
    foreach ($h in $candidates) {
        $r = Invoke-D365Native docker @('--host', $h, 'version', '--format', '{{.Server.Os}}')
        if ($r.ExitCode -eq 0 -and ($r.Output -join '').Trim() -eq 'windows') { return $h }
    }
    $null
}

function Get-D365Config {
    # Local, per-machine settings (never committed): <root>\config.json
    $path = Join-Path (Get-D365Root) 'config.json'
    $cfg = if (Test-Path -LiteralPath $path) { Get-Content -LiteralPath $path -Raw | ConvertFrom-Json } else { [pscustomobject]@{} }
    $defaults = [ordered]@{
        lcsProjectId = $null; dataverseUrl = $null
        aadTenantId = $null; aadTenantGuid = $null; aadApplicationId = $null; adminPrincipal = $null
        image = 'd365fo-base:ltsc2025-26100.33828-r2'
        hostname = 'd365finance.ondocker.local'; httpsPort = 18443
        sqlLogin = 'd365docker'; batch = 'Enabled'
        moduleExclusion = '^ATL|Tests?$|^DemoData|FormAdaptor$|^FleetManagement|^CommunityDrivenEngineering'
    }
    foreach ($k in $defaults.Keys) {
        if (-not ($cfg.PSObject.Properties.Name -contains $k) -or $null -eq $cfg.$k) {
            $cfg | Add-Member -NotePropertyName $k -NotePropertyValue $defaults[$k] -Force
        }
    }
    $cfg
}

function Start-D365Run {
    param([Parameter(Mandatory)][string]$Operation, [int]$Total, [string[]]$HistoryPath, [string]$StatusPath, [hashtable]$Context)
    $global:D365Run = [ordered]@{
        id = [guid]::NewGuid().ToString('N').Substring(0, 12); operation = $Operation; total = $Total; index = 0
        started = Get-Date; step = $null; stepStarted = $null
        history = @($HistoryPath | Where-Object { $_ }); status = $StatusPath
    }
    Write-Host ''
    Write-Host ("== {0}  (run {1})" -f $Operation, $global:D365Run.id) -ForegroundColor Cyan
    Add-D365History -Step 'run' -Status 'started' -Data $Context
}

function Add-D365HistoryPath([string]$Path) {
    if ($global:D365Run -and $Path -and $global:D365Run.history -notcontains $Path) { $global:D365Run.history += $Path }
}

function Add-D365History {
    param([string]$Step, [string]$Status, [object]$Data, [double]$Seconds = -1)
    if (-not $global:D365Run) { return }
    $line = [ordered]@{
        utc = [DateTime]::UtcNow.ToString('o'); run = $global:D365Run.id; operation = $global:D365Run.operation
        step = $Step; status = $Status
    }
    if ($Seconds -ge 0) { $line.seconds = [math]::Round($Seconds, 1) }
    if ($Data) { $line.data = $Data }
    $json = $line | ConvertTo-Json -Depth 6 -Compress
    foreach ($p in $global:D365Run.history) {
        New-Item -ItemType Directory -Force -Path (Split-Path $p) | Out-Null
        for ($i = 0; $i -lt 10; $i++) {
            try { [IO.File]::AppendAllText($p, $json + [Environment]::NewLine, [Text.UTF8Encoding]::new($false)); break }
            catch { if ($i -eq 9) { Write-Warning "History not written to ${p}: $($_.Exception.Message)" } else { Start-Sleep -Milliseconds 200 } }
        }
    }
}

function Write-D365Status([string]$State, [string]$Message) {
    if (-not $global:D365Run -or -not $global:D365Run.status) { return }
    [ordered]@{
        run = $global:D365Run.id; operation = $global:D365Run.operation; state = $State
        step = $global:D365Run.step; index = $global:D365Run.index; total = $global:D365Run.total
        message = $Message; updatedUtc = [DateTime]::UtcNow.ToString('o')
    } | ConvertTo-Json | ForEach-Object {
        # Status is informational: write atomically, retry briefly, never fail the run because of it.
        $tmp = "$($global:D365Run.status).$PID.tmp"
        for ($i = 0; $i -lt 5; $i++) {
            try {
                [IO.File]::WriteAllText($tmp, $_, [Text.UTF8Encoding]::new($false))
                [IO.File]::Copy($tmp, $global:D365Run.status, $true); [IO.File]::Delete($tmp); return
            } catch { Start-Sleep -Milliseconds 200 }
        }
        Remove-Item -LiteralPath $tmp -ErrorAction SilentlyContinue
    }
}

function Write-D365Step([Parameter(Mandatory)][string]$Title) {
    $global:D365Run.index++
    $global:D365Run.step = $Title
    $global:D365Run.stepStarted = Get-Date
    Write-Host ("[{0}/{1}] {2:HH:mm:ss} {3}" -f $global:D365Run.index, $global:D365Run.total, (Get-Date), $Title) -ForegroundColor White
    Write-D365Status 'running' $Title
    Add-D365History -Step $Title -Status 'started'
}

function Write-D365Info([string]$Message) {
    Write-Host "      $Message" -ForegroundColor Gray
    Write-D365Status 'running' $Message
}

function Complete-D365Step([string]$Result, [object]$Data, [switch]$Skipped) {
    $secs = ((Get-Date) - $global:D365Run.stepStarted).TotalSeconds
    $status = if ($Skipped) { 'skipped' } else { 'ok' }
    Write-Host ("      {0} ({1}s) {2}" -f $status, [int]$secs, $Result) -ForegroundColor Green
    Add-D365History -Step $global:D365Run.step -Status $status -Seconds $secs -Data ([ordered]@{ result = $Result; detail = $Data })
}

function Stop-D365Run([string]$Status, [string]$Message, [object]$Data) {
    if (-not $global:D365Run) { return }
    $secs = ((Get-Date) - $global:D365Run.started).TotalSeconds
    if ($Status -eq 'failed' -and $global:D365Run.step) {
        Add-D365History -Step $global:D365Run.step -Status 'failed' -Data ([ordered]@{ error = $Message })
    }
    Add-D365History -Step 'run' -Status $Status -Seconds $secs -Data $Data
    Write-D365Status $Status $Message
    $color = if ($Status -eq 'ok') { 'Cyan' } else { 'Red' }
    Write-Host ("== {0} in {1:N0} min: {2}" -f $Status, ($secs / 60), $Message) -ForegroundColor $color
}

function Get-D365AzToken([Parameter(Mandatory)][string]$Resource) {
    $token = (& az account get-access-token --resource $Resource --query accessToken -o tsv 2>$null)
    if ($LASTEXITCODE -ne 0 -or -not $token) { throw "No Azure CLI token for $Resource. Run 'az login' with an account that has access." }
    $token
}

function New-D365Password([int]$Bytes = 32) {
    $b = [byte[]]::new($Bytes)
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($b) } finally { $rng.Dispose() }
    [Convert]::ToBase64String($b)
}

function Protect-D365Path([Parameter(Mandatory)][string]$Path) {
    # Explicit ACL on the folder only; children are reset to inherit it. Applying /inheritance:r with /T to
    # files left some of them with an empty DACL (unreadable even by the owner).
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    & icacls.exe $Path /inheritance:r /grant:r "*${sid}:(OI)(CI)F" '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' /Q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls failed for $Path" }
    if (Get-ChildItem -LiteralPath $Path -Force | Select-Object -First 1) {
        & icacls.exe (Join-Path $Path '*') /reset /T /C /Q | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "icacls /reset failed under $Path" }
    }
    Get-ChildItem -LiteralPath $Path -Recurse -File -Force | ForEach-Object {
        try { [IO.File]::OpenRead($_.FullName).Dispose() } catch { throw "Secret file not readable after ACL update: $($_.FullName)" }
    }
}

if (-not ('D365Fo.Native' -as [type])) {
    Add-Type -Namespace D365Fo -Name Native -MemberDefinition @'
[DllImport("kernel32.dll", SetLastError=true, CharSet=CharSet.Unicode)]
public static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr sa);
'@
}

function New-D365HardLink([string]$Link, [string]$Existing) {
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Link)) | Out-Null
    if (-not [D365Fo.Native]::CreateHardLink("\\?\$Link", "\\?\$Existing", [IntPtr]::Zero)) {
        throw "CreateHardLink failed ($([Runtime.InteropServices.Marshal]::GetLastWin32Error())): $Link"
    }
}
