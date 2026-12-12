<#
.SYNOPSIS
  Builds the UNSIGNED sparse MSIX package that gives Taskfold the package identity Windows widgets need.

.DESCRIPTION
  The package holds only AppxManifest.xml and its assets. The program files stay in the install folder (the "external location").
  Windows will not register an unsigned package outside developer mode: see docs/WIDGETS.md for what signing and registration still need.

.PARAMETER AppDir
  Folder with Taskfold.exe (a published build). Used to draw the widget screenshots off-screen (--capture) and the logo.
.PARAMETER Version
  Taskfold's version, "0.1.0" or "0.1.0.0".
.PARAMETER Publisher
  The package publisher. Must equal the signing certificate's subject when the package is signed. Default is a placeholder.
.PARAMETER Output
  The .msix file to write.
#>
param(
  [Parameter(Mandatory)] [string] $AppDir,
  [string] $Version = '0.1.0',
  [string] $Publisher = 'CN=Taskfold Unsigned',
  [string] $Output = 'dist\Taskfold-Widgets.msix'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSCommandPath
$exe = Join-Path $AppDir 'Taskfold.exe'
if (-not (Test-Path $exe)) { throw "No Taskfold.exe in $AppDir" }

# MSIX versions have four parts.
$parts = @($Version.Split('.') | ForEach-Object { [int]($_ -replace '[^0-9].*$', '') })
while ($parts.Count -lt 4) { $parts += 0 }
$msixVersion = ($parts[0..3] -join '.')

$stage = Join-Path ([IO.Path]::GetTempPath()) ("taskfold-widgets-" + [Guid]::NewGuid().ToString('N'))
$assets = Join-Path $stage 'Assets'
$widgetAssets = Join-Path $assets 'Widgets'
New-Item -ItemType Directory -Force -Path $widgetAssets, (Join-Path $stage 'Public') | Out-Null
Set-Content -Path (Join-Path $stage 'Public\README.txt') -Value 'Reserved for the widgets host.' -Encoding ascii

# Logos: the app icon, resized.
Add-Type -AssemblyName System.Drawing
$iconDir = Join-Path $stage 'icon'
New-Item -ItemType Directory -Force -Path $iconDir | Out-Null
# Taskfold.exe is a Windows-subsystem program: PowerShell does not wait for it unless started this way.
function Invoke-App([string[]] $Arguments) {
  $p = Start-Process -FilePath $exe -ArgumentList $Arguments -Wait -PassThru
  if ($p.ExitCode -ne 0) { throw "Taskfold.exe $($Arguments -join ' ') exited with $($p.ExitCode)" }
}
Invoke-App @("--make-icon=`"$iconDir`"")
$icon = Join-Path $iconDir 'taskfold-256.png'
if (-not (Test-Path $icon)) { throw 'The app did not write its icon.' }
function Resize-Png([string] $source, [string] $target, [int] $size) {
  $image = [Drawing.Image]::FromFile($source)
  try {
    $bitmap = New-Object Drawing.Bitmap $size, $size
    $g = [Drawing.Graphics]::FromImage($bitmap)
    $g.InterpolationMode = 'HighQualityBicubic'; $g.SmoothingMode = 'HighQuality'
    $g.DrawImage($image, 0, 0, $size, $size); $g.Dispose()
    $bitmap.Save($target, [Drawing.Imaging.ImageFormat]::Png); $bitmap.Dispose()
  } finally { $image.Dispose() }
}
Resize-Png $icon (Join-Path $assets 'StoreLogo.png') 50
Resize-Png $icon (Join-Path $assets 'Square44x44Logo.png') 44
Resize-Png $icon (Join-Path $assets 'Square150x150Logo.png') 150

# Widget screenshots: the off-screen preview of each card (fictional fixture data, no network, no window).
$shots = Join-Path $stage 'shots'
$ids = [regex]::Matches((Get-Content (Join-Path $root 'AppxManifest.xml.in') -Raw), '<Definition Id="([A-Za-z]+)"') | ForEach-Object { $_.Groups[1].Value }
foreach ($id in $ids) {
  $target = Join-Path $widgetAssets "$id.png"
  Invoke-App @("--capture=`"$shots`"", "--screen=widget-$id")
  $shot = Join-Path $shots "widget-$id.png"
  if (Test-Path $shot) { Copy-Item $shot $target } else { Copy-Item $icon $target }
}
Remove-Item -Recurse -Force $shots, $iconDir -ErrorAction SilentlyContinue

# The manifest.
$manifest = (Get-Content (Join-Path $root 'AppxManifest.xml.in') -Raw).Replace('@PUBLISHER@', $Publisher).Replace('@VERSION@', $msixVersion)
[IO.File]::WriteAllText((Join-Path $stage 'AppxManifest.xml'), $manifest, (New-Object Text.UTF8Encoding $false))

# makeappx.exe is in the Windows SDK (present on GitHub's windows runners).
$makeappx = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin" -Recurse -Filter makeappx.exe -ErrorAction SilentlyContinue |
  Where-Object { $_.FullName -match '\\x64\\' } | Sort-Object FullName -Descending | Select-Object -First 1
if (-not $makeappx) { throw 'makeappx.exe (Windows SDK) was not found.' }
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Output) | Out-Null
if (Test-Path $Output) { Remove-Item $Output }
& $makeappx.FullName pack /d $stage /p $Output /nv /o
if ($LASTEXITCODE -ne 0) { throw "makeappx failed ($LASTEXITCODE)" }
Copy-Item (Join-Path $stage 'AppxManifest.xml') ([IO.Path]::ChangeExtension((Resolve-Path $Output).Path, '.AppxManifest.xml'))
Remove-Item -Recurse -Force $stage
Write-Host ("Wrote {0} ({1:N0} KB), unsigned, version {2}" -f $Output, ((Get-Item $Output).Length / 1KB), $msixVersion)
