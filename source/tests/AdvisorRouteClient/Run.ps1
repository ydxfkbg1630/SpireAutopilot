#Requires -Version 7.4
# Run the release DLL in an isolated Windows client, e.g.
# ./Run.ps1 -GameRoot 'E:/Steam/steamapps/common/Slay the Spire 2' -PilotDll ./build/SpireAutopilot.dll
# Add -External for Workshop CombatSolver, -Deviate for one intentional change on turn two.
param(
    [Parameter(Mandatory)][string]$GameRoot,
    [string]$PilotDll,
    [string]$SolverDll,
    [switch]$HexArena,
    [switch]$External,
    [switch]$Deviate,
    [string]$Output
)
$ErrorActionPreference = 'Stop'
if ($HexArena -and ($External -or $Deviate)) { throw 'HexArena tests the embedded solver in isolation.' }
$GameRoot = (Resolve-Path -LiteralPath $GameRoot).Path
$package = Join-Path $GameRoot 'mods/SpireAutopilot'
if (!$PilotDll) { $PilotDll = Join-Path $package 'SpireAutopilot.dll' }
if (!$SolverDll) { $SolverDll = Join-Path $package 'SpireAutopilot.CombatSolver.dll' }
$PilotDll = (Resolve-Path -LiteralPath $PilotDll).Path
$data = Join-Path $GameRoot 'data_sts2_windows_x86_64'
if (!$Output) { $Output = Join-Path $GameRoot ('../AdvisorRoute-' + [guid]::NewGuid().ToString('N')) }
$base = [IO.Path]::GetFullPath($Output, $PWD.Path)
if (Test-Path -LiteralPath $base) { throw "Choose a fresh output directory: $base" }
Write-Output "Isolated client and report: $base"
dotnet build (Join-Path $PSScriptRoot 'AdvisorRouteClient.csproj') -c Release "-p:GameData=$data" "-p:PilotDll=$PilotDll" --artifacts-path "$base/build" -o "$base/probe" -p:NuGetAudit=false --nologo -v:q
if ($LASTEXITCODE) { throw 'Failed to build client probe.' }

# Hard-link only immutable game files. The output needs to be on the game volume.
$game = "$base/game"
$profile = "$base/roaming/SlayTheSpire2"
$settings = "$profile/default/1"
$pilot = "$game/mods/SpireAutopilot"
$probe = "$game/mods/AdvisorRouteClient"
New-Item -ItemType Directory -Force -Path $settings,$pilot,$probe,"$base/local" | Out-Null
foreach ($file in Get-ChildItem -LiteralPath $GameRoot -File) {
    if ($file.Name -in 'SlayTheSpire2.exe','crashpad_handler.exe','release_info.json' -or $file.Extension -eq '.dll') {
        New-Item -ItemType HardLink -Path (Join-Path $game $file.Name) -Target $file.FullName | Out-Null
    }
}
New-Item -ItemType Junction -Path "$game/data_sts2_windows_x86_64" -Target $data | Out-Null
Copy-Item -LiteralPath $PilotDll -Destination "$pilot/SpireAutopilot.dll"
Copy-Item -LiteralPath $SolverDll -Destination "$pilot/SpireAutopilot.CombatSolver.dll"
Copy-Item -LiteralPath "$package/SpireAutopilot.json" -Destination $pilot
Copy-Item -LiteralPath "$base/probe/AdvisorRouteClient.dll" -Destination $probe
@{id='AdvisorRouteClient';name='AdvisorRouteClient';version='1.0.0';has_dll=$true;has_pck=$false
  affects_gameplay=$true;min_game_version='0.115.0';dependencies=@(@{id='SpireAutopilot';min_version='0.5.53'})
} | ConvertTo-Json | Set-Content -LiteralPath "$probe/AdvisorRouteClient.json"
$mods = @('SpireAutopilot','AdvisorRouteClient')
if ($HexArena) {
    $hex = Join-Path $GameRoot '../../workshop/content/2868840/3747501308'
    Copy-Item -LiteralPath $hex -Destination "$game/mods/HextechRunes" -Recurse
    $mods = @('HextechRunes') + $mods
    New-Item -ItemType Directory -Force -Path "$profile/HextechRunes" | Out-Null
    '{"enabled":false}' | Set-Content -LiteralPath "$profile/HextechRunes/telemetry_config.json"
    '{"config_version":1,"show_update_notice":false}' | Set-Content -LiteralPath "$profile/HextechRunes/ui_config.json"
}
if ($External) {
    $workshop = Join-Path $GameRoot '../../workshop/content/2868840'
    foreach ($item in @(@('3747602295','STS2-RitsuLib'),@('3790899961','CombatSolver'))) {
        Copy-Item -LiteralPath (Join-Path $workshop $item[0]) -Destination "$game/mods/$($item[1])" -Recurse
        $mods += $item[1]
    }
}
@{schema_version=8;seen_ea_disclaimer=$true;skip_intro_logo=$true;language='zhs';volume_master=0;fullscreen=$false
  limit_fps_in_background=$false;window_size=@{X=1280;Y=720};window_position=@{X=-15000;Y=-15000}
  mod_settings=@{mods_enabled=$true;mod_list=@($mods | ForEach-Object { @{id=$_;source='mods_directory';is_enabled=$true} })}
} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath "$settings/settings.save"
$config = @{ReleaseDefaultsVersion=3;AutoNextRun=$false;AutoCombat=$true;AdvisorMode=$true;BattleMethod=0
    LocalBattleOnly=$true;Navigation=0;SearchStrategy=$false;ReflectAfterRun=$false;ShowForecast=$false
    DynamicHpTarget=$false;CombatAnimationSpeed=3;SolverWorkerLimit=2;SolverMaxSpeed=$true;LightweightSolverDiagnostics=$false}
foreach ($name in 'spire_autopilot.json','spire_autopilot_workshop.json') {
    $config | ConvertTo-Json | Set-Content -LiteralPath "$profile/$name"
}
@{searchMaxDegreeOfParallelism=2;performanceMigrationVersion=251;onlineStatisticsEnabled=$false
  automaticCalculationEnabled=$true;autoEnableFullAuto=$true;maxCombatSolveSeconds=4;useRustCombatKernel=$false
} | ConvertTo-Json | Set-Content -LiteralPath "$profile/combat_solver_settings.json"
$environment = @{
    APPDATA="$base/roaming";LOCALAPPDATA="$base/local";DOTNET_PROCESSOR_COUNT='2'
    ADVISOR_ROUTE_OUTPUT="$base/result.json";ADVISOR_ROUTE_DEVIATE=[int]$Deviate.IsPresent
    ADVISOR_HEX_ARENA=[int]$HexArena.IsPresent
    SPIRE_AUTOPILOT_API_KEY=$null;SPIRE_AUTOPILOT_PROBE=$null
    SPIRE_AUTOPILOT_SCENE_PROBE=$null;SPIRE_AUTOPILOT_SETTINGS_PROBE=$null
}
$flags = @('--rendering-method','gl_compatibility','--windowed','--resolution','1280x720','--audio-driver','Dummy',
    '--max-fps','30','--main-pack',('"'+$GameRoot+'/SlayTheSpire2.pck"'),'--force-steam=off')
$launch = @{
    FilePath="$game/SlayTheSpire2.exe";WorkingDirectory=$game;Environment=$environment;ArgumentList=$flags
    WindowStyle='Hidden';PassThru=$true;RedirectStandardOutput="$base/stdout.log";RedirectStandardError="$base/stderr.log"
}
$proc = Start-Process @launch
if (!$proc.WaitForExit(120000)) {
    $proc.Kill()
    throw "Client timed out. See $base/stdout.log"
}
if (!(Test-Path -LiteralPath "$base/result.json")) { throw "Missing result. See $base/stdout.log and stderr.log." }
$result = Get-Content -LiteralPath "$base/result.json" -Raw | ConvertFrom-Json
if ($HexArena) { $result | Select-Object passed,solver,evaluated,retainedListeners,nativeActions,error }
else { $result | Select-Object passed,solver,initialSearches,openingCards,turnChanges,searches,deviate,error }
if (!$result.passed -or $proc.ExitCode) { throw "Client probe failed. See $base/result.json" }
if ($External -and $result.solver -notlike 'CombatSolver,*') { throw "Wrong external solver: $($result.solver)" }
if (!$External -and $result.solver -notlike 'SpireAutopilot.CombatSolver,*') { throw "Wrong embedded solver: $($result.solver)" }
if ($HexArena -and (Select-String -LiteralPath "$base/stdout.log" -SimpleMatch ' chose cards [' -Quiet)) {
    throw 'The simulation wrote a card choice to the game log.'
}
