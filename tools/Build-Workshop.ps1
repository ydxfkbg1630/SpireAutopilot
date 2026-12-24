[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$GameRoot,
    [Parameter(Mandatory)][string]$SolverProject,
    [Parameter(Mandatory)][string]$Output,
    [Parameter(Mandatory)][string]$AdvisorArchive,
    [Parameter(Mandatory)][string]$AdvisorWeights,
    [Parameter(Mandatory)][string]$AdvisorRuntimeAssets
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$game = (Resolve-Path -LiteralPath $GameRoot).Path
$gameData = Join-Path $game 'data_sts2_windows_x86_64'
$solver = (Resolve-Path -LiteralPath $SolverProject).Path
$solverRoot = Split-Path -Parent $solver
$outputRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
$manifest = Join-Path $repo 'SpireAutopilot.json'
$metadata = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
if ($metadata.affects_gameplay -isnot [bool] -or $metadata.affects_gameplay) {
    throw 'Client-only multiplayer requires affects_gameplay to be false.'
}
$solverName = $metadata.extra_dlls | Select-Object -First 1
if (-not $solverName -or $metadata.extra_dlls.Count -ne 1 -or $metadata.dependencies.Count -ne 0) {
    throw 'The Workshop manifest must declare the bundled solver as its only extra assembly.'
}
$content = Join-Path $outputRoot 'content'
if (Test-Path -LiteralPath $content) {
    throw "Choose a fresh output directory to stage the Workshop content: $content"
}

$solverOutput = Join-Path $outputRoot 'solver-build'
dotnet build $solver -c Release -m:2 -o $solverOutput "-p:Sts2Dir=$game" "-p:Sts2DataDir=$gameData" -p:SpireWorkshopBuild=true -p:SpireEmbeddedBuild=true -p:CopyModOnBuild=false
if ($LASTEXITCODE -ne 0) { throw 'The embedded solver build failed.' }

$autopilotOutput = Join-Path $outputRoot 'autopilot-build'
dotnet build (Join-Path $repo 'source/SpireAutopilot.csproj') -c Release -m:2 -o $autopilotOutput "-p:GameData=$gameData"
if ($LASTEXITCODE -ne 0) { throw 'The SpireAutopilot build failed.' }

New-Item -ItemType Directory -Path $content | Out-Null
Copy-Item -LiteralPath $manifest,(Join-Path $autopilotOutput 'SpireAutopilot.dll'),(Join-Path $solverOutput $solverName) -Destination $content
Copy-Item -LiteralPath (Join-Path $repo 'DefaultAutopilotConfig.json'),(Join-Path $repo 'DefaultCombatSolverConfig.json') -Destination $content
Copy-Item -LiteralPath (Join-Path $repo 'LICENSE'),(Join-Path $repo 'NOTICE') -Destination $content
Copy-Item -LiteralPath (Join-Path $solverRoot 'LICENSE') -Destination (Join-Path $content 'CombatSolver.LICENSE')
Copy-Item -LiteralPath (Join-Path $solverRoot 'THIRD_PARTY_NOTICES.md') -Destination (Join-Path $content 'CombatSolver.NOTICE.md')
& (Join-Path $PSScriptRoot 'Stage-SpireAdvisor.ps1') -Content $content -AdvisorArchive $AdvisorArchive -AdvisorWeights $AdvisorWeights -AdvisorRuntimeAssets $AdvisorRuntimeAssets
Write-Output $content
