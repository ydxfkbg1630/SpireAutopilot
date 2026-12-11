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
$modelDigests = @{
    'DEFECT-s48d12-h15-v104813-ema.pt' = '7ccd0b179b1835032d69410c169a5781e6501cc06481e1cb747172b28cf1225f'
    'FOOL-s44fr4-h15-v255133-ema.pt' = '579f2cad5bc2076ba39a35d7050fe924ad33d67e2e74370f56037322ac9d52c0'
    'IRONCLAD-s49r4-h18-v97070-ema.pt' = 'c79ee4cafc1fa5939378eabb4855670184c4fb885fea640bbd6e367475a60222'
    'NECROBINDER-s50r4-h12-v107696-ema.pt' = 'db5b4ef330d0ef63f8ec53ec2eb7ad482ee8f5698b85a9b84c4bf5827fd02b6b'
    'REGENT-s58r4-h15-v64618-ema.pt' = 'd8a02d6ed8370731739ac248924414367459fa8af1c27417aafcd4839eafd2b7'
    'SILENT-s59r4-h18-v244774-ema.pt' = 'a9637cc156e593df3516bb838cb0419f587d638efc31b201f68efeeb9175c96c'
}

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
SpireAdvisor v1.9.0 and SpireNet v2.2 Standard EMA checkpoints
Copyright (c) 2026 YuuLuo. MIT license, see LICENSE.
https://github.com/YuuLuo/spire-advisor/releases/tag/v1.9.0
https://github.com/YuuLuo/spirenet/releases/tag/v2.2
'@ | Set-Content -LiteralPath (Join-Path $advisor 'NOTICE.txt') -Encoding utf8
'{"start_visible":false,"highlight_enabled":false,"show_topbar_winrate":false}' |
    Set-Content -LiteralPath (Join-Path $advisor 'SpireAdvisor.config.json') -Encoding ascii

py -3 (Join-Path $PSScriptRoot 'Build-SpireAdvisorRuntime.py') $runtimeAssets (Join-Path $advisor 'runtime')
if ($LASTEXITCODE -ne 0) { throw 'The portable SpireAdvisor CPU runtime build failed.' }
