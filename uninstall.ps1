$ErrorActionPreference = "Stop"

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path

$Scope = "user"
$TargetDir = $null
for ($i = 0; $i -lt $args.Count; $i++) {
    if ($args[$i] -eq "--scope" -and ($i + 1) -lt $args.Count) {
        $Scope = $args[$i + 1]
        $i++
    } elseif ($args[$i] -eq "--target-dir" -and ($i + 1) -lt $args.Count) {
        $TargetDir = $args[$i + 1]
        $i++
    }
}

if ($TargetDir) {
    $ClaudeDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($TargetDir)
} elseif ($Scope -eq "project") {
    $ClaudeDir = Join-Path (Get-Location) ".claude"
} else {
    $ClaudeDir = Join-Path $env:USERPROFILE ".claude"
}

$BinPath = Join-Path $ClaudeDir "orchestrator\bin\claude-orch.exe"
if (Test-Path $BinPath) {
    & $BinPath uninstall @args
} else {
    dotnet run --project (Join-Path $ScriptDir "src\ClaudeOrch\ClaudeOrch.csproj") -c Release -- uninstall @args
}
if ($LASTEXITCODE -ne 0) {
    throw "claude-orch uninstall failed with exit code $LASTEXITCODE"
}
