#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Builds StarcraftCommand in Release mode and installs it to Program Files.
#>
param(
    [string]$InstallDir = (Join-Path $env:ProgramFiles "StarcraftCommand"),
    [switch]$SkipBuild,
    [switch]$NoLaunch,
    [switch]$StartupTask
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot "StarcraftCommand.csproj"
$source  = Join-Path $PSScriptRoot "bin\Release\net10.0-windows"
$mcpProject = Join-Path $PSScriptRoot "StarcraftCommand.Mcp\StarcraftCommand.Mcp.csproj"
$mcpSource  = Join-Path $PSScriptRoot "StarcraftCommand.Mcp\bin\Release\net10.0-windows"

if (-not $SkipBuild) {
    Write-Host "Building StarcraftCommand (Release)..." -ForegroundColor Cyan
    dotnet build $project -c Release
    if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE" }
    dotnet build $mcpProject -c Release
    if ($LASTEXITCODE -ne 0) { throw "MCP server build failed with exit code $LASTEXITCODE" }
}

$running = Get-Process StarcraftCommand -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "Stopping running StarcraftCommand cleanly..." -ForegroundColor Cyan
    $installedExe = Join-Path $InstallDir "StarcraftCommand.exe"
    $exitExe = if (Test-Path $installedExe) { $installedExe } else { Join-Path $source "StarcraftCommand.exe" }
    if (Test-Path $exitExe) {
        Start-Process $exitExe -ArgumentList "--exit" -Wait
        $running | Wait-Process -Timeout 5 -ErrorAction SilentlyContinue
    }
    Get-Process StarcraftCommand -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1
}

Write-Host "Installing to $InstallDir..." -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Copy-Item "$source\*" "$InstallDir\" -Recurse -Force
# MCP server for AI assistants, in its own folder (see README)
New-Item -ItemType Directory -Force -Path (Join-Path $InstallDir "Mcp") | Out-Null
Copy-Item "$mcpSource\*" (Join-Path $InstallDir "Mcp") -Recurse -Force

Write-Host "Installed to $InstallDir." -ForegroundColor Green
$installedExe = Join-Path $InstallDir "StarcraftCommand.exe"
if ($StartupTask) {
    Write-Host "Registering elevated logon task 'StarcraftCommand'..." -ForegroundColor Cyan
    $action = New-ScheduledTaskAction -Execute $installedExe
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME
    $principal = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Seconds 0)
    Register-ScheduledTask -TaskName "StarcraftCommand" -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
}
if (-not $NoLaunch) {
    Start-Process $installedExe
}
