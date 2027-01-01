[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Content,
    [Parameter(Mandatory)][string]$AdvisorArchive,
    [Parameter(Mandatory)][string]$AdvisorWeights,
    [Parameter(Mandatory)][string]$AdvisorRuntimeAssets
)

$ErrorActionPreference = 'Stop'
$archive = (Resolve-Path -LiteralPath $AdvisorArchive).Path
$weights = (Resolve-Path -LiteralPath $AdvisorWeights).Path
$runtimeAssets = (Resolve-Path -LiteralPath $AdvisorRuntimeAssets).Path
$expectedArchive = '535f0d13cb6ba81ae1c970c23f01cdf7ad34c0d748e78d99faf06423a000e9c9'
$modelDigests = @{}
$manifest = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'AdvisorWeights.json') | ConvertFrom-Json
foreach ($entry in $manifest.models) {
    if ($entry.file -notmatch '^(DEFECT|FOOL|IRONCLAD|NECROBINDER|REGENT|SILENT)-[a-z0-9-]+\.pt$') { throw 'Unexpected checkpoint name' }
    $modelDigests.Add($entry.file, $entry.sha256)
}
$roles = @($modelDigests.Keys | ForEach-Object { $_.Split('-')[0] } | Sort-Object -Unique)
if ($modelDigests.Count -ne 6 -or $roles.Count -ne 6) { throw 'Expected one checkpoint per character' }

function Assert-Digest([string]$Path, [string]$Expected) {
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $Expected) {
        throw "SHA-256 mismatch: $Path"
    }
}

Assert-Digest $archive $expectedArchive
foreach ($name in $modelDigests.Keys) {
    Assert-Digest (Join-Path $weights $name) $modelDigests[$name]
}

$extract = Join-Path (Split-Path -Parent $Content) 'advisor-upstream'
Expand-Archive -LiteralPath $archive -DestinationPath $extract
$source = Join-Path $extract 'SpireAdvisor-v1.9.0-STS2-v0.115.0'
$mod = Join-Path $source 'mod/SpireAdvisor'
$advisor = Join-Path $Content 'advisor'
$models = Join-Path $advisor 'models'
New-Item -ItemType Directory -Path $models -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $mod 'SpireAdvisor.dll'),(Join-Path $mod 'server'),(Join-Path $mod 'vocab') -Destination $advisor -Recurse
Copy-Item -LiteralPath (Join-Path $source 'LICENSE') -Destination (Join-Path $advisor 'LICENSE')
foreach ($name in $modelDigests.Keys) {
    Copy-Item -LiteralPath (Join-Path $weights $name) -Destination $models
}
@'
SpireAdvisor v1.9.0 and SpireNet v2.2 EMA checkpoints.
Ironclad v20261228 by Roushelfy (Spire Spirit), Silent u4484 by autumnfallenwang (homespire).
SpireAdvisor #45 by jiely22, with strict v5 catalog matching for Ironclad in SpireAutopilot.
Copyright (c) 2026 YuuLuo. MIT license, see LICENSE.
https://github.com/YuuLuo/spire-advisor/releases/tag/v1.9.0
https://github.com/YuuLuo/spirenet/releases/tag/v2.2
https://github.com/YuuLuo/spire-advisor/releases/tag/v1.7.0
https://github.com/Roushelfy/spire-spirit/releases/tag/v1.0.1
https://github.com/YuuLuo/spire-advisor/pull/45
https://github.com/autumnfallenwang/homespire/releases/tag/v0.1
'@ | Set-Content -LiteralPath (Join-Path $advisor 'NOTICE.txt') -Encoding utf8
'{"start_visible":false,"highlight_enabled":false,"show_topbar_winrate":false}' |
    Set-Content -LiteralPath (Join-Path $advisor 'SpireAdvisor.config.json') -Encoding ascii

Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'spirit/homespire-LICENSE.txt'), (Join-Path $PSScriptRoot 'spirit/homespire-NOTICE.txt') -Destination $advisor
py -3 (Join-Path $PSScriptRoot 'spirit/stage.py') $advisor
if ($LASTEXITCODE -ne 0) { throw 'Spire Spirit v5 Ironclad support failed to stage.' }
py -3 (Join-Path $PSScriptRoot 'Build-SpireAdvisorRuntime.py') $runtimeAssets (Join-Path $advisor 'runtime')
if ($LASTEXITCODE -ne 0) { throw 'The portable SpireAdvisor CPU runtime build failed.' }
