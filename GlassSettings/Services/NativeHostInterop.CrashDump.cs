using System.Runtime.InteropServices;

namespace GlassSettings.Services;

public static partial class NativeHostInterop
{
    public static int AnalyzeCrashDumpNative(
        string dumpPath,
        string? symbolPath,
        bool allowRemoteSymbols,
        out string? utf8Json)
    {
        utf8Json = null;
        if (string.IsNullOrWhiteSpace(dumpPath))
            return unchecked((int)0x80070057);

        var hr = Native_AnalyzeCrashDumpV1(
            dumpPath,
            symbolPath,
            allowRemoteSymbols,
            out var ptr,
            out var byteLen);

        if (ptr != IntPtr.Zero)
        {
            try
            {
                if (hr >= 0 && byteLen > 0)
                    utf8Json = Marshal.PtrToStringUTF8(ptr, checked((int)byteLen));
            }
            finally
            {
                Native_FreeCrashDumpText(ptr);
            }
        }

        return hr;
    }

    public static int VerifyAuthenticodeFile(string filePath, out string signer)
    {
        signer = string.Empty;
        if (string.IsNullOrWhiteSpace(filePath))
            return unchecked((int)0x80070057);

        var buf = new char[256];
        var hr = Native_VerifyAuthenticodeFile(filePath, buf, (uint)buf.Length);
        if (hr >= 0)
        {
            var nul = Array.IndexOf(buf, '\0');
            signer = nul >= 0 ? new string(buf, 0, nul) : new string(buf);
        }

        return hr;
    }

    [DllImport(Dll, EntryPoint = "GlassSettings_AnalyzeCrashDumpV1", CharSet = CharSet.Unicode)]
    private static extern int Native_AnalyzeCrashDumpV1(
        string dumpPath,
        string? symbolPath,
        [MarshalAs(UnmanagedType.Bool)] bool allowRemoteSymbols,
        out IntPtr outUtf8Json,
        out uint outByteLen);

    [DllImport(Dll, EntryPoint = "GlassSettings_FreeCrashDumpText")]
    private static extern void Native_FreeCrashDumpText(IntPtr ptr);

    [DllImport(Dll, EntryPoint = "GlassSettings_VerifyAuthenticodeFile", CharSet = CharSet.Unicode)]
    private static extern int Native_VerifyAuthenticodeFile(
        string filePath,
        [Out] char[] signerOut,
        uint cchSigner);
}
