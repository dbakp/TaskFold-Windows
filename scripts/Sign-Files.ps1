<#
.SYNOPSIS
  Authenticode-signs files with signtool when a certificate is configured; does nothing (and succeeds) when it is not.

.DESCRIPTION
  The certificate is never stored in the repository. CI passes it as secrets in the environment:
    SIGN_CERT           the .pfx file, base64 encoded
    SIGN_CERT_PASSWORD  its password
  With no SIGN_CERT the files stay unsigned (Windows SmartScreen will warn until reputation builds, see docs/DISTRIBUTION.md).
  For Azure Trusted Signing or an HSM, replace the signtool line with the provider's dlib arguments.

.PARAMETER Files  One or more files (.exe, .dll, .msix).
#>
[CmdletBinding()]
param([Parameter(Mandatory, ValueFromRemainingArguments)][string[]]$Files)

$ErrorActionPreference = 'Stop'
if (-not $env:SIGN_CERT) { Write-Host 'No signing certificate configured: files left unsigned.'; return }

$signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin" -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -match '\\x64\\' } | Sort-Object FullName -Descending | Select-Object -First 1
if (-not $signtool) { throw 'signtool.exe was not found (it ships with the Windows SDK on the CI image).' }

$pfx = Join-Path ([IO.Path]::GetTempPath()) ([IO.Path]::GetRandomFileName() + '.pfx')
try {
    [IO.File]::WriteAllBytes($pfx, [Convert]::FromBase64String($env:SIGN_CERT))
    foreach ($file in $Files) {
        & $signtool.FullName sign /fd SHA256 /f $pfx /p $env:SIGN_CERT_PASSWORD /tr http://timestamp.digicert.com /td SHA256 /d 'Taskfold' $file
        if ($LASTEXITCODE -ne 0) { throw "signtool failed for $file" }
        & $signtool.FullName verify /pa $file | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Signature of $file did not verify" }
        Write-Host "Signed $file"
    }
}
finally { if (Test-Path $pfx) { Remove-Item $pfx -Force } }
