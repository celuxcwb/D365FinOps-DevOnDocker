# Fast checks for the parts of the helper that failed in end-to-end runs. No Docker, no downloads.
# Uses the local SQL Server (Windows auth) for the database copy test; creates and drops D365Exp_PesterTest_* and D365Exp_PesterBanner_* only.
# Pester 3.4 syntax (the version shipped with Windows). Run: Invoke-Pester .\tests
$root = Split-Path $PSScriptRoot -Parent
$tools = Join-Path $root 'tools'
$runtime = Join-Path $root 'runtime'
. (Join-Path $tools 'D365Fo.Common.ps1')
. (Join-Path $runtime 'D365Fo.FileLinks.ps1')

function New-TestDir([string]$Name) {
    # Under the helper root, like real instances (filters on the profile temp folder can block hard links).
    $d =Join-Path (Get-D365Root) "_tests\$Name-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
    New-Item -ItemType Directory -Force -Path $d | Out-Null
    $d
}
function Invoke-TestSql([string]$Query, [string]$Database = 'master') {
    $out = & sqlcmd -S localhost -E -b -h -1 -W -d $Database -Q "SET NOCOUNT ON; $Query" 2>&1
    if ($LASTEXITCODE -ne 0) { throw "SQL failed: $($out -join ' ')" }
    @($out | Where-Object { $_ -and $_ -notmatch '^\s*$' })
}

Describe 'Scripts' {
    It 'parse without errors' {
        $errors = foreach ($f in Get-ChildItem $root -Recurse -Filter *.ps1) {
            $e = $null; [void][Management.Automation.Language.Parser]::ParseFile($f.FullName, [ref]$null, [ref]$e)
            $e | ForEach-Object { "$($f.Name): $($_.Message)" }
        }
        ($errors -join "`n") | Should BeNullOrEmpty
    }
}

Describe 'Protect-D365Path' {
    $dir = New-TestDir 'acl'
    New-Item -ItemType Directory -Path "$dir\sub" | Out-Null
    'a' | Set-Content "$dir\a.json"; 'b' | Set-Content "$dir\sub\b.pfx"

    It 'keeps every file readable by the current user' {
        Protect-D365Path $dir
        Get-ChildItem $dir -Recurse -File | ForEach-Object { { [IO.File]::OpenRead($_.FullName).Dispose() } | Should Not Throw }
    }
    It 'stays readable when re-applied after new files are added' {
        'c' | Set-Content "$dir\c.json"
        Protect-D365Path $dir
        (Get-Content "$dir\c.json") | Should Be 'c'
    }
    It 'removes inheritance and grants only owner, SYSTEM and Administrators' {
        $acl = Get-Acl $dir
        $acl.AreAccessRulesProtected | Should Be $true
        $sids = $acl.Access | ForEach-Object { $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value } | Sort-Object -Unique
        $expected = @([Security.Principal.WindowsIdentity]::GetCurrent().User.Value, 'S-1-5-18', 'S-1-5-32-544') | Sort-Object
        ($sids -join ',') | Should Be ($expected -join ',')
    }
    It 'gives no file an empty DACL' {
        Get-ChildItem $dir -Recurse -File | ForEach-Object { (Get-Acl $_.FullName).Access.Count | Should BeGreaterThan 0 }
    }
    Remove-Item $dir -Recurse -Force
}

Describe 'New-InstanceWebRoot / Test-InstanceWebRoot' {
    $src = New-TestDir 'webroot-src'; $dst = Join-Path (Split-Path $src) "webroot-dst-$([guid]::NewGuid().ToString('N').Substring(0, 6))"
    New-Item -ItemType Directory -Path "$src\bin", "$src\Resources\Scripts" | Out-Null
    'kernel' | Set-Content "$src\bin\AOSKernel.dll"; 'lib' | Set-Content "$src\bin\Other.dll"
    '<configuration/>' | Set-Content "$src\web.config"; '<x/>' | Set-Content "$src\bin\Batch.exe.config"
    'js' | Set-Content "$src\Resources\Scripts\a.js"

    $r = & (Join-Path $runtime 'New-InstanceWebRoot.ps1') -Source $src -Destination $dst
    It 'hard-links every file and makes configs private copies' {
        $r.HardLinks | Should Be 5
        $r.PrivateCopies | Should Be 2
        [D365Fo.FileLinks]::Count("$dst\bin\Other.dll") | Should Be 2
        [D365Fo.FileLinks]::Count("$dst\web.config") | Should Be 1
    }
    It 'never lets a config write reach the source' {
        '<changed/>' | Set-Content "$dst\web.config"
        (Get-Content "$src\web.config") | Should Be '<configuration/>'
    }
    It 'passes the safety gate' {
        { & (Join-Path $runtime 'Test-InstanceWebRoot.ps1') -WebRoot $dst } | Should Not Throw
    }
    It 'fails the safety gate when a config is shared, and -ResetConfigs repairs it' {
        Remove-Item "$dst\web.config"; [D365Fo.FileLinks]::Create("$dst\web.config", "$src\web.config")
        { & (Join-Path $runtime 'Test-InstanceWebRoot.ps1') -WebRoot $dst } | Should Throw
        & (Join-Path $runtime 'New-InstanceWebRoot.ps1') -Source $src -Destination $dst -ResetConfigs | Out-Null
        { & (Join-Path $runtime 'Test-InstanceWebRoot.ps1') -WebRoot $dst } | Should Not Throw
    }
    Remove-Item $dst, $src -Recurse -Force
}

Describe 'Resolve-D365FoVersion' {
    $ude = "$env:LOCALAPPDATA\Microsoft\Dynamics365"
    $installed = Get-ChildItem $ude -Directory | Where-Object { $_.Name -match '^10\.0\.\d+\.\d+$' -and (Test-Path "$($_.FullName)\PackagesLocalDirectory\bin\xppc.exe") }
    foreach ($v in $installed) {
        It "resolves installed UDE $($v.Name) to a 7.0 platform" {
            $r = & (Join-Path $tools 'Resolve-D365FoVersion.ps1') -Version $v.Name
            $r.Application | Should Be $v.Name
            $r.Platform | Should Match '^7\.0\.\d+\.\d+$'
            $r.Train | Should Be ($v.Name -replace '\.\d+$', '')
        }
    }
    It 'rejects a malformed version' { { & (Join-Path $tools 'Resolve-D365FoVersion.ps1') -Version '10.0.x' } | Should Throw }
    It 'explains a version whose UDE packages are not installed' {
        { & (Join-Path $tools 'Resolve-D365FoVersion.ps1') -Version '10.0.1.1' } | Should Throw 'not installed'
    }
}

Describe 'D365Fo.FileLinks' {
    It 'throws instead of guessing when a file cannot be opened' {
        { [D365Fo.FileLinks]::Count('C:\does-not-exist\x.config') } | Should Throw
    }
}

Describe 'Run status and history' {
    $dir = New-TestDir 'run'
    It 'keeps running when status.json is locked and writes valid JSON lines' {
        Start-D365Run -Operation 'pester' -Total 1 -HistoryPath "$dir\history.jsonl" -StatusPath "$dir\status.json" 6>$null
        $lock = [IO.File]::Open("$dir\status.json", 'OpenOrCreate', 'ReadWrite', 'None')
        try { { Write-D365Status 'running' 'locked' } | Should Not Throw } finally { $lock.Dispose() }
        Write-D365Step 'step' 6>$null; Complete-D365Step 'done' 6>$null; Stop-D365Run 'ok' 'fine' 6>$null
        $lines = Get-Content "$dir\history.jsonl" | ForEach-Object { $_ | ConvertFrom-Json }
        $lines.Count | Should Be 4
        ($lines | Select-Object -Last 1).status | Should Be 'ok'
        (Get-Content "$dir\status.json" -Raw | ConvertFrom-Json).state | Should Be 'ok'
        $global:D365Run = $null
    }
    Remove-Item $dir -Recurse -Force
}

Describe 'Resume checkpoints' {
    . (Join-Path $tools 'D365Fo.Checkpoint.ps1')
    $dir = New-TestDir 'checkpoint'
    $path = "$dir\instance\checkpoint.json"

    It 'starts empty, saves steps and reads them back after a restart' {
        $cp = Read-D365Checkpoint $path
        $cp.steps.Count | Should Be 0
        $inputs = [ordered]@{ httpsPort = 23450; customModels = @('A', 'B') }
        Save-D365Checkpoint $path $cp 'container' ([ordered]@{ id = 'abc123'; inputs = $inputs; completed = $true })
        Save-D365Checkpoint $path $cp 'models' ([ordered]@{ key = 'k'; built = @([ordered]@{ module = 'A' }); completed = $true })
        $again = Read-D365Checkpoint $path
        $again.steps['container'].id | Should Be 'abc123'
        $again.steps['models'].built[0].module | Should Be 'A'
        @(Get-ChildItem $dir -Recurse -Filter '*.tmp').Count | Should Be 0
    }
    It 'forgets a step saved without data' {
        $cp = Read-D365Checkpoint $path
        Save-D365Checkpoint $path $cp 'models' $null
        (Read-D365Checkpoint $path).steps.Contains('models') | Should Be $false
    }
    It 'ignores an unreadable file' {
        'not json' | Set-Content $path
        (Read-D365Checkpoint $path 3>$null).steps.Count | Should Be 0
    }
    It 'fingerprints inputs regardless of key order and names what changed' {
        $a = [ordered]@{ hostname = 'h'; httpsPort = 1; customModels = @('A') }
        $b = [ordered]@{ customModels = @('A'); httpsPort = 1; hostname = 'h' }
        Get-D365Fingerprint $a | Should Be (Get-D365Fingerprint $b)
        $b.httpsPort = 2
        Get-D365Fingerprint $a | Should Not Be (Get-D365Fingerprint $b)
        $recorded = [pscustomobject]@{ hostname = 'h'; httpsPort = 1; customModels = @('A') }
        @(Compare-D365Input $recorded $b) | Should Be @('httpsPort 1 -> 2')
    }
    It 'changes the folder hash when a file is added or edited, not when nothing changes' {
        New-Item -ItemType Directory -Path "$dir\src\Sub" -Force | Out-Null
        'x' | Set-Content "$dir\src\Sub\a.xml"
        $h1 = Get-D365FolderHash "$dir\src"
        Get-D365FolderHash "$dir\src" | Should Be $h1
        'y' | Set-Content "$dir\src\b.xml"
        $h2 = Get-D365FolderHash "$dir\src"
        $h2 | Should Not Be $h1
        (Get-Item "$dir\src\Sub\a.xml").LastWriteTimeUtc = (Get-Date).AddMinutes(-5).ToUniversalTime()
        Get-D365FolderHash "$dir\src" | Should Not Be $h2
        Get-D365FolderHash "$dir\missing" | Should Be ''
    }
    Remove-Item $dir -Recurse -Force
}

Describe 'Get-D365FoInstance / Remove-D365FoInstance' {
    # A fake root with descriptors only: nothing here exists in Docker or SQL Server.
    $fake = New-TestDir 'instances'
    $saved = $env:D365FO_ROOT
    $env:D365FO_ROOT = $fake
    function New-FakeInstance($n, $db) {
        New-Item -ItemType Directory -Path "$fake\Instances\$n\instance" -Force | Out-Null
        [ordered]@{ container = "d365fo-pester-$n"; database = $db; storageVolume = "d365fo-pester-$n-storage"
            hostname = 'pester.ondocker.local'; httpsPort = 1; application = '10.0.1.1'; platform = '7.0.1.1'
            createdUtc = '2026-01-01T00:00:00Z' } | ConvertTo-Json | Set-Content "$fake\Instances\$n\instance\deployment.json"
    }
    New-FakeInstance 'pa' 'D365Exp_PesterShared'
    New-FakeInstance 'pb' 'D365Exp_PesterShared'
    New-FakeInstance 'pc' 'AxDB'
    New-FakeInstance 'pd' 'D365Exp_PesterOwn'
    New-Item -ItemType Directory -Path "$fake\Instances\not-an-instance" -Force | Out-Null

    It 'lists only folders with a deployment descriptor' {
        $list = @(& (Join-Path $tools 'Get-D365FoInstance.ps1'))
        ($list.Name -join ',') | Should Be 'pa,pb,pc,pd'
        ($list | Where-Object Name -eq 'pd').Url | Should Be 'https://pester.ondocker.local:1/'
        @(& (Join-Path $tools 'Get-D365FoInstance.ps1') -Name 'p[ab]').Count | Should Be 2
    }
    It 'keeps a database another instance uses, and never one outside D365Exp_*' {
        $shared = & (Join-Path $tools 'Remove-D365FoInstance.ps1') -Name pa -WhatIf 6>&1 | Out-String -Width 500
        $shared | Should Match 'D365Exp_PesterShared would be kept \(also used by pb\)'
        $shared | Should Match 'covers: container d365fo-pester-pa, volume d365fo-pester-pa-storage, folder'
        & (Join-Path $tools 'Remove-D365FoInstance.ps1') -Name pc -WhatIf 6>&1 | Out-String -Width 500 | Should Match 'AxDB would be kept \(not a D365Exp_\* database\)'
        & (Join-Path $tools 'Remove-D365FoInstance.ps1') -Name pd -WhatIf 6>&1 | Out-String -Width 500 | Should Match 'database D365Exp_PesterOwn'
        Test-Path "$fake\Instances\pa" | Should Be $true
    }
    It 'refuses a name that is not an instance' {
        { & (Join-Path $tools 'Remove-D365FoInstance.ps1') -Name not-an-instance -WhatIf } | Should Throw
    }
    $env:D365FO_ROOT = $saved
    Remove-Item $fake -Recurse -Force
}

Describe 'PowerShell module' {
    $psd1 = Join-Path $root 'D365FinOps.DevOnDocker.psd1'
    It 'has a valid manifest that PowerShellGet 1.0 can install (no Prerelease tag)' {
        $m = Test-ModuleManifest $psd1
        $m.Version.Major | Should Be 0
        $m.PrivateData.PSData.ContainsKey('Prerelease') | Should Be $false
    }
    It 'exports every manifest function, each with the parameters of its script' {
        $out = powershell.exe -NoProfile -Command "Import-Module '$psd1' -ErrorAction Stop; `$mod = Get-Module D365FinOps.DevOnDocker; foreach (`$c in Get-Command -Module D365FinOps.DevOnDocker) { if (`$c.Name -eq 'Get-D365FoHelperPath') { continue }; `$s = `$mod.Invoke({ param(`$n) `$commands[`$n][0] }, `$c.Name); `$sp = (Get-Command (Join-Path `$mod.ModuleBase `$s)).Parameters.Keys | Sort-Object; if (Compare-Object `$sp (`$c.Parameters.Keys | Sort-Object)) { 'MISMATCH ' + `$c.Name } else { 'OK ' + `$c.Name } }"
        $LASTEXITCODE | Should Be 0
        @($out | Where-Object { $_ -like 'MISMATCH*' }).Count | Should Be 0
        $expected = @((Test-ModuleManifest $psd1).ExportedFunctions.Keys | Where-Object { $_ -ne 'Get-D365FoHelperPath' } | Sort-Object)
        @($out | ForEach-Object { $_ -replace '^OK ', '' } | Sort-Object) -join ',' | Should Be ($expected -join ',')
    }
    It 'builds a module folder without docs, tests, the extension source or local files' {
        $out = Join-Path (Get-D365Root) "_tests\module-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
        $b = & (Join-Path $root 'build\Build-D365FoModule.ps1') -OutputDirectory $out
        Test-Path (Join-Path $b.Module 'runtime\Initialize-AosRuntime.ps1') | Should Be $true
        Test-Path (Join-Path $b.Module 'images\base\Dockerfile') | Should Be $true
        @(Get-ChildItem $b.Module -Directory | Where-Object { $_.Name -in 'docs', 'tests', 'vs-extension', 'build' }).Count | Should Be 0
        Test-Path $b.Package | Should Be $true
        Remove-Item $out -Recurse -Force
    }
}

Describe 'Copy-D365FoDatabase (local SQL Server)' {
    $suffix = [guid]::NewGuid().ToString('N').Substring(0, 6)
    $src = "D365Exp_PesterTest_src_$suffix"; $dst = "D365Exp_PesterTest_dst_$suffix"
    $login = (Get-D365Config).sqlLogin
    $sqlUp = try { Invoke-TestSql "select 1" | Out-Null; $true } catch { $false }
    $loginExists = $sqlUp -and [int]@(Invoke-TestSql "select count(*) from sys.server_principals where name = N'$login'")[0] -gt 0
    if ($loginExists) {
        Invoke-TestSql "CREATE DATABASE [$src]" | Out-Null
        Invoke-TestSql "CREATE TABLE SchemaVersion (VersionMajor int, VersionMinor int, BuildVersion nvarchar(50)); INSERT SchemaVersion VALUES (7, 0, N'7.0.1.2')" $src | Out-Null
    }
    It 'copies a database, maps the login and reports the platform' -Skip:(-not $loginExists) {
        $r = & (Join-Path $tools 'Copy-D365FoDatabase.ps1') -Source $src -Target $dst -Login $login
        $r.Platform | Should Be '7.0.1.2'
        [int]@(Invoke-TestSql "select IS_ROLEMEMBER(N'db_owner', N'$login')" $dst)[0] | Should Be 1
    }
    It 'leaves no backup file behind' -Skip:(-not $loginExists) {
        $dir = @(Invoke-TestSql "select cast(serverproperty('InstanceDefaultBackupPath') as nvarchar(400))")[0]
        @(Invoke-TestSql "create table #f (f nvarchar(400), d int, x int); insert #f exec master.sys.xp_dirtree N'$dir', 1, 1; select f from #f where f like N'%$suffix%'").Count | Should Be 0
    }
    It 'refuses to overwrite an existing target' -Skip:(-not $loginExists) {
        { & (Join-Path $tools 'Copy-D365FoDatabase.ps1') -Source $src -Target $dst -Login $login } | Should Throw 'already exists'
    }
    It 'copies without a login (mapping is left to the orchestrator)' -Skip:(-not $loginExists) {
        $r = & (Join-Path $tools 'Copy-D365FoDatabase.ps1') -Source $src -Target "${dst}_nl"
        $r.Platform | Should Be '7.0.1.2'
        Invoke-TestSql "ALTER DATABASE [${dst}_nl] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [${dst}_nl]" | Out-Null
    }
    It 'refuses a target outside D365Exp_*' {
        { & (Join-Path $tools 'Copy-D365FoDatabase.ps1') -Source $src -Target 'AxDB' -Login $login } | Should Throw
    }
    foreach ($db in $src, $dst) {
        if ($loginExists) { Invoke-TestSql "IF DB_ID(N'$db') IS NOT NULL BEGIN ALTER DATABASE [$db] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$db]; END" | Out-Null }
    }
}

Describe 'Prerequisites' {
    $checks = & (Join-Path $root 'Test-D365FoPrerequisites.ps1') -PassThru
    It 'reports every check with a known status and a fix for each failure or warning' {
        @($checks).Count | Should BeGreaterThan 15
        @($checks | Where-Object { $_.Status -notin 'Pass', 'Warn', 'Fail', 'Info' }).Count | Should Be 0
        @($checks | Where-Object { $_.Status -in 'Fail', 'Warn' -and -not $_.Fix }).Count | Should Be 0
    }
    It 'finds no missing required item on this development machine' {
        (($checks | Where-Object Status -eq 'Fail' | ForEach-Object { "$($_.Item): $($_.Detail)" }) -join ' | ') | Should BeNullOrEmpty
    }
    It 'finds the Windows-containers engine' {
        Get-D365DockerHost | Should Match '^npipe:'
    }
    It 'plans without changing anything and without elevation' {
        $hostsBefore = (Get-FileHash "$env:SystemRoot\System32\drivers\etc\hosts").Hash
        $out = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'Install-D365FoPrerequisites.ps1') -PlanOnly *>&1 | Out-String
        $LASTEXITCODE | Should Be 0
        $out | Should Match 'Plan only: nothing was changed'
        (Get-FileHash "$env:SystemRoot\System32\drivers\etc\hosts").Hash | Should Be $hostsBefore
    }
}

Describe 'Set-D365FoBanner (local SQL Server)' {
    $template = @(Invoke-TestSql "select name from sys.databases where name like N'D365Exp_MsEmpty_%'" master)
    $db = "D365Exp_PesterBanner_$([guid]::NewGuid().ToString('N').Substring(0, 6))"
    $png = Join-Path (New-TestDir 'banner') 'b.png'
    # 1x1 PNG
    [IO.File]::WriteAllBytes($png, [Convert]::FromBase64String('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=='))
    It 'refuses a file that is not an image' {
        $txt = Join-Path (Split-Path $png) 'x.txt'; 'not an image' | Set-Content $txt
        { & (Join-Path $tools 'Set-D365FoBanner.ps1') -Database D365Exp_None -ImagePath $txt } | Should Throw
    }
    It 'stores the image as the UI does (X++ container) and is idempotent' -Skip:(-not $template) {
        $null = & (Join-Path $tools 'Copy-D365FoDatabase.ps1') -Source $template[0] -Target $db
        try {
            & (Join-Path $tools 'Set-D365FoBanner.ps1') -Database $db -ImagePath $png | Out-Null
            & (Join-Path $tools 'Set-D365FoBanner.ps1') -Database $db -ImagePath $png | Out-Null
            $row = @(Invoke-TestSql "select cast(count(*) as varchar) + '|' + convert(varchar(20), substring(max(IMAGE), 1, 7), 2) + '|' + convert(varchar(4), substring(max(IMAGE), datalength(max(IMAGE)), 1), 2) from COMPANYIMAGE where IMAGETYPE = 1" $db)[0]
            $bytes = (Get-Item $png).Length
            $row | Should Be ("1|07FD30{0}|FF" -f ([BitConverter]::ToString([BitConverter]::GetBytes([uint32]$bytes)).Replace('-', '')))
            @(Invoke-TestSql "select DASHBOARDIMAGETYPE from DIRPARTYTABLE where DATAAREA = N'dat' and INSTANCERELATIONTYPE = (select ID from TABLEIDTABLE where NAME = N'CompanyInfo')" $db)[0] | Should Be '2'
        } finally {
            Invoke-TestSql "ALTER DATABASE [$db] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$db]" master | Out-Null
        }
    }
}

Describe 'Public repository hygiene' {
    $files = Get-ChildItem $root -Recurse -File | Where-Object { $_.FullName -notmatch '\\\.git\\' }
    It 'has no binaries, certificates or databases' {
        ($files | Where-Object { $_.Extension -in '.dll', '.exe', '.pdb', '.netmodule', '.pfx', '.cer', '.bak', '.bacpac', '.mdf', '.ldf', '.zip', '.nupkg' } | ForEach-Object Name) -join ', ' | Should BeNullOrEmpty
    }
    It 'has no machine paths, e-mail addresses, tokens or connection secrets' {
        $patterns = 'C:\\Users\\', 'C:\\DevOps', 'C:\\Temp\\', 'OneDrive', '[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+\.(com|br|org|net)\b',
            'eyJ[A-Za-z0-9_-]{10,}\.', '[?&]sig=', 'AccountKey=', '(?i)password\s*=\s*[''"][^''"$]{4,}[''"]', '(?i)\bPassword=[^;$"''\s({]{4,};', 'BEGIN (RSA )?PRIVATE KEY'
        $hits = foreach ($f in $files | Where-Object { $_.Name -ne 'D365FoHelper.Tests.ps1' }) {
            foreach ($p in $patterns) { Select-String -LiteralPath $f.FullName -Pattern $p | ForEach-Object { "$($f.Name):$($_.LineNumber) [$p]" } }
        }
        ($hits -join "`n") | Should BeNullOrEmpty
    }
    It 'has no GUIDs except the empty one, the fixed SSL binding app id and the module''s own' {
        $allowed = '00000000-0000-0000-0000-000000000000', '8E893FA0-5C7D-4F31-B495-7A48E21B9C31', '31897359-C7B2-4545-9854-FE78EFEB9C25'
        $guids = $files | Where-Object { $_.FullName -notmatch '\\vs-extension\\' -and $_.Name -ne 'D365FoHelper.Tests.ps1' } |
            Select-String -Pattern '[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}' -AllMatches |
            ForEach-Object { $_.Matches.Value } | Where-Object { $allowed -notcontains $_.ToUpper() } | Sort-Object -Unique
        ($guids -join ', ') | Should BeNullOrEmpty
    }
    It 'uses only the Visual Studio extension''s own identifiers in vs-extension' {
        # Visual Studio needs fixed GUIDs: the extension's package, commands, tool window, options page, Output pane and project,
        # plus Visual Studio's own (project types, Output window) and the Dynamics 365 menu the commands are placed in.
        $allowed = '00000000-0000-0000-0000-000000000000',
            'D6BDB4D6-9F1C-4B8D-9A7A-0A54B1D2F2A1', 'E5A3A7D6-ECB3-42DE-B8D8-2DCE22A4DF38', '8BDC0D8F-0D44-4F74-9D88-68DA2D4F3DB3',
            '5B0D1E6C-7C1F-4F0B-9D6A-3C2E8F4A1B70', '3F4D1C2A-8B6E-4F0D-9A51-7C2E9B8D4A10', '5D2E8A43-6F0B-4B7E-9C51-2E0D3B6A9F14',
            'A6D2B890-53C5-4B2F-9F4B-90BD590C2B46', '82B43B9B-A64C-4715-B499-D71E9CA2BD60', 'FAE04EC0-301F-11D3-BF4B-00C04F79EFBC',
            '34E76E81-EE4A-11D0-AE2E-00A0C90FFFC3', 'EE07FCD2-FE72-4ABA-92E5-2424EAEC9C23',
            # solution: SDK-style project type, and the Core and Tray projects
            '9A19103F-16F7-4668-BE54-9A1E7A4F7556', '3C1A7E52-9B0D-4E61-8F2A-6D4C5B7E9A01', '7E2B9C14-5A3D-4F86-B1C0-2D9E8F6A4B37',
            # tray app.manifest: Windows 10/11 supportedOS id (fixed by Windows)
            '8E0F7A12-BFB3-4FE8-B9A5-48FD50A15A9A'
        $guids = $files | Where-Object { $_.FullName -match '\\vs-extension\\' } |
            Select-String -Pattern '[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}' -AllMatches |
            ForEach-Object { $_.Matches.Value } | Where-Object { $allowed -notcontains $_.ToUpper() } | Sort-Object -Unique
        ($guids -join ', ') | Should BeNullOrEmpty
    }
}

Describe 'Sample model' {
    $sample = Join-Path $root 'samples\metadata\D365FoDockerSample'
    It 'has a descriptor whose module matches the folder' {
        ([xml](Get-Content -LiteralPath "$sample\Descriptor\D365FoDockerSample.xml" -Raw)).AxModelInfo.ModelModule | Should Be 'D365FoDockerSample'
    }
    It 'has well-formed metadata XML' {
        Get-ChildItem $sample -Recurse -Filter *.xml | ForEach-Object { { [xml](Get-Content -LiteralPath $_.FullName -Raw) } | Should Not Throw }
    }
    It 'points every label file and resource at a file that exists' {
        $refs = Get-ChildItem "$sample\D365FoDockerSample\AxLabelFile", "$sample\D365FoDockerSample\AxResource" -Filter *.xml |
            ForEach-Object { ([xml](Get-Content -LiteralPath $_.FullName -Raw)).DocumentElement.RelativeUriInModelStore }
        foreach ($r in $refs) { Test-Path -LiteralPath (Join-Path (Split-Path $sample) $r) | Should Be $true }
    }
}
