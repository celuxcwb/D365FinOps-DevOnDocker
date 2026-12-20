[CmdletBinding()]
param(
    # HTTPS port to check. Default: httpsPort in config.json.
    [int]$HttpsPort,
    # Hostname to check (hosts entry, TLS trust). Default: hostname in config.json.
    [string]$Hostname,
    # Database the first instance will be copied from (checked when given).
    [string]$SourceDatabase,
    # Also start a throwaway container from the base image: process isolation and SQL from inside a container.
    [switch]$Deep,
    # Return the check objects instead of printing the report.
    [switch]$PassThru
)
# Checks everything the helper needs on the host and says how to fix what is missing. Changes nothing and
# does not need to run elevated. Exit code 1 when a required item fails.
# Install-D365FoPrerequisites.ps1 installs the parts that can be installed unattended.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
. (Join-Path $PSScriptRoot 'tools\D365Fo.Common.ps1')
$root = Get-D365Root
$config = Get-D365Config
if (-not $HttpsPort) { $HttpsPort = [int]$config.httpsPort }
if (-not $Hostname) { $Hostname = $config.hostname }

$checks = New-Object System.Collections.Generic.List[object]
function Add-Check([string]$Area, [string]$Item, [ValidateSet('Pass', 'Warn', 'Fail', 'Info')][string]$Status, [string]$Detail, [string]$Fix) {
    $checks.Add([pscustomobject][ordered]@{ Area = $Area; Item = $Item; Status = $Status; Detail = $Detail; Fix = $Fix })
}
function Get-Sql([string]$Query, [string]$Database = 'master') {
    $r = Invoke-D365Native sqlcmd @('-S', 'localhost', '-E', '-b', '-h', '-1', '-W', '-d', $Database, '-Q', "SET NOCOUNT ON; $Query")
    if ($r.ExitCode -ne 0) { return $null }
    @($r.Output | Where-Object { $_ -ne '' })
}

# ------------------------------------------------------------------ Windows
$nt = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
$build = [int]$nt.CurrentBuild
$os = "$($nt.EditionID) $($nt.DisplayVersion) (build $build.$($nt.UBR))"
if ($nt.EditionID -match 'Core|Home') {
    Add-Check 'Windows' 'Edition' 'Fail' $os 'Windows Home has no Windows containers. Use Windows 11 Pro, Enterprise or Education.'
} else { Add-Check 'Windows' 'Edition' 'Pass' $os }
if ($build -lt 26100) {
    Add-Check 'Windows' 'Build' 'Fail' "build $build" 'The base image is Windows Server 2025 (26100) and runs with process isolation: Windows 11 24H2 (26100) or later is required.'
} else { Add-Check 'Windows' 'Build' 'Pass' "build $build (process isolation with ltsc2025 images)" }
if ($env:PROCESSOR_ARCHITECTURE -ne 'AMD64') { Add-Check 'Windows' 'Architecture' 'Fail' $env:PROCESSOR_ARCHITECTURE 'x64 is required.' }
if ($PSVersionTable.PSEdition -ne 'Desktop') {
    Add-Check 'Windows' 'PowerShell' 'Warn' "PowerShell $($PSVersionTable.PSVersion) ($($PSVersionTable.PSEdition))" 'The scripts are tested in Windows PowerShell 5.1 (powershell.exe).'
} else { Add-Check 'Windows' 'PowerShell' 'Pass' "Windows PowerShell $($PSVersionTable.PSVersion)" }
$netfx = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full' -ErrorAction SilentlyContinue).Release
if ($netfx -ge 528040) { Add-Check 'Windows' '.NET Framework 4.8' 'Pass' "release $netfx" }
else { Add-Check 'Windows' '.NET Framework 4.8' 'Fail' "release $netfx" 'Install .NET Framework 4.8 or later (the X++ compiler needs it).' }

$memGb = [math]::Round((Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory / 1GB)
if ($memGb -lt 16) { Add-Check 'Hardware' 'Memory' 'Fail' "$memGb GB" 'At least 16 GB; 32 GB recommended (SQL Server + one AOS container + Visual Studio).' }
elseif ($memGb -lt 30) { Add-Check 'Hardware' 'Memory' 'Warn' "$memGb GB" '32 GB recommended; with 16 GB run one instance at a time and cap SQL Server memory.' }
else { Add-Check 'Hardware' 'Memory' 'Pass' "$memGb GB" }

# ------------------------------------------------------------------ Windows features
$features = @{}
Get-CimInstance Win32_OptionalFeature -ErrorAction SilentlyContinue | ForEach-Object { $features[$_.Name] = [int]$_.InstallState }
$dockerDesktop = Test-Path (Join-Path $env:ProgramFiles 'Docker\Docker\Docker Desktop.exe')
if ($features.Count -eq 0) {
    Add-Check 'Features' 'Containers' 'Warn' 'could not read Windows features' 'Run: Get-WindowsOptionalFeature -Online -FeatureName Containers (elevated).'
} else {
    if ($features['Containers'] -eq 1) { Add-Check 'Features' 'Containers' 'Pass' 'enabled' }
    else { Add-Check 'Features' 'Containers' 'Fail' 'not enabled' 'Install-D365FoPrerequisites.ps1 enables it (Enable-WindowsOptionalFeature -Online -FeatureName Containers -All), then restart.' }
    if ($dockerDesktop) {
        # Docker Desktop's Windows-containers mode needs Hyper-V even when the containers run with process isolation.
        if ($features['Microsoft-Hyper-V'] -eq 1) { Add-Check 'Features' 'Hyper-V (Docker Desktop)' 'Pass' 'enabled' }
        else { Add-Check 'Features' 'Hyper-V (Docker Desktop)' 'Fail' 'not enabled' 'Docker Desktop needs Microsoft-Hyper-V for Windows containers; enable it and restart (or use Docker Engine: Install-D365FoPrerequisites.ps1 -DockerEngine DockerCE).' }
    }
}

# ------------------------------------------------------------------ Docker
$dockerHost = $null
if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
    Add-Check 'Docker' 'Docker CLI' 'Fail' 'docker.exe not on PATH' 'Install-D365FoPrerequisites.ps1 installs Docker Engine (or install Docker Desktop yourself).'
} else {
    $flavor = if ($dockerDesktop) { 'Docker Desktop' } elseif (Get-Service docker -ErrorAction SilentlyContinue) { 'Docker Engine service' } else { 'unknown engine' }
    $dockerHost = Get-D365DockerHost
    if ($dockerHost) {
        $ver = (Invoke-D365Native docker @('--host', $dockerHost, 'version', '--format', '{{.Server.Version}}')).Output -join ''
        Add-Check 'Docker' 'Windows containers engine' 'Pass' "$flavor $ver at $dockerHost"
    } else {
        $fix = if ($dockerDesktop) { "Start Docker Desktop and switch to Windows containers (tray icon > Switch to Windows containers). If it runs, add yourself to the 'docker-users' group and sign out/in." }
               else { "Start the 'docker' service (Start-Service docker). Non-admin users need the group set in daemon.json (Install-D365FoPrerequisites.ps1 does this)." }
        Add-Check 'Docker' 'Windows containers engine' 'Fail' "$flavor installed, no Windows engine reachable" $fix
    }
    if ($dockerDesktop) {
        $settings = Join-Path $env:APPDATA 'Docker\settings-store.json'
        if (-not (Test-Path $settings)) { $settings = Join-Path $env:APPDATA 'Docker\settings.json' }
        $auto = if (Test-Path $settings) { (Get-Content $settings -Raw | ConvertFrom-Json).AutoStart } else { $null }
        if ($auto -eq $true) { Add-Check 'Docker' 'Start with Windows' 'Pass' 'Docker Desktop starts at sign-in' }
        else { Add-Check 'Docker' 'Start with Windows' 'Warn' 'Docker Desktop does not start at sign-in' 'After a restart nothing runs until Docker Desktop is started (Settings > General > Start Docker Desktop when you sign in).' }
    } elseif ($svc = Get-Service docker -ErrorAction SilentlyContinue) {
        if ($svc.StartType -eq 'Automatic') { Add-Check 'Docker' 'Start with Windows' 'Pass' 'docker service is Automatic' }
        else { Add-Check 'Docker' 'Start with Windows' 'Warn' "docker service is $($svc.StartType)" 'Set-Service docker -StartupType Automatic' }
    }
    if ($dockerHost) {
        $img = (Invoke-D365Native docker @('--host', $dockerHost, 'image', 'inspect', $config.image, '--format', '{{.Id}}')).Output -join ''
        if ($img) { Add-Check 'Docker' 'Base image' 'Pass' "$($config.image) ($($img.Substring(7, 12)))" }
        else { Add-Check 'Docker' 'Base image' 'Info' "$($config.image) not built yet" 'The first New-D365FoInstance builds it (images\base\Build-BaseImage.ps1; downloads Server Core, VC++, ODBC 17 and Node from official sources).' }
    }
}

# ------------------------------------------------------------------ Azure CLI
if (-not (Get-Command az -ErrorAction SilentlyContinue)) {
    Add-Check 'Azure CLI' 'az' 'Fail' 'not installed' 'Install-D365FoPrerequisites.ps1 installs it (winget Microsoft.AzureCLI).'
} else {
    $azv = try { (((Invoke-D365Native az @('version', '-o', 'json')).Output -join "`n") | ConvertFrom-Json).'azure-cli' } catch { '?' }
    Add-Check 'Azure CLI' 'az' 'Pass' "azure-cli $azv"
    $acct = Invoke-D365Native az @('account', 'show', '--query', 'tenantId', '-o', 'tsv')
    if ($acct.ExitCode -eq 0) { Add-Check 'Azure CLI' 'Signed in' 'Pass' 'az account show works' }
    else { Add-Check 'Azure CLI' 'Signed in' 'Fail' 'not signed in' "az login --allow-no-subscriptions (the account needs LCS access, not an Azure subscription; it is used for the official downloads only)." }
}

# ------------------------------------------------------------------ SQL Server
$sqlcmd = Get-Command sqlcmd -ErrorAction SilentlyContinue
if (-not $sqlcmd) {
    Add-Check 'SQL Server' 'sqlcmd' 'Fail' 'not on PATH' 'Install the SQL Server command-line utilities (installed with SQL Server; or Install-D365FoPrerequisites.ps1).'
} else {
    $odbc = $sqlcmd.Source -match '\\Client SDK\\ODBC\\'
    if ($odbc) { Add-Check 'SQL Server' 'sqlcmd' 'Pass' $sqlcmd.Source }
    else { Add-Check 'SQL Server' 'sqlcmd' 'Warn' $sqlcmd.Source 'Validated with the ODBC sqlcmd (Client SDK\ODBC\...\SQLCMD.EXE). The Go sqlcmd is not validated yet.' }
    $info = @(Get-Sql "SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS nvarchar(8)) + N'|' + CAST(SERVERPROPERTY('Edition') AS nvarchar(128)) + N'|' + CAST(SERVERPROPERTY('IsIntegratedSecurityOnly') AS nvarchar(2)) + N'|' + CAST(IS_SRVROLEMEMBER('sysadmin') AS nvarchar(2)) + N'|' + CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(32))")
    if (-not $info) {
        Add-Check 'SQL Server' 'Default instance' 'Fail' 'localhost not reachable with Windows authentication' 'Install SQL Server 2019/2022/2025 Developer as the default instance (MSSQLSERVER) with you as sysadmin (Install-D365FoPrerequisites.ps1 -InstallSqlServer).'
    } else {
        $p = $info[0].Split('|')
        $major = [int]$p[0]
        if ($major -lt 15) { Add-Check 'SQL Server' 'Version' 'Fail' "$($p[4]) $($p[1])" 'SQL Server 2019 (15) or later.' }
        elseif ($p[1] -match 'Express') { Add-Check 'SQL Server' 'Version' 'Fail' "$($p[4]) $($p[1])" 'Express is limited to 10 GB per database; a D365FO database is larger. Use Developer edition.' }
        else { Add-Check 'SQL Server' 'Version' 'Pass' "$($p[4]) $($p[1])" }
        if ($p[3] -eq '1') { Add-Check 'SQL Server' 'sysadmin' 'Pass' "$env:USERDOMAIN\$env:USERNAME" }
        else { Add-Check 'SQL Server' 'sysadmin' 'Fail' 'current user is not sysadmin' 'The helper creates a SQL login and copies databases: add your Windows account to the sysadmin role.' }
        if ($p[2] -eq '0') { Add-Check 'SQL Server' 'Mixed-mode authentication' 'Pass' 'SQL logins allowed' }
        else { Add-Check 'SQL Server' 'Mixed-mode authentication' 'Fail' 'Windows authentication only' 'Containers sign in with a SQL login: enable SQL Server and Windows Authentication mode and restart the service (Install-D365FoPrerequisites.ps1 does this).' }
        # Unlimited SQL memory competes with the AOS containers (process isolation shares host RAM). Under pressure
        # SQL fails buffer allocations and a database being reopened can end RECOVERY_PENDING mid-sync (2026-12-17).
        $maxMem = @(Get-Sql "SELECT CAST(value_in_use AS nvarchar(16)) FROM sys.configurations WHERE name = N'max server memory (MB)'")
        if ($maxMem) {
            $maxMb = [long]$maxMem[0]
            $capMb = [math]::Max(4096, [math]::Min(12288, [int]($memGb * 1024 / 4)))
            if ($maxMb -ge 2147483647 -or $maxMb -gt $memGb * 1024 * 0.6) {
                $current = if ($maxMb -ge 2147483647) { 'unlimited' } else { "$maxMb MB" }
                Add-Check 'SQL Server' 'Max server memory' 'Warn' $current "Cap SQL Server memory so the AOS containers keep RAM: EXEC sp_configure 'show advanced options',1; RECONFIGURE; EXEC sp_configure 'max server memory (MB)',$capMb; RECONFIGURE;"
            } else { Add-Check 'SQL Server' 'Max server memory' 'Pass' "$maxMb MB" }
        }
        $tcp = Get-NetTCPConnection -LocalPort 1433 -State Listen -ErrorAction SilentlyContinue | Where-Object { $_.LocalAddress -notin '127.0.0.1', '::1' }
        if ($tcp) { Add-Check 'SQL Server' 'TCP 1433' 'Pass' "listening on $((@($tcp.LocalAddress) | Select-Object -Unique) -join ', ')" }
        else { Add-Check 'SQL Server' 'TCP 1433' 'Fail' 'not listening on a non-loopback address' 'Containers reach SQL through the host IP: enable TCP/IP on port 1433 and restart the service (Install-D365FoPrerequisites.ps1 does this).' }
        if ($SourceDatabase) {
            $sv = @(Get-Sql "IF OBJECT_ID('SchemaVersion') IS NOT NULL SELECT TOP 1 BuildVersion FROM SchemaVersion" $SourceDatabase)
            if ($sv) { Add-Check 'SQL Server' "Source database $SourceDatabase" 'Pass' "platform $($sv[0])" }
            else { Add-Check 'SQL Server' "Source database $SourceDatabase" 'Fail' 'missing or not a D365FO database' 'Restore a D365FO database (e.g. a sandbox .bacpac imported with SqlPackage) on the local server.' }
        } else {
            Add-Check 'SQL Server' 'Source database' 'Info' 'official empty database' 'Without -SourceDatabase the helper downloads Microsoft''s empty database from the LCS Shared Asset Library (about 210 MB) and copies it per instance.'
        }
    }
}

# ------------------------------------------------------------------ UDE (unified developer experience)
$udeRoot = Join-Path $env:LOCALAPPDATA 'Microsoft\Dynamics365'
$udes = @(Get-ChildItem $udeRoot -Directory -ErrorAction SilentlyContinue | Where-Object {
    $_.Name -match '^10\.0\.\d+\.\d+$' -and (Test-Path (Join-Path $_.FullName 'PackagesLocalDirectory\bin\xppc.exe'))
})
if ($udes.Count -eq 0) {
    Add-Check 'UDE' 'Packages' 'Fail' "no PackagesLocalDirectory under $udeRoot" 'Install Visual Studio 2022 with the Power Platform Tools / Dynamics 365 FinOps extension and deploy the UDE packages of a Dataverse environment once. They are the application packages for the containers.'
} else {
    Add-Check 'UDE' 'Packages' 'Pass' (($udes | ForEach-Object Name) -join ', ')
    try { $active = & (Join-Path $PSScriptRoot 'tools\Resolve-D365FoVersion.ps1') 3>$null; Add-Check 'UDE' 'Active version' 'Pass' "$($active.Application) (platform $($active.Platform))" }
    catch { Add-Check 'UDE' 'Active version' 'Warn' $_.Exception.Message 'Pass -Version to New-D365FoInstance.ps1.' }
}

# ------------------------------------------------------------------ Storage
$rootDrive = [IO.Path]::GetPathRoot([IO.Path]::GetFullPath($root))
$udeDrive = [IO.Path]::GetPathRoot($env:LOCALAPPDATA)
$vol = Get-Volume -DriveLetter $rootDrive.Substring(0, 1) -ErrorAction SilentlyContinue
if ($rootDrive -ne $udeDrive) {
    Add-Check 'Storage' 'Same volume' 'Fail' "root $root on $rootDrive, UDE on $udeDrive" 'The version cache hard-links UDE files: keep D365FO_ROOT on the same volume as %LOCALAPPDATA%.'
} elseif ($vol -and $vol.FileSystem -ne 'NTFS') {
    Add-Check 'Storage' 'Same volume' 'Fail' "$rootDrive is $($vol.FileSystem)" 'Hard links need NTFS.'
} else { Add-Check 'Storage' 'Same volume' 'Pass' "$root and UDE on $rootDrive (NTFS)" }
if ($vol) {
    $freeGb = [math]::Round($vol.SizeRemaining / 1GB)
    if ($freeGb -lt 30) { Add-Check 'Storage' 'Free space' 'Fail' "$freeGb GB free on $rootDrive" 'Base image ~10 GB, ~2 GB per cached version (the rest is hard-linked to the UDE), ~4 GB for the empty database download, ~4 GB per instance (database + folder), plus room for the sync log.' }
    elseif ($freeGb -lt 80) { Add-Check 'Storage' 'Free space' 'Warn' "$freeGb GB free on $rootDrive" '80 GB or more recommended: base image ~10 GB, ~2 GB per cached version, ~4 GB per instance, plus room for the sync log and new UDE versions (~22 GB each).' }
    else { Add-Check 'Storage' 'Free space' 'Pass' "$freeGb GB free on $rootDrive" }
}

# ------------------------------------------------------------------ Configuration
$cfgPath = Join-Path $root 'config.json'
$missing = @('lcsProjectId', 'aadTenantId', 'aadTenantGuid', 'aadApplicationId', 'adminPrincipal') | Where-Object { -not $config.$_ }
if ($missing) { Add-Check 'Configuration' 'config.json' 'Fail' "missing: $($missing -join ', ')" "Fill them in $cfgPath$(if (-not (Test-Path -LiteralPath $cfgPath)) { ' (the file does not exist yet)' }): docs\entra-app-registration.md, sections 1 and 3, says where each value comes from." }
else { Add-Check 'Configuration' 'config.json' 'Pass' $cfgPath }

# ------------------------------------------------------------------ Network
$excluded = $null
foreach ($line in (Invoke-D365Native netsh.exe @('int', 'ipv4', 'show', 'excludedportrange', 'protocol=tcp')).Output) {
    if ($line -match '^\s*(\d+)\s+(\d+)' -and $HttpsPort -ge [int]$Matches[1] -and $HttpsPort -le [int]$Matches[2]) { $excluded = "$($Matches[1])-$($Matches[2])" }
}
$listener = Get-NetTCPConnection -LocalPort $HttpsPort -State Listen -ErrorAction SilentlyContinue
if ($excluded) { Add-Check 'Network' "Port $HttpsPort" 'Fail' "reserved by Windows ($excluded)" 'Choose another httpsPort (see netsh int ipv4 show excludedportrange protocol=tcp).' }
elseif ($listener) { Add-Check 'Network' "Port $HttpsPort" 'Warn' 'in use (an instance may already be running on it)' 'Use -HttpsPort for another instance.' }
else { Add-Check 'Network' "Port $HttpsPort" 'Pass' 'free' }
$resolved = try { @([Net.Dns]::GetHostAddresses($Hostname) | ForEach-Object IPAddressToString) } catch { @() }
if ($resolved -contains '127.0.0.1' -or $resolved -contains '::1') { Add-Check 'Network' "hosts: $Hostname" 'Pass' ($resolved -join ', ') }
else { Add-Check 'Network' "hosts: $Hostname" 'Warn' 'does not resolve to 127.0.0.1' "Add '127.0.0.1 $Hostname' to C:\Windows\System32\drivers\etc\hosts (elevated; Install-D365FoPrerequisites.ps1 does this)." }
$cer = Join-Path $root "Secrets\tls\$Hostname\tls.cer"
if (Test-Path $cer) {
    $tp = (New-Object Security.Cryptography.X509Certificates.X509Certificate2 $cer).Thumbprint
    if (Test-Path "Cert:\CurrentUser\Root\$tp") { Add-Check 'Network' 'TLS trust' 'Pass' "certificate $($tp.Substring(0, 8)) trusted" }
    else { Add-Check 'Network' 'TLS trust' 'Warn' "certificate $($tp.Substring(0, 8)) not trusted" "tools\Register-D365FoTls.ps1 -Hostname $Hostname (confirm the Windows prompt)." }
} else { Add-Check 'Network' 'TLS trust' 'Info' 'no certificate yet' 'Created by the first New-D365FoInstance; then run tools\Register-D365FoTls.ps1.' }

# Entra sign-in: every instance URL (hostname + port) must be a Web redirect URI of the app registration, or the
# sign-in ends with AADSTS50011. Read-only; skipped when az is not signed in or the app cannot be read.
if ($config.aadApplicationId -and $acct -and $acct.ExitCode -eq 0) {
    $ru = Invoke-D365Native az @('ad', 'app', 'show', '--id', $config.aadApplicationId, '--query', 'web.redirectUris', '-o', 'json')
    $uris = if ($ru.ExitCode -eq 0) { try { @((($ru.Output -join "`n") | ConvertFrom-Json)) } catch { $null } } else { $null }
    $base = "https://${Hostname}:$HttpsPort"
    if ($null -eq $uris) {
        Add-Check 'Entra' 'Redirect URIs' 'Info' 'could not read the app registration' "Make sure $base/ and $base/oauth are Web redirect URIs of the app (docs\entra-app-registration.md)."
    } else {
        $missing = @("$base/", "$base/oauth") | Where-Object { $uris -notcontains $_ }
        if ($missing) { Add-Check 'Entra' 'Redirect URIs' 'Warn' "missing $($missing -join ', ')" "Add them as Web redirect URIs (docs\entra-app-registration.md has the command); without them sign-in fails with AADSTS50011." }
        else { Add-Check 'Entra' 'Redirect URIs' 'Pass' "$base/ and /oauth registered" }
    }
}

# ------------------------------------------------------------------ Deep checks (start a throwaway container)
if ($Deep) {
    if (-not $dockerHost) { Add-Check 'Deep' 'Process isolation' 'Fail' 'no Windows engine' 'Fix the Docker checks first.' }
    elseif (-not ((Invoke-D365Native docker @('--host', $dockerHost, 'image', 'inspect', $config.image)).ExitCode -eq 0)) {
        Add-Check 'Deep' 'Process isolation' 'Info' 'base image not built yet' 'Run again after the base image exists.'
    } else {
        $hostIp = (Get-NetRoute -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue | Sort-Object RouteMetric | Select-Object -First 1 |
            ForEach-Object { Get-NetIPAddress -InterfaceIndex $_.InterfaceIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue } | Select-Object -First 1).IPAddress
        $probe = "if ((New-Object Net.Sockets.TcpClient).ConnectAsync('$hostIp',1433).Wait(5000)) { 'sql-ok' } else { 'sql-unreachable' }"
        $r = Invoke-D365Native docker @('--host', $dockerHost, 'run', '--rm', '--isolation', 'process', $config.image, 'powershell', '-NoProfile', '-Command', $probe)
        $text = ($r.Output -join ' ')
        if ($r.ExitCode -ne 0 -and -not $text) { Add-Check 'Deep' 'Process isolation' 'Fail' "docker run --isolation process failed (exit $($r.ExitCode))" 'The host build must match the image family (26100). Check docker run output by hand.' }
        else {
            Add-Check 'Deep' 'Process isolation' 'Pass' 'container started'
            if ($text -match 'sql-ok') { Add-Check 'Deep' 'SQL from a container' 'Pass' "$hostIp`:1433 reachable" }
            else { Add-Check 'Deep' 'SQL from a container' 'Fail' "$hostIp`:1433 not reachable from a container" 'Allow inbound TCP 1433 from the container network (Install-D365FoPrerequisites.ps1 adds a firewall rule).' }
        }
    }
}

# ------------------------------------------------------------------ Report
$fail = @($checks | Where-Object Status -eq 'Fail').Count
$warn = @($checks | Where-Object Status -eq 'Warn').Count
if ($PassThru) { return $checks }
foreach ($c in $checks) {
    $color = @{ Pass = 'Green'; Warn = 'Yellow'; Fail = 'Red'; Info = 'Gray' }[$c.Status]
    Write-Host ('[{0,-4}] {1,-13} {2,-28} {3}' -f $c.Status.ToUpper(), $c.Area, $c.Item, $c.Detail) -ForegroundColor $color
    if ($c.Status -in 'Fail', 'Warn' -and $c.Fix) { Write-Host ('       -> {0}' -f $c.Fix) -ForegroundColor DarkGray }
}
Write-Host ''
if ($fail) { Write-Host "$fail required item(s) missing, $warn warning(s)." -ForegroundColor Red; exit 1 }
Write-Host "Ready: all required items present ($warn warning(s))." -ForegroundColor Green
