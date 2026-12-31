using System.Runtime.InteropServices;
using System.Text;

namespace WTG0.SelectionProbe.Core;

/// <summary>
/// Encrypts and decrypts user secrets via Windows DPAPI (CurrentUser scope, crypt32.dll)
/// without external NuGet dependencies. Never persists plaintext secrets.
/// </summary>
public static class SecretProtector
{
    private const int CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    public static string? Protect(string? plaintext)
    {
        if (string.IsNullOrWhiteSpace(plaintext)) return null;
        byte[] input = Encoding.UTF8.GetBytes(plaintext.Trim());
        var inBlob = ToBlob(input);
        var outBlob = default(DataBlob);
        try
        {
            if (!CryptProtectData(ref inBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
                throw new InvalidOperationException($"DPAPI 加密失败 (0x{Marshal.GetLastWin32Error():X8})。");
            byte[] protectedBytes = new byte[outBlob.Size];
            Marshal.Copy(outBlob.Data, protectedBytes, 0, outBlob.Size);
            return Convert.ToBase64String(protectedBytes);
        }
        finally
        {
            if (inBlob.Data != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.Data);
            if (outBlob.Data != IntPtr.Zero) LocalFree(outBlob.Data);
        }
    }

    public static string? Unprotect(string? protectedBase64)
    {
        if (string.IsNullOrWhiteSpace(protectedBase64)) return null;
        byte[] encrypted;
        try { encrypted = Convert.FromBase64String(protectedBase64); }
        catch (FormatException) { return null; }

        var inBlob = ToBlob(encrypted);
        var outBlob = default(DataBlob);
        try
        {
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
                return null;
            byte[] plainBytes = new byte[outBlob.Size];
            Marshal.Copy(outBlob.Data, plainBytes, 0, outBlob.Size);
            return Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            if (inBlob.Data != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.Data);
            if (outBlob.Data != IntPtr.Zero) LocalFree(outBlob.Data);
        }
    }

    private static DataBlob ToBlob(byte[] bytes)
    {
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return new DataBlob { Size = bytes.Length, Data = ptr };
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn, string? description, IntPtr optionalEntropy, IntPtr reserved,
        IntPtr promptStruct, int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn, IntPtr description, IntPtr optionalEntropy, IntPtr reserved,
        IntPtr promptStruct, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr handle);
}
