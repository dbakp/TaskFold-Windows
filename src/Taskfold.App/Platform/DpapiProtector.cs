using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Taskfold.Core;

namespace Taskfold.App.Platform;

/// <summary>DPAPI (CryptProtectData, current-user scope) as an <see cref="ISecretProtector"/>. Windows only.</summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiProtector : ISecretProtector
{
    /// <inheritdoc />
    public byte[] Protect(byte[] plain, byte[] entropy) => Transform(plain, entropy, protect: true);

    /// <inheritdoc />
    public byte[] Unprotect(byte[] protectedData, byte[] entropy) => Transform(protectedData, entropy, protect: false);

    private static byte[] Transform(byte[] input, byte[] entropy, bool protect)
    {
        var inHandle = GCHandle.Alloc(input.Length == 0 ? new byte[1] : input, GCHandleType.Pinned);
        var entHandle = GCHandle.Alloc(entropy.Length == 0 ? new byte[1] : entropy, GCHandleType.Pinned);
        var output = new Win32.DataBlob();
        try
        {
            var data = new Win32.DataBlob { cbData = (uint)input.Length, pbData = inHandle.AddrOfPinnedObject() };
            var ent = new Win32.DataBlob { cbData = (uint)entropy.Length, pbData = entHandle.AddrOfPinnedObject() };
            // CurrentUser scope is the default (no CRYPTPROTECT_LOCAL_MACHINE); UI is forbidden so it never prompts.
            var ok = protect
                ? Win32.CryptProtectData(ref data, null, ref ent, IntPtr.Zero, IntPtr.Zero, Win32.CRYPTPROTECT_UI_FORBIDDEN, out output)
                : Win32.CryptUnprotectData(ref data, IntPtr.Zero, ref ent, IntPtr.Zero, IntPtr.Zero, Win32.CRYPTPROTECT_UI_FORBIDDEN, out output);
            if (!ok) throw new CryptographicException(new Win32Exception(Marshal.GetLastPInvokeError()).Message);
            var result = new byte[output.cbData];
            Marshal.Copy(output.pbData, result, 0, result.Length);
            return result;
        }
        finally
        {
            if (output.pbData != IntPtr.Zero) Win32.LocalFree(output.pbData);
            inHandle.Free();
            entHandle.Free();
        }
    }
}
