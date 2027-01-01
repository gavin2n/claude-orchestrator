$ErrorActionPreference = "Stop"

$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path

$DotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
if ($DotnetCmd) {
    $Dotnet = $DotnetCmd.Source
} elseif ($env:DOTNET_ROOT -and (Test-Path (Join-Path $env:DOTNET_ROOT "dotnet.exe"))) {
    $Dotnet = Join-Path $env:DOTNET_ROOT "dotnet.exe"
} elseif (Test-Path (Join-Path $env:USERPROFILE ".dotnet\dotnet.exe")) {
    $Dotnet = Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"
} else {
    throw "dotnet SDK is required (https://dot.net/download)."
}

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

$PublishDir = Join-Path $ClaudeDir "orchestrator\bin"
New-Item -ItemType Directory -Force -Path $PublishDir | Out-Null

Write-Host "Publishing claude-orch to $PublishDir ..."
& $Dotnet publish (Join-Path $ScriptDir "src\ClaudeOrch\ClaudeOrch.csproj") -c Release -o $PublishDir --nologo
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

$BinPath = Join-Path $PublishDir "claude-orch.exe"
& $BinPath install --bin-path $BinPath @args
if ($LASTEXITCODE -ne 0) {
    throw "claude-orch install failed with exit code $LASTEXITCODE"
}
