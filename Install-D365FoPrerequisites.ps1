[CmdletBinding()]
param(
    # Container engine to install when docker.exe is missing:
    #   DockerCE      Docker Engine as a Windows service (static binaries from download.docker.com). No Hyper-V,
    #                 no Docker Desktop subscription terms. Default.
    #   DockerDesktop Docker Desktop (needs Hyper-V; its subscription terms apply to larger companies).
    #   None          Do not install an engine.
    [ValidateSet('DockerCE', 'DockerDesktop', 'None')][string]$DockerEngine = 'DockerCE',
    [string]$DockerVersion = '29.10.2',
    # Install SQL Server 2022 Developer as the default instance when no local SQL Server is found.
    [switch]$InstallSqlServer,
    # Windows account that uses the helper: docker-users member and SQL Server sysadmin. Default: the account
    # that started this elevated session.
    [string]$User = "$env:USERDOMAIN\$env:USERNAME",
    # Hostname to map to 127.0.0.1 in the hosts file. Empty: leave the hosts file alone.
    [string]$Hostname = 'd365finance.ondocker.local',
    # You accept the license terms of what this run installs (SQL Server Developer, ODBC Driver 17, SQL Server
    # command-line utilities, Docker Desktop). Without it the script stops before those installers and lists them.
    [switch]$AcceptLicenses,
    # Show what would be done and change nothing (does not need elevation).
    [switch]$PlanOnly
)
# Installs and configures the host prerequisites of a standard Windows 11 Pro/Enterprise (24H2 or later) with no
# optional features enabled. Run elevated. Safe to run again: every step checks first and skips what is in place.
# Every installer comes from its vendor's official URL and is verified (Authenticode or published SHA256) before
# it runs. Not installed here (needs you): Visual Studio + UDE packages, 'az login', config.json,
# and trusting the TLS certificate (tools\Register-D365FoTls.ps1).
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
. (Join-Path $PSScriptRoot 'tools\D365Fo.Common.ps1')

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin -and -not $PlanOnly) { throw 'Run this script from an elevated PowerShell (Run as administrator), or pass -PlanOnly to see the plan.' }

$nt = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
if ($nt.EditionID -match 'Core|Home') { throw "Windows $($nt.EditionID) has no Windows containers. Use Windows 11 Pro, Enterprise or Education." }
if ([int]$nt.CurrentBuild -lt 26100) { throw "Windows build $($nt.CurrentBuild): 24H2 (26100) or later is required for process isolation with the ltsc2025 base image." }

$results = New-Object System.Collections.Generic.List[object]
$script:restart = $false
$script:needsLicense = @()
$work = Join-Path $env:TEMP ("d365fo-prereqs-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))

function Add-Result([string]$Item, [string]$Status, [string]$Detail) {
    $results.Add([pscustomobject][ordered]@{ Item = $Item; Status = $Status; Detail = $Detail })
    $color = @{ Done = 'Green'; Present = 'Gray'; Planned = 'Cyan'; Skipped = 'Yellow'; Restart = 'Yellow'; Failed = 'Red' }[$Status]
    Write-Host ('[{0,-7}] {1,-34} {2}' -f $Status, $Item, $Detail) -ForegroundColor $color
}
function Update-SessionPath {
    $env:Path = (@([Environment]::GetEnvironmentVariable('Path', 'Machine'), [Environment]::GetEnvironmentVariable('Path', 'User')) -join ';')
}
function Get-VerifiedFile([string]$Url, [string]$Name, [string]$Signer, [string]$Sha256Url) {
    # Each download goes to its own empty folder.
    $dir = Join-Path $work ([IO.Path]::GetFileNameWithoutExtension($Name))
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $path = Join-Path $dir $Name
    Invoke-WebRequest -Uri $Url -OutFile $path -UseBasicParsing
    if ($Signer) {
        $sig = Get-AuthenticodeSignature -LiteralPath $path
        if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch [regex]::Escape($Signer)) {
            throw "$Name is not signed by $Signer ($($sig.Status), $($sig.SignerCertificate.Subject))."
        }
    }
    if ($Sha256Url) {
        $expected = ((Invoke-WebRequest -Uri $Sha256Url -UseBasicParsing).Content -split '\s+')[0]
        if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $expected.ToUpperInvariant()) { throw "SHA256 mismatch for $Name." }
    }
    $path
}
function Invoke-Installer([string]$FilePath, [string[]]$Arguments, [string]$What) {
    $p = Start-Process -FilePath $FilePath -ArgumentList $Arguments -Wait -PassThru -WindowStyle Hidden
    if ($p.ExitCode -eq 3010) { $script:restart = $true; return }
    if ($p.ExitCode -ne 0) { throw "$What failed (exit $($p.ExitCode))." }
}
function Test-License([string]$What) {
    if ($AcceptLicenses) { return $true }
    $script:needsLicense += $What
    Add-Result $What 'Skipped' 'needs -AcceptLicenses (you accept its license terms)'
    $false
}

try {
    # ------------------------------------------------------------ 1. Windows features
    $wanted = @('Containers')
    $hasDesktop = Test-Path (Join-Path $env:ProgramFiles 'Docker\Docker\Docker Desktop.exe')
    if ($DockerEngine -eq 'DockerDesktop' -or $hasDesktop) { $wanted += 'Microsoft-Hyper-V' }
    foreach ($f in $wanted) {
        $state = (Get-CimInstance Win32_OptionalFeature -Filter "Name='$f'" -ErrorAction SilentlyContinue).InstallState
        if ($state -eq 1) { Add-Result "Feature $f" 'Present' 'enabled'; continue }
        if ($PlanOnly) { Add-Result "Feature $f" 'Planned' 'Enable-WindowsOptionalFeature (restart needed)'; continue }
        $r = Enable-WindowsOptionalFeature -Online -FeatureName $f -All -NoRestart
        if ($r.RestartNeeded) { $script:restart = $true; Add-Result "Feature $f" 'Restart' 'enabled; restart Windows' }
        else { Add-Result "Feature $f" 'Done' 'enabled' }
    }

    # ------------------------------------------------------------ 2. Container engine
    if (Get-Command docker -ErrorAction SilentlyContinue) {
        Add-Result 'Docker' 'Present' (Get-Command docker).Source
    } elseif ($DockerEngine -eq 'None') {
        Add-Result 'Docker' 'Skipped' '-DockerEngine None'
    } elseif ($DockerEngine -eq 'DockerCE') {
        $zipUrl = "https://download.docker.com/win/static/stable/x86_64/docker-$DockerVersion.zip"
        if ($PlanOnly) { Add-Result 'Docker Engine' 'Planned' "$zipUrl (SHA256 verified) -> $env:ProgramFiles\docker, service 'docker', group docker-users" }
        else {
            $zip = Get-VerifiedFile $zipUrl "docker-$DockerVersion.zip" $null "$zipUrl.sha256"
            Expand-Archive -LiteralPath $zip -DestinationPath $env:ProgramFiles -Force     # creates <ProgramFiles>\docker
            $dockerDir = Join-Path $env:ProgramFiles 'docker'
            $machinePath = [Environment]::GetEnvironmentVariable('Path', 'Machine')
            if (($machinePath -split ';') -notcontains $dockerDir) { [Environment]::SetEnvironmentVariable('Path', "$machinePath;$dockerDir", 'Machine') }
            # Non-admin access to the engine pipe through a local group.
            $config = Join-Path $env:ProgramData 'docker\config'
            New-Item -ItemType Directory -Force -Path $config | Out-Null
            $daemon = Join-Path $config 'daemon.json'
            $d = if (Test-Path $daemon) { Get-Content $daemon -Raw | ConvertFrom-Json } else { [pscustomobject]@{} }
            $d | Add-Member -NotePropertyName group -NotePropertyValue 'docker-users' -Force
            $d | ConvertTo-Json | Set-Content $daemon -Encoding ASCII
            if (-not (Get-Service docker -ErrorAction SilentlyContinue)) {
                & (Join-Path $dockerDir 'dockerd.exe') --register-service
                if ($LASTEXITCODE -ne 0) { throw 'dockerd --register-service failed.' }
            }
            Set-Service docker -StartupType Automatic
            Update-SessionPath
            Add-Result 'Docker Engine' 'Done' "docker $DockerVersion in $dockerDir (service starts after the restart if Containers was just enabled)"
        }
    } else {
        $url = 'https://desktop.docker.com/win/main/amd64/Docker%20Desktop%20Installer.exe'
        if ($PlanOnly) { Add-Result 'Docker Desktop' 'Planned' "$url (Authenticode: Docker Inc)" }
        elseif (Test-License 'Docker Desktop') {
            $exe = Get-VerifiedFile $url 'DockerDesktopInstaller.exe' 'Docker Inc'
            Invoke-Installer $exe @('install', '--quiet', '--accept-license', '--always-run-service') 'Docker Desktop'
            Add-Result 'Docker Desktop' 'Done' 'installed; start it and choose Switch to Windows containers'
        }
    }
    # docker-users: Docker Desktop creates it; for Docker Engine it is the group set in daemon.json.
    if ((Get-Service docker -ErrorAction SilentlyContinue) -or $hasDesktop -or $DockerEngine -ne 'None') {
        $member = Get-LocalGroupMember docker-users -ErrorAction SilentlyContinue | Where-Object Name -eq $User
        if ($member) { Add-Result 'docker-users' 'Present' $User }
        elseif ($PlanOnly) { Add-Result 'docker-users' 'Planned' "add $User" }
        else {
            if (-not (Get-LocalGroup docker-users -ErrorAction SilentlyContinue)) { New-LocalGroup docker-users -Description 'Access to the Docker engine' | Out-Null }
            Add-LocalGroupMember docker-users -Member $User
            Add-Result 'docker-users' 'Done' "$User added (sign out and in to apply)"
        }
    }
    if (-not $PlanOnly -and (Get-Service docker -ErrorAction SilentlyContinue) -and -not $script:restart -and -not $hasDesktop) {
        Start-Service docker -ErrorAction SilentlyContinue
    }

    # ------------------------------------------------------------ 3. Azure CLI
    if (Get-Command az -ErrorAction SilentlyContinue) { Add-Result 'Azure CLI' 'Present' (Get-Command az).Source }
    elseif ($PlanOnly) { Add-Result 'Azure CLI' 'Planned' 'https://aka.ms/installazurecliwindowsx64 (Authenticode: Microsoft Corporation)' }
    else {
        $msi = Get-VerifiedFile 'https://aka.ms/installazurecliwindowsx64' 'azure-cli.msi' 'Microsoft Corporation'
        Invoke-Installer msiexec.exe @('/i', "`"$msi`"", '/qn', '/norestart') 'Azure CLI'
        Update-SessionPath
        Add-Result 'Azure CLI' 'Done' 'installed (MIT license)'
    }

    # ------------------------------------------------------------ 4. SQL Server
    $instanceId = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL' -ErrorAction SilentlyContinue).MSSQLSERVER
    if (-not $instanceId) {
        if (-not $InstallSqlServer) {
            Add-Result 'SQL Server' 'Skipped' 'no default instance; pass -InstallSqlServer for SQL Server 2022 Developer, or install 2019/2022/2025 Developer yourself'
        } elseif ($PlanOnly) {
            Add-Result 'SQL Server 2022 Developer' 'Planned' "default instance, engine only, sysadmin $User, mixed mode, TCP 1433"
        } elseif (Test-License 'SQL Server 2022 Developer') {
            $ssei = Get-VerifiedFile 'https://go.microsoft.com/fwlink/p/?linkid=2215158' 'SQL2022-SSEI-Dev.exe' 'Microsoft Corporation'
            $media = Join-Path $work 'sql-media'
            Invoke-Installer $ssei @('/ACTION=Download', "/MEDIAPATH=`"$media`"", '/MEDIATYPE=CAB', '/QUIET') 'SQL Server media download'
            $box = Get-ChildItem $media -Filter 'SQLServer2022-DEV-x64-*.exe' | Select-Object -First 1
            $sig = Get-AuthenticodeSignature $box.FullName
            if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'Microsoft Corporation') { throw "$($box.Name) is not signed by Microsoft." }
            $extract = Join-Path $work 'sql-setup'
            Invoke-Installer $box.FullName @('/q', "/x:`"$extract`"") 'SQL Server media extraction'
            # sa gets a random password nobody keeps: the helper uses Windows authentication and its own SQL login.
            $sa = New-D365Password 24
            Invoke-Installer (Join-Path $extract 'setup.exe') @('/Q', '/ACTION=Install', '/FEATURES=SQLEngine', '/INSTANCENAME=MSSQLSERVER',
                "/SQLSYSADMINACCOUNTS=`"$User`"", '/SECURITYMODE=SQL', "/SAPWD=`"$sa`"", '/TCPENABLED=1', '/UPDATEENABLED=0',
                '/SQLSVCACCOUNT="NT Service\MSSQLSERVER"', '/IACCEPTSQLSERVERLICENSETERMS') 'SQL Server setup'
            $sa = $null
            $instanceId = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL').MSSQLSERVER
            Add-Result 'SQL Server 2022 Developer' 'Done' "default instance; sysadmin $User"
        }
    } else { Add-Result 'SQL Server' 'Present' "default instance ($instanceId)" }

    if ($instanceId) {
        $key = "HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\$instanceId\MSSQLServer"
        $changes = @()
        if ((Get-ItemProperty $key).LoginMode -ne 2) { $changes += 'mixed-mode authentication' }
        $tcpKey = "$key\SuperSocketNetLib\Tcp"
        $tcp = Get-ItemProperty $tcpKey -ErrorAction SilentlyContinue
        $ipAll = Get-ItemProperty "$tcpKey\IPAll" -ErrorAction SilentlyContinue
        if ($tcp.Enabled -ne 1) { $changes += 'TCP/IP enabled' }
        if ($ipAll.TcpPort -ne '1433' -or $ipAll.TcpDynamicPorts) { $changes += 'TCP port 1433' }
        if (-not $changes) { Add-Result 'SQL Server configuration' 'Present' 'mixed mode, TCP 1433' }
        elseif ($PlanOnly) { Add-Result 'SQL Server configuration' 'Planned' (($changes -join ', ') + '; restarts MSSQLSERVER') }
        else {
            Set-ItemProperty $key -Name LoginMode -Value 2
            Set-ItemProperty $tcpKey -Name Enabled -Value 1
            Set-ItemProperty "$tcpKey\IPAll" -Name TcpPort -Value '1433'
            Set-ItemProperty "$tcpKey\IPAll" -Name TcpDynamicPorts -Value ''
            Restart-Service MSSQLSERVER -Force
            Add-Result 'SQL Server configuration' 'Done' (($changes -join ', ') + '; service restarted')
        }

        # Containers reach SQL through the host address; allow 1433 from the container NAT range only.
        $ruleName = 'D365FinOps-DevOnDocker SQL Server from containers'
        if (Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue) { Add-Result 'Firewall TCP 1433' 'Present' $ruleName }
        elseif ($PlanOnly) { Add-Result 'Firewall TCP 1433' 'Planned' 'inbound TCP 1433 from 172.16.0.0/12 (container NAT)' }
        else {
            New-NetFirewallRule -DisplayName $ruleName -Direction Inbound -Protocol TCP -LocalPort 1433 -RemoteAddress '172.16.0.0/12' -Action Allow -Profile Any | Out-Null
            Add-Result 'Firewall TCP 1433' 'Done' 'inbound TCP 1433 from 172.16.0.0/12'
        }

        # sqlcmd (ODBC). Validated with sqlcmd 15 on ODBC Driver 17.
        Update-SessionPath
        if (Get-Command sqlcmd -ErrorAction SilentlyContinue) { Add-Result 'sqlcmd' 'Present' (Get-Command sqlcmd).Source }
        elseif ($PlanOnly) { Add-Result 'sqlcmd' 'Planned' 'ODBC Driver 17 + SQL Server command-line utilities 15 (Authenticode: Microsoft Corporation)' }
        elseif (Test-License 'ODBC Driver 17 and sqlcmd') {
            $odbc = Get-VerifiedFile 'https://go.microsoft.com/fwlink/?linkid=2388792' 'msodbcsql17.msi' 'Microsoft Corporation'
            Invoke-Installer msiexec.exe @('/i', "`"$odbc`"", '/qn', '/norestart', 'IACCEPTMSODBCSQLLICENSETERMS=YES') 'ODBC Driver 17'
            $tools = Get-VerifiedFile 'https://go.microsoft.com/fwlink/?linkid=2230791' 'MsSqlCmdLnUtils.msi' 'Microsoft Corporation'
            Invoke-Installer msiexec.exe @('/i', "`"$tools`"", '/qn', '/norestart', 'IACCEPTMSSQLCMDLNUTILSLICENSETERMS=YES') 'SQL Server command-line utilities'
            Update-SessionPath
            Add-Result 'sqlcmd' 'Done' 'ODBC Driver 17 + command-line utilities'
        }

        # Cap SQL Server memory only when it is unlimited (the default): an uncapped SQL takes the RAM the AOS
        # containers need and, under pressure, a database can end RECOVERY_PENDING mid-sync. An explicit value is kept.
        $memGb = [math]::Round((Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory / 1GB)
        $capMb = [math]::Max(4096, [math]::Min(12288, [int]($memGb * 1024 / 4)))
        if (-not (Get-Command sqlcmd -ErrorAction SilentlyContinue)) {
            Add-Result 'SQL Server max memory' $(if ($PlanOnly) { 'Planned' } else { 'Skipped' }) "cap at $capMb MB once sqlcmd is available"
        } else {
            $cur = @(& sqlcmd -S localhost -E -b -h -1 -W -Q "SET NOCOUNT ON; SELECT CAST(value_in_use AS nvarchar(16)) FROM sys.configurations WHERE name = N'max server memory (MB)'" 2>$null)
            $curMb = if ($cur -and $cur[0] -match '^\d+$') { [long]$cur[0] } else { 0 }
            if ($curMb -eq 0) { Add-Result 'SQL Server max memory' 'Skipped' 'could not read the current value' }
            elseif ($curMb -lt 2147483647) { Add-Result 'SQL Server max memory' 'Present' "$curMb MB (kept)" }
            elseif ($PlanOnly) { Add-Result 'SQL Server max memory' 'Planned' "unlimited -> $capMb MB" }
            else {
                & sqlcmd -S localhost -E -b -Q "EXEC sp_configure 'show advanced options',1; RECONFIGURE; EXEC sp_configure 'max server memory (MB)',$capMb; RECONFIGURE;" | Out-Null
                if ($LASTEXITCODE -ne 0) { Add-Result 'SQL Server max memory' 'Failed' 'sp_configure failed' }
                else { Add-Result 'SQL Server max memory' 'Done' "unlimited -> $capMb MB (no restart needed)" }
            }
        }
    }

    # ------------------------------------------------------------ 5. hosts entry
    if ($Hostname) {
        $hosts = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
        $present = Select-String -LiteralPath $hosts -Pattern ("^\s*127\.0\.0\.1\s+.*\b" + [regex]::Escape($Hostname) + "\b") -Quiet
        if ($present) { Add-Result "hosts $Hostname" 'Present' '127.0.0.1' }
        elseif ($PlanOnly) { Add-Result "hosts $Hostname" 'Planned' "add 127.0.0.1 $Hostname" }
        else {
            Add-Content -LiteralPath $hosts -Value "`r`n127.0.0.1 $Hostname # D365FinOps-DevOnDocker" -Encoding ASCII
            Add-Result "hosts $Hostname" 'Done' "127.0.0.1 $Hostname"
        }
    }
} catch {
    Add-Result 'Error' 'Failed' $_.Exception.Message
    throw
} finally {
    if (Test-Path $work) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
}

Write-Host ''
if ($script:needsLicense) { Write-Host ("Not installed until you accept their license terms (-AcceptLicenses): " + ($script:needsLicense -join ', ')) -ForegroundColor Yellow }
if ($script:restart) { Write-Host 'Restart Windows, then run this script again to finish (it skips what is done).' -ForegroundColor Yellow; return }
if ($PlanOnly) { Write-Host 'Plan only: nothing was changed.' -ForegroundColor Cyan; return }
Write-Host @"
Still yours to do (cannot be automated):
  1. Visual Studio 2022 + Power Platform Tools, and deploy the UDE packages of your Dataverse environment once.
  2. az login   (an account with LCS access; used for the official downloads)
  3. $(Get-D365Root)\config.json: lcsProjectId, aadTenantId, aadTenantGuid, aadApplicationId, adminPrincipal
  4. After the first instance: tools\Register-D365FoTls.ps1 -Hostname $Hostname
Then check everything (not elevated):  .\Test-D365FoPrerequisites.ps1 -Deep
"@
