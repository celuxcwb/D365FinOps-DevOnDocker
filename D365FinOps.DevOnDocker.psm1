# D365FinOps.DevOnDocker module: every public command is one of the helper's scripts, so the module and a clone of
# the repository behave the same. Each function gets the script's own parameters (names, types, validation,
# mandatory) and passes what the caller bound to it; the script applies its own defaults.
Set-StrictMode -Off

$commands = [ordered]@{
    'New-D365FoInstance'          = @('New-D365FoInstance.ps1', 'Creates (or resumes) a local D365FO instance for the active UDE: version cache, database copy, secrets, custom models, container, sync, health.')
    'Test-D365FoPrerequisites'    = @('Test-D365FoPrerequisites.ps1', 'Checks this machine for everything an instance needs and prints the fix for each missing piece. Changes nothing.')
    'Install-D365FoPrerequisites' = @('Install-D365FoPrerequisites.ps1', 'Installs what Test-D365FoPrerequisites reports missing (Windows Containers, Docker, SQL Server settings). Run as administrator.')
    'Install-D365FoVsExtension'   = @('Install-D365FoVsExtension.ps1', 'Installs the D365 FinOps on Docker Tools extension into Visual Studio 2022 and 2026, from a release or a local .vsix.')
    'New-D365FoBaseImage'         = @('images\base\Build-BaseImage.ps1', 'Builds the generic base container image from the recipe (official sources only).')
    'Get-D365FoInstance'          = @('tools\Get-D365FoInstance.ps1', 'Lists the instances with container state, address, versions and database.')
    'Remove-D365FoInstance'       = @('tools\Remove-D365FoInstance.ps1', 'Removes an instance: container, storage volume, its own D365Exp_* database and folder.')
    'Set-D365FoBatch'             = @('tools\Set-D365FoBatch.ps1', 'Turns the Batch service of an instance on or off without recreating its container.')
    'Register-D365FoTls'          = @('tools\Register-D365FoTls.ps1', 'Trusts the TLS certificate of an instance host name for the current user.')
    'Set-D365FoBanner'            = @('tools\Set-D365FoBanner.ps1', 'Sets the dashboard banner image of an instance database.')
    'Import-D365FoDatabase'       = @('tools\Import-D365FoDatabase.ps1', 'Downloads (once) and restores Microsoft''s official empty database for an application version.')
    'Copy-D365FoDatabase'         = @('tools\Copy-D365FoDatabase.ps1', 'Copies a database into a new isolated D365Exp_* database (the source is only read).')
    'Update-D365FoCache'          = @('tools\Update-D365FoCache.ps1', 'Builds or completes the per-version cache of runtime packages.')
    'Resolve-D365FoVersion'       = @('tools\Resolve-D365FoVersion.ps1', 'Resolves application, platform and UDE package versions (default: the active UDE).')
    'Invoke-D365FoModelBuild'     = @('tools\Invoke-D365FoModelBuild.ps1', 'Compiles a custom model with the build''s own X++ compiler.')
}

foreach ($name in $commands.Keys) {
    $path = Join-Path $PSScriptRoot $commands[$name][0]
    $meta = [Management.Automation.CommandMetadata]::new((Get-Command -Name $path -CommandType ExternalScript))
    $binding = [Management.Automation.ProxyCommand]::GetCmdletBindingAttribute($meta)
    $params = [Management.Automation.ProxyCommand]::GetParamBlock($meta)
    $help = "<#`n.SYNOPSIS`n$($commands[$name][1])`n.DESCRIPTION`nRuns $($commands[$name][0]) of the D365FinOps.DevOnDocker module.`n.LINK`nhttps://github.com/celuxcwb/D365FinOps-DevOnDocker`n#>"
    $body = "$help`n$binding`nparam(`n$params)`n& '$($path.Replace("'", "''"))' @PSBoundParameters"
    Set-Item -Path "function:script:$name" -Value ([scriptblock]::Create($body))
}

# Folder of the module's scripts (the one with New-D365FoInstance.ps1), for the Visual Studio extension and for
# running a script directly.
function Get-D365FoHelperPath {
    <#
    .SYNOPSIS
    Returns the folder of this module's scripts (the folder with New-D365FoInstance.ps1).
    #>
    [CmdletBinding()] param()
    $PSScriptRoot
}

Export-ModuleMember -Function (@($commands.Keys) + 'Get-D365FoHelperPath')
