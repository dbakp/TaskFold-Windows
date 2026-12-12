<#
.SYNOPSIS
  Registers the Taskfold widgets package against an installed Taskfold (developer machines only).

.DESCRIPTION
  Developer mode (Settings > System > For developers) lets Windows register a package from its manifest without a signature.
  Release builds need a signed .msix instead (see docs/WIDGETS.md). Run Build-WidgetPackage.ps1 first, or pass -Manifest.

  The external location is the folder that holds Taskfold.exe and Taskfold.Widgets.exe (the installer's folder by default).
.PARAMETER Unregister
  Removes the package again.
#>
param(
  [string] $ExternalLocation = (Join-Path $env:LOCALAPPDATA 'Programs\Taskfold'),
  [string] $Manifest = 'dist\Taskfold-Widgets.AppxManifest.xml',
  [switch] $Unregister
)
$ErrorActionPreference = 'Stop'
if ($Unregister) {
  Get-AppxPackage -Name 'Taskfold.Widgets' | Remove-AppxPackage
  Write-Host 'Taskfold widgets unregistered.'
  return
}
foreach ($file in 'Taskfold.exe', 'Taskfold.Widgets.exe') {
  if (-not (Test-Path (Join-Path $ExternalLocation $file))) { throw "$file is not in $ExternalLocation. Copy the widget provider next to Taskfold.exe first." }
}
$manifestPath = (Resolve-Path $Manifest).Path
# A registered manifest needs its assets next to it: Build-WidgetPackage.ps1 keeps them inside the .msix, so unpack it.
$unpacked = Join-Path $env:TEMP 'taskfold-widgets-registered'
if (Test-Path $unpacked) { Remove-Item -Recurse -Force $unpacked }
$msix = [IO.Path]::ChangeExtension($manifestPath, $null).TrimEnd('.').Replace('.AppxManifest', '') + '.msix'
$makeappx = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin" -Recurse -Filter makeappx.exe | Where-Object { $_.FullName -match '\\x64\\' } | Select-Object -First 1
& $makeappx.FullName unpack /p $msix /d $unpacked /nv | Out-Null
Add-AppxPackage -Register (Join-Path $unpacked 'AppxManifest.xml') -ExternalLocation $ExternalLocation
Write-Host 'Registered. Open the widgets board (Win+W), choose Add widgets, and look for Taskfold.'
