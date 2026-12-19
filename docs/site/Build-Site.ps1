<#
.SYNOPSIS
    Generates the project site (GitHub Pages, served from docs/) in every language.

.DESCRIPTION
    Fills docs/site/template.html with the strings of docs/site/i18n/<code>.json and writes one static page per
    language: English at docs/index.html, the others at docs/<folder>/index.html. Every language file must hold
    exactly the keys the template uses; the script stops on a missing or extra key, so no page ships half translated.

    To change the site: edit the template or the JSON files, run this script, commit the generated pages too.

.EXAMPLE
    .\docs\site\Build-Site.ps1
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$site = $PSScriptRoot
$docs = Split-Path $site -Parent
$utf8 = New-Object System.Text.UTF8Encoding($false)

# code = JSON file and selector value; folder = path under docs/; htmlLang = <html lang>
$languages = @(
    @{ code = 'en'; folder = '';   htmlLang = 'en' },
    @{ code = 'pt'; folder = 'pt'; htmlLang = 'pt-BR' },
    @{ code = 'es'; folder = 'es'; htmlLang = 'es' },
    @{ code = 'nb'; folder = 'no'; htmlLang = 'nb' },
    @{ code = 'ja'; folder = 'ja'; htmlLang = 'ja' },
    @{ code = 'zh'; folder = 'zh'; htmlLang = 'zh-Hans' }
)
$builtIn = 'code', 'htmlLang', 'base'

$template = [IO.File]::ReadAllText((Join-Path $site 'template.html'), $utf8)
$templateKeys = [regex]::Matches($template, '\{\{([A-Za-z0-9.]+)\}\}') | ForEach-Object { $_.Groups[1].Value } |
    Where-Object { $builtIn -notcontains $_ } | Sort-Object -Unique

foreach ($lang in $languages) {
    $jsonPath = Join-Path $site "i18n\$($lang.code).json"
    $strings = [IO.File]::ReadAllText($jsonPath, $utf8) | ConvertFrom-Json
    $values = @{}
    foreach ($p in $strings.PSObject.Properties) { $values[$p.Name] = [string]$p.Value }

    $missing = $templateKeys | Where-Object { -not $values.ContainsKey($_) }
    $extra = $values.Keys | Where-Object { $templateKeys -notcontains $_ }
    if ($missing) { throw "$($lang.code).json is missing: $($missing -join ', ')" }
    if ($extra) { throw "$($lang.code).json has keys the template does not use: $($extra -join ', ')" }

    $values['code'] = $lang.code
    $values['htmlLang'] = $lang.htmlLang
    $values['base'] = if ($lang.folder) { '../' } else { '' }

    $page = [regex]::Replace($template, '\{\{([A-Za-z0-9.]+)\}\}', { param($m) $values[$m.Groups[1].Value] })

    $outDir = if ($lang.folder) { Join-Path $docs $lang.folder } else { $docs }
    if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir | Out-Null }
    $outFile = Join-Path $outDir 'index.html'
    [IO.File]::WriteAllText($outFile, $page.Replace("`r`n", "`n"), $utf8)
    Write-Host ("{0,-3} {1}" -f $lang.code, $outFile.Substring($docs.Length + 1))
}
