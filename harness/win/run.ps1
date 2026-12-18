# run.ps1 <labs checkout> <slug> <results file>
# Builds Avalonia.Labs.Notifications from the checkout and the harness, then runs the Windows scenarios.
param([string]$Labs, [string]$Slug, [string]$Out)
$ErrorActionPreference = 'Continue'
$H = Split-Path -Parent $PSScriptRoot
Set-Content -Path $Out -Value $null

function Fail($msg) { Add-Content $Out "RESULT harness.build FAIL $msg"; exit 0 }

dotnet build "$Labs/src/Avalonia.Labs.Notifications" -c Release -p:TargetFrameworks=net8.0 -v q -nologo
if ($LASTEXITCODE) { Fail "Labs build failed" }
$bin = Join-Path $env:RUNNER_TEMP "harness-$Slug"
dotnet build "$H/Harness.csproj" -c Release "-p:LabsRoot=$Labs" -v q -nologo -o $bin
if ($LASTEXITCODE) { Fail "harness build failed" }

function Run($scenario, [string[]]$extra = @()) {
    Write-Host "::group::$Slug $scenario"
    $o = Join-Path $env:RUNNER_TEMP "out-$Slug-$scenario.txt"
    $e = Join-Path $env:RUNNER_TEMP "err-$Slug-$scenario.txt"
    $p = Start-Process -FilePath "$bin/Harness.exe" -ArgumentList (@($scenario) + $extra) -NoNewWindow -PassThru `
        -RedirectStandardOutput $o -RedirectStandardError $e
    if (-not $p.WaitForExit(120000)) { $p.Kill(); Add-Content $Out "RESULT harness.$scenario FAIL timed out" }
    Get-Content $o; Get-Content $e -TotalCount 20
    Write-Host "::endgroup::"
    Get-Content $o | Where-Object { $_ -like 'RESULT *' } | Add-Content $Out
}

Run 'win-main'
Run 'win-ids-1' @('--no-clear-on-close')
Run 'win-ids-2' @('--no-clear-on-close')
exit 0
