using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DiarioDeDecisiones.Services;

/// <summary>
/// Minimal zero-dependency Windows DPAPI (CurrentUser) wrapper via crypt32.dll.
/// </summary>
public static class DpapiHelper
{
    private const int CryptprotectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static string Protect(string? plainText)
    {
        if (string.IsNullOrEmpty(plainText))
            return "";
        var bytes = Encoding.UTF8.GetBytes(plainText);
        var inBlob = new DataBlob { cbData = bytes.Length, pbData = Marshal.AllocHGlobal(bytes.Length) };
        var outBlob = new DataBlob();
        try
        {
            Marshal.Copy(bytes, 0, inBlob.pbData, bytes.Length);
            if (!CryptProtectData(ref inBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptprotectUiForbidden, out outBlob))
                return "";
            var protectedBytes = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, protectedBytes, 0, outBlob.cbData);
            return "dpapi:" + Convert.ToBase64String(protectedBytes);
        }
        finally
        {
            Array.Clear(bytes, 0, bytes.Length);
            Marshal.FreeHGlobal(inBlob.pbData);
            if (outBlob.pbData != IntPtr.Zero)
                LocalFree(outBlob.pbData);
        }
    }

    public static string Unprotect(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return "";
        if (!stored.StartsWith("dpapi:", StringComparison.Ordinal))
            return stored;
        byte[] cipher;
        try
        {
            cipher = Convert.FromBase64String(stored["dpapi:".Length..]);
        }
        catch (FormatException)
        {
            return "";
        }
        return UnprotectRawBytes(cipher, Encoding.UTF8);
    }

    public static string TryReadLegacyToretoDpapiToken()
    {
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var path = Path.Combine(local, "Diario de decisiones", "toreto-token.dpapi");
            if (!File.Exists(path))
                return "";
            var hex = File.ReadAllText(path).Trim();
            if (hex.Length == 0 || hex.Length % 2 != 0)
                return "";
            var encrypted = Convert.FromHexString(hex);
            return UnprotectRawBytes(encrypted, Encoding.Unicode);
        }
        catch
        {
            return "";
        }
    }

    private static string UnprotectRawBytes(byte[] cipher, Encoding encoding)
    {
        var inBlob = new DataBlob { cbData = cipher.Length, pbData = Marshal.AllocHGlobal(cipher.Length) };
        var outBlob = new DataBlob();
        try
        {
            Marshal.Copy(cipher, 0, inBlob.pbData, cipher.Length);
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptprotectUiForbidden, out outBlob))
                return "";
            var plainBytes = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, plainBytes, 0, outBlob.cbData);
            try { return encoding.GetString(plainBytes); }
            finally { Array.Clear(plainBytes, 0, plainBytes.Length); }
        }
        finally
        {
            Marshal.FreeHGlobal(inBlob.pbData);
            if (outBlob.pbData != IntPtr.Zero)
                LocalFree(outBlob.pbData);
        }
    }
}
