<#
.SYNOPSIS
  Installs a published Taskfold build for the current user (no admin rights needed).

.DESCRIPTION
  1. Copies the published folder to %LOCALAPPDATA%\Programs\Taskfold.
  2. Creates a Start Menu shortcut with the AppUserModelID set. Windows needs that shortcut identity
     to show toast notifications (reminders) for an unpackaged app.
  3. Registers the AUMID display name under HKCU\Software\Classes\AppUserModelId.
  4. Registers the taskfold:// URL scheme under HKCU\Software\Classes\taskfold.
  5. Optionally registers "Open at sign-in" (-Startup).

  Run from the repository root after publishing, for example:
    dotnet publish src/Taskfold.App -c Release -r win-x64 --self-contained -o publish/win-x64
    pwsh scripts/install.ps1 -SourceDir publish/win-x64

.PARAMETER SourceDir   Published folder containing Taskfold.exe. Default: publish\win-x64 next to the scripts folder.
.PARAMETER InstallDir  Target folder. Default: %LOCALAPPDATA%\Programs\Taskfold.
.PARAMETER Startup     Also start Taskfold (in the tray) at sign-in.
.PARAMETER NoLaunch    Do not start Taskfold after installing.
#>
[CmdletBinding()]
param(
    [string]$SourceDir = (Join-Path (Split-Path -Parent $PSScriptRoot) 'publish\win-x64'),
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\Taskfold'),
    [switch]$Startup,
    [switch]$NoLaunch
)

$ErrorActionPreference = 'Stop'
$Aumid = 'com.dbakp.taskfold.windows'
$ExeName = 'Taskfold.exe'

if (-not $IsWindows -and $PSVersionTable.PSEdition -eq 'Core') { throw 'install.ps1 only works on Windows.' }
$SourceDir = (Resolve-Path -LiteralPath $SourceDir).Path
if (-not (Test-Path -LiteralPath (Join-Path $SourceDir $ExeName))) { throw "No $ExeName in $SourceDir. Publish the app first." }

# --- 1. Stop a running copy so files can be replaced ---------------------------------------------------------------
$target = Join-Path $InstallDir $ExeName
# AI agents start Taskfold.exe --mcp as their helper (Settings > Agents). A running helper keeps the file open, so end those first;
# the agent simply starts a new one the next time it needs Taskfold. The agent's own configuration points at this exact path.
Get-CimInstance Win32_Process -Filter "Name = 'Taskfold.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.ExecutablePath -eq $target -and $_.CommandLine -match '--mcp' } |
    ForEach-Object { Write-Host "Stopping agent helper (pid $($_.ProcessId))"; Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($ExeName)) -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -eq $target } | ForEach-Object {
        Write-Host "Stopping running Taskfold (pid $($_.Id))"
        $proc = $_
        # Closing the window only hides Taskfold to the tray, so ask it to quit; kill it if it does not.
        try { Start-Process -FilePath $target -ArgumentList '--quit' | Out-Null } catch { $proc.CloseMainWindow() | Out-Null }
        if (-not $proc.WaitForExit(5000)) { $proc.Kill(); $proc.WaitForExit(5000) | Out-Null }
    }

# --- 2. Copy files --------------------------------------------------------------------------------------------------
Write-Host "Copying $SourceDir -> $InstallDir"
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Copy-Item -Path (Join-Path $SourceDir '*') -Destination $InstallDir -Recurse -Force

# --- 3. Start Menu shortcut with AppUserModelID ---------------------------------------------------------------------
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

public static class TaskfoldShortcut
{
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class CShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    // PROPVARIANT is 16 bytes on x86 and 24 on x64; only vt and the pointer payload are used here (VT_LPWSTR).
    [StructLayout(LayoutKind.Explicit)]
    private struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr pwszVal;
        [FieldOffset(16)] private IntPtr padding;
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    private interface IPropertyStore
    {
        void GetCount(out uint cProps);
        void GetAt(uint iProp, out PROPERTYKEY pkey);
        void GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
        void SetValue(ref PROPERTYKEY key, ref PROPVARIANT pv);
        void Commit();
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    public static void Create(string lnkPath, string exePath, string workingDir, string description, string aumid)
    {
        IShellLinkW link = (IShellLinkW)new CShellLink();
        link.SetPath(exePath);
        link.SetWorkingDirectory(workingDir);
        link.SetDescription(description);
        link.SetIconLocation(exePath, 0);

        IPropertyStore store = (IPropertyStore)link;
        // System.AppUserModel.ID = {9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3}, 5
        PROPERTYKEY key = new PROPERTYKEY();
        key.fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
        key.pid = 5;
        PROPVARIANT pv = new PROPVARIANT();
        pv.vt = 31; // VT_LPWSTR
        pv.pwszVal = Marshal.StringToCoTaskMemUni(aumid);
        try
        {
            store.SetValue(ref key, ref pv);
            store.Commit();
        }
        finally
        {
            PropVariantClear(ref pv); // frees pwszVal with CoTaskMemFree
        }

        ((IPersistFile)link).Save(lnkPath, true);
    }
}
'@

$programs = Join-Path ([Environment]::GetFolderPath('Programs')) 'Taskfold.lnk'
Write-Host "Creating Start Menu shortcut $programs"
[TaskfoldShortcut]::Create($programs, $target, $InstallDir, 'Taskfold', $Aumid)

# --- 4. AppUserModelId registration (toast display name) ------------------------------------------------------------
$aumidKey = "HKCU:\Software\Classes\AppUserModelId\$Aumid"
New-Item -Path $aumidKey -Force | Out-Null
Set-ItemProperty -Path $aumidKey -Name 'DisplayName' -Value 'Taskfold'
$icon = Join-Path $InstallDir 'Taskfold.ico'
if (Test-Path -LiteralPath $icon) { Set-ItemProperty -Path $aumidKey -Name 'IconUri' -Value $icon }

# --- 5. taskfold:// protocol ----------------------------------------------------------------------------------------
$proto = 'HKCU:\Software\Classes\taskfold'
New-Item -Path $proto -Force | Out-Null
Set-ItemProperty -Path $proto -Name '(default)' -Value 'URL:Taskfold Protocol'
Set-ItemProperty -Path $proto -Name 'URL Protocol' -Value ''
New-Item -Path "$proto\DefaultIcon" -Force | Out-Null
Set-ItemProperty -Path "$proto\DefaultIcon" -Name '(default)' -Value ('"{0}",0' -f $target)
New-Item -Path "$proto\shell\open\command" -Force | Out-Null
Set-ItemProperty -Path "$proto\shell\open\command" -Name '(default)' -Value ('"{0}" "%1"' -f $target)

# --- 6. Open at sign-in (optional) ----------------------------------------------------------------------------------
if ($Startup) {
    $run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
    Set-ItemProperty -Path $run -Name 'Taskfold' -Value ('"{0}" --background' -f $target)
    Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run' -Name 'Taskfold' -ErrorAction SilentlyContinue
    Write-Host 'Registered Open at sign-in.'
}

Write-Host "Installed Taskfold to $InstallDir"
if (-not $NoLaunch) { Start-Process -FilePath $target }
