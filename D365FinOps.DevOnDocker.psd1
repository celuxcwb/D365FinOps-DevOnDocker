@{
    RootModule           = 'D365FinOps.DevOnDocker.psm1'
    ModuleVersion        = '0.4.0'
    GUID                 = '31897359-c7b2-4545-9854-fe78efeb9c25'
    Author               = 'celuxcwb'
    CompanyName          = 'D365FinOps-DevOnDocker contributors'
    Copyright            = '(c) D365FinOps-DevOnDocker contributors. MIT License.'
    Description          = 'Local Dynamics 365 Finance & Operations development on Docker: AOS containers matched to your UDE version, from official Microsoft sources only (no Microsoft binaries are redistributed). Alpha.'
    PowerShellVersion    = '5.1'
    CompatiblePSEditions = @('Desktop')
    FunctionsToExport    = @(
        'New-D365FoInstance', 'Test-D365FoPrerequisites', 'Install-D365FoPrerequisites', 'Install-D365FoVsExtension',
        'New-D365FoBaseImage', 'Get-D365FoInstance', 'Remove-D365FoInstance', 'Set-D365FoBatch', 'Register-D365FoTls', 'Set-D365FoBanner', 'Import-D365FoDatabase',
        'Copy-D365FoDatabase', 'Update-D365FoCache', 'Resolve-D365FoVersion', 'Invoke-D365FoModelBuild', 'Get-D365FoHelperPath'
    )
    CmdletsToExport      = @()
    VariablesToExport    = @()
    AliasesToExport      = @()
    PrivateData          = @{
        PSData = @{
            Tags         = @('D365FO', 'Dynamics365', 'FinanceAndOperations', 'Docker', 'WindowsContainers', 'Development', 'Windows')
            LicenseUri   = 'https://github.com/celuxcwb/D365FinOps-DevOnDocker/blob/main/LICENSE'
            ProjectUri   = 'https://github.com/celuxcwb/D365FinOps-DevOnDocker'
            # No Prerelease tag: PowerShellGet 1.0 (shipped with Windows) cannot install prerelease packages. 0.x is alpha.
            ReleaseNotes = 'https://github.com/celuxcwb/D365FinOps-DevOnDocker/releases'
        }
    }
}
