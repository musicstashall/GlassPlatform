using System.Runtime.InteropServices;

namespace GlassSettings.Services;

public static partial class NativeHostInterop
{
    public static int AnalyzeCrashDumpNative(
        string dumpPath,
        string? symbolPath,
        bool allowRemoteSymbols,
        out string? utf8Json) => AnalyzeCrashDumpNative(dumpPath, symbolPath, allowRemoteSymbols, out utf8Json, null);

    internal static int AnalyzeCrashDumpNative(
        string dumpPath,
        string? symbolPath,
        bool allowRemoteSymbols,
        out string? utf8Json,
        Action<CrashDumpNativeProgressKind, int, int, string?>? progress)
    {
        utf8Json = null;
        if (string.IsNullOrWhiteSpace(dumpPath))
            return unchecked((int)0x80070057);

        NativeCrashProgressCallback? callback = null;
        if (progress is not null)
        {
            callback = (_, kind, current, total, name) =>
            {
                try
                {
                    if (kind >= (uint)CrashDumpNativeProgressKind.Module && kind <= (uint)CrashDumpNativeProgressKind.Complete)
                        progress((CrashDumpNativeProgressKind)kind, (int)Math.Min(current, (uint)int.MaxValue),
                            (int)Math.Min(total, (uint)int.MaxValue), name == IntPtr.Zero ? null : Marshal.PtrToStringUni(name));
                }
                catch
                {
                    // Progress must never escape across a native callback boundary.
                }
            };
        }

        IntPtr ptr;
        uint byteLen;
        int hr;
        if (callback is null)
            hr = Native_AnalyzeCrashDumpV1(dumpPath, symbolPath, allowRemoteSymbols, out ptr, out byteLen);
        else
        {
            try
            {
                hr = Native_AnalyzeCrashDumpV2(dumpPath, symbolPath, allowRemoteSymbols, callback, IntPtr.Zero, out ptr, out byteLen);
            }
            catch (EntryPointNotFoundException)
            {
                hr = Native_AnalyzeCrashDumpV1(dumpPath, symbolPath, allowRemoteSymbols, out ptr, out byteLen);
            }
        }
        GC.KeepAlive(callback);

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

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void NativeCrashProgressCallback(IntPtr context, uint kind, uint current, uint total, IntPtr name);

    [DllImport(Dll, EntryPoint = "GlassSettings_AnalyzeCrashDumpV1", CharSet = CharSet.Unicode)]
    private static extern int Native_AnalyzeCrashDumpV1(
        string dumpPath,
        string? symbolPath,
        [MarshalAs(UnmanagedType.Bool)] bool allowRemoteSymbols,
        out IntPtr outUtf8Json,
        out uint outByteLen);

    [DllImport(Dll, EntryPoint = "GlassSettings_AnalyzeCrashDumpV2", CharSet = CharSet.Unicode)]
    private static extern int Native_AnalyzeCrashDumpV2(
        string dumpPath,
        string? symbolPath,
        [MarshalAs(UnmanagedType.Bool)] bool allowRemoteSymbols,
        NativeCrashProgressCallback progress,
        IntPtr context,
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
