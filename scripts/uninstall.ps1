<#
.SYNOPSIS
  Removes what install.ps1 (and the app itself) created for the current user.

.PARAMETER InstallDir   Folder to remove. Default: %LOCALAPPDATA%\Programs\Taskfold.
.PARAMETER RemoveData   Also delete the user data folder %LOCALAPPDATA%\Taskfold (tasks cache, backups, logs, secrets, and the agent
                        connections, their activity log and the secrets Taskfold kept for them). Without it those stay, so a
                        reinstall keeps working agents. The agent's own configuration (for example Claude Desktop's) is not touched.
#>
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\Taskfold'),
    [switch]$RemoveData
)

$ErrorActionPreference = 'Stop'
$Aumid = 'com.dbakp.taskfold.windows'
if (-not $IsWindows -and $PSVersionTable.PSEdition -eq 'Core') { throw 'uninstall.ps1 only works on Windows.' }

# Stop a running copy
$target = Join-Path $InstallDir 'Taskfold.exe'
# An AI agent's helper (Taskfold.exe --mcp) keeps the file open: end it first, or the folder cannot be removed.
Get-CimInstance Win32_Process -Filter "Name = 'Taskfold.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.ExecutablePath -eq $target -and $_.CommandLine -match '--mcp' } |
    ForEach-Object { Write-Host "Stopping agent helper (pid $($_.ProcessId))"; Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
Get-Process -Name 'Taskfold' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $target } | ForEach-Object {
    Write-Host "Stopping Taskfold (pid $($_.Id))"
    $proc = $_
    # Closing the window only hides Taskfold to the tray, so ask it to quit; kill it if it does not.
    try { Start-Process -FilePath $target -ArgumentList '--quit' | Out-Null } catch { $proc.CloseMainWindow() | Out-Null }
    if (-not $proc.WaitForExit(5000)) { $proc.Kill(); $proc.WaitForExit(5000) | Out-Null }
}

# Start Menu shortcut
$lnk = Join-Path ([Environment]::GetFolderPath('Programs')) 'Taskfold.lnk'
if (Test-Path -LiteralPath $lnk) { Remove-Item -LiteralPath $lnk -Force; Write-Host 'Removed Start Menu shortcut.' }

# Registry: protocol, AUMID, sign-in entry
foreach ($key in @(
    'HKCU:\Software\Classes\taskfold',
    "HKCU:\Software\Classes\AppUserModelId\$Aumid")) {
    if (Test-Path -LiteralPath $key) { Remove-Item -LiteralPath $key -Recurse -Force; Write-Host "Removed $key" }
}
foreach ($run in @(
    'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run',
    'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run')) {
    Remove-ItemProperty -Path $run -Name 'Taskfold' -ErrorAction SilentlyContinue
}

# Scheduled toasts belong to the AUMID and disappear with its registration.

# Files
if (Test-Path -LiteralPath $InstallDir) { Remove-Item -LiteralPath $InstallDir -Recurse -Force; Write-Host "Removed $InstallDir" }
if ($RemoveData) {
    $data = Join-Path $env:LOCALAPPDATA 'Taskfold'
    if (Test-Path -LiteralPath $data) { Remove-Item -LiteralPath $data -Recurse -Force; Write-Host "Removed $data" }
}
Write-Host 'Taskfold uninstalled.'
