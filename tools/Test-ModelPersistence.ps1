#Requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$Assembly,
    [switch]$Workshop,
    [ValidateSet('all', 'save', 'read', 'damaged', 'restored', 'legacy', 'cleared')][string]$Step = 'all',
    [string]$Fixture
)
$ErrorActionPreference = 'Stop'
$Assembly = (Resolve-Path -LiteralPath $Assembly).Path
if ($Step -eq 'all') {
    $Fixture = Join-Path ([IO.Path]::GetTempPath()) ('spire-model-test-' + [guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($Fixture)
    try {
        $shell = (Get-Process -Id $PID).Path
        $steps = @('save', 'read', 'damaged', 'restored', 'legacy', 'cleared')
        foreach ($phase in $steps) {
            & $shell -NoProfile -File $PSCommandPath -Assembly $Assembly -Workshop:$Workshop -Step $phase -Fixture $Fixture
            if ($LASTEXITCODE -ne 0) { throw "Credential verification failed in $phase" }
        }
    }
    finally {
        # Each test creates only these two files in its unique fixture.
        foreach ($name in @('config.json', 'legacy.json')) { [IO.File]::Delete((Join-Path $Fixture $name)) }
        [IO.Directory]::Delete($Fixture)
    }
    return
}

[void][Reflection.Assembly]::LoadFrom($Assembly)
$path = Join-Path $Fixture 'config.json'
$legacy = Join-Path $Fixture 'legacy.json'
$token = 'test-' + ('abcdefghijklmnopqrstuvwxyz' * 64)
$env:SPIRE_AUTOPILOT_API_KEY = 'environment-test-value'
function Assert([bool]$ok, [string]$name) { if (!$ok) { throw $name } }
$expectedDefault = if ($Workshop) { 0 } else { 1 }
switch ($Step) {
    'save' {
        $config = [SpireAutopilot.AutopilotConfig]::Load($path)
        Assert ([int]$config.Navigation -eq $expectedDefault) 'fresh install uses this edition''s navigation default'
        $config.Navigation = 2
        $config.Model = 'fixture-model'
        $config.BaseUrl = 'https://example.invalid/v1'
        $config.ApiKey = $token
        $config.Save($path)
        $stored = [IO.File]::ReadAllText($path)
        Assert (!$stored.Contains($token) -and !!($stored | ConvertFrom-Json).ApiKeyProtected) 'encrypted at rest'
    }
    'read' {
        $config = [SpireAutopilot.AutopilotConfig]::Load($path)
        Assert ($config.ApiKey -ceq $token -and $config.Model -ceq 'fixture-model' -and $config.BaseUrl -ceq 'https://example.invalid/v1') 'process restart restores all connection fields'
        $expectedMode = if ($Workshop) { 0 } else { 2 }
        Assert ([int]$config.Navigation -eq $expectedMode) 'navigation survives restart for this edition'
        $json = [IO.File]::ReadAllText($path) | ConvertFrom-Json
        $json.ApiKeyProtected = 'corrupt-fixture!'
        [IO.File]::WriteAllText($path, ($json | ConvertTo-Json -Depth 5))
    }
    'damaged' {
        $config = [SpireAutopilot.AutopilotConfig]::Load($path)
        Assert (($config.ApiKey.Length -eq 0) -and ($config.Model -ceq 'fixture-model')) 'damaged key preserves settings'
        $config.Save($path)
        Assert (([IO.File]::ReadAllText($path) | ConvertFrom-Json).ApiKeyProtected -ceq 'corrupt-fixture!') 'ordinary save preserves recoverable original'
        $config.ApiKey = 'fixture-replacement'
        $config.Save($path)
    }
    'restored' {
        $config = [SpireAutopilot.AutopilotConfig]::Load($path)
        Assert ($config.ApiKey -ceq 'fixture-replacement') 'replacement survives restart'
        $config.ApiKey = ''
        $config.Save($path)
        [IO.File]::WriteAllText($legacy, '{"Model":"legacy"}')
    }
    'legacy' {
        $config = [SpireAutopilot.AutopilotConfig]::Load($legacy)
        $expected = if ($Workshop) { $env:SPIRE_AUTOPILOT_API_KEY } else { '' }
        Assert (($config.ApiKey -ceq $expected) -and ($config.Model -ceq 'legacy')) 'previous profile loads with expected credential source'
        Assert ([int]$config.Navigation -eq $expectedDefault) 'previous profile uses this edition''s navigation default'
        $config.Save($legacy)
    }
    'cleared' {
        Assert (([SpireAutopilot.AutopilotConfig]::Load($path)).ApiKey.Length -eq 0) 'explicit clear survives restart'
        if ($Workshop) {
            $env:SPIRE_AUTOPILOT_API_KEY = 'rotated-environment-test-value'
            Assert (([SpireAutopilot.AutopilotConfig]::Load($legacy)).ApiKey -ceq $env:SPIRE_AUTOPILOT_API_KEY) 'environment credential rotation'
        }
    }
}
Write-Output "PASS $Step (process $PID)"
