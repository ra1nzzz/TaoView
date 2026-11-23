using System.Runtime.InteropServices;
using System.Text;

namespace TaoView.Native;

/// <summary>
/// Zero-dependency native Windows DPAPI (CurrentUser scope) encryption helper via crypt32.dll.
/// Used to protect GitHub Personal Access Tokens at rest in config.json (never stored in plaintext).
/// </summary>
public static class DpapiHelper
{
    private const uint CRYPTPROTECT_UI_FORBIDDEN = 0x01;
    private static readonly byte[] AppEntropy = Encoding.UTF8.GetBytes("TaoView.QuickNotes.GitHubSync.v1");

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public nint pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        nint ppszDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint LocalFree(nint hMem);

    public static string ProtectToBase64(string? plaintext)
    {
        if (string.IsNullOrEmpty(plaintext)) return string.Empty;

        byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var inBlob = AllocBlob(plainBytes);
        var entropyBlob = AllocBlob(AppEntropy);
        DATA_BLOB outBlob = default;

        try
        {
            if (!CryptProtectData(ref inBlob, "TaoViewToken", ref entropyBlob, nint.Zero, nint.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
            {
                return string.Empty;
            }

            if (outBlob.cbData <= 0 || outBlob.pbData == nint.Zero)
                return string.Empty;

            byte[] cipher = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, cipher, 0, outBlob.cbData);
            return Convert.ToBase64String(cipher);
        }
        finally
        {
            FreeHGlobalBlob(inBlob);
            FreeHGlobalBlob(entropyBlob);
            if (outBlob.pbData != nint.Zero) LocalFree(outBlob.pbData);
        }
    }

    public static string UnprotectFromBase64(string? protectedBase64)
    {
        if (string.IsNullOrWhiteSpace(protectedBase64)) return string.Empty;

        byte[] cipherBytes;
        try
        {
            cipherBytes = Convert.FromBase64String(protectedBase64.Trim());
        }
        catch
        {
            return string.Empty;
        }

        if (cipherBytes.Length == 0) return string.Empty;

        var inBlob = AllocBlob(cipherBytes);
        var entropyBlob = AllocBlob(AppEntropy);
        DATA_BLOB outBlob = default;

        try
        {
            if (!CryptUnprotectData(ref inBlob, nint.Zero, ref entropyBlob, nint.Zero, nint.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
            {
                return string.Empty;
            }

            if (outBlob.cbData <= 0 || outBlob.pbData == nint.Zero)
                return string.Empty;

            byte[] plain = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, plain, 0, outBlob.cbData);
            return Encoding.UTF8.GetString(plain);
        }
        finally
        {
            FreeHGlobalBlob(inBlob);
            FreeHGlobalBlob(entropyBlob);
            if (outBlob.pbData != nint.Zero) LocalFree(outBlob.pbData);
        }
    }

    private static DATA_BLOB AllocBlob(byte[] data)
    {
        nint ptr = Marshal.AllocHGlobal(data.Length);
        Marshal.Copy(data, 0, ptr, data.Length);
        return new DATA_BLOB { cbData = data.Length, pbData = ptr };
    }

    private static void FreeHGlobalBlob(DATA_BLOB blob)
    {
        if (blob.pbData != nint.Zero)
        {
            Marshal.FreeHGlobal(blob.pbData);
        }
    }
}
