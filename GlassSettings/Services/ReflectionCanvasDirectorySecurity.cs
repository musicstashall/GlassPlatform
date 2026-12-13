namespace GlassSettings.Services;

using System.ComponentModel;
using System.Runtime.InteropServices;

/// <summary>Creates each user's ProgramData canvas directory, granting OpenGlass DWM read access.</summary>
internal static class ReflectionCanvasDirectorySecurity
{
    private const uint DaclSecurityInformation = 0x00000004;
    private const uint ProtectedDaclSecurityInformation = 0x80000000;
    private const uint SddlRevision1 = 1;
    private const int ErrorAlreadyExists = 183;

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public uint Length;
        public IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true,
        EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(
        string stringSecurityDescriptor, uint revision, out IntPtr securityDescriptor, out uint securityDescriptorSize);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SetFileSecurityW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileSecurity(string fileName, uint securityInformation, IntPtr securityDescriptor);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateDirectoryW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, ref SecurityAttributes securityAttributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr memory);

    public static void EnsurePrivateDirectory(string directory, string userSid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(userSid);

        // OpenGlass is injected into DWM, whose Window Manager SID needs RX on
        // Presets assets (the OpenGlass installer grants this on its Presets tree).
        // Keep other users out of this SID-scoped directory.
        var securityDescriptorText =
            $"D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FA;;;{userSid})(A;OICI;GRGX;;;S-1-5-90-0)";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(
                securityDescriptorText, SddlRevision1, out var descriptor, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the reflection-directory security descriptor.");

        try
        {
            var attributes = new SecurityAttributes
            {
                Length = (uint)Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = descriptor,
                InheritHandle = false
            };
            if (!CreateDirectory(directory, ref attributes))
            {
                var error = Marshal.GetLastWin32Error();
                if (error != ErrorAlreadyExists)
                    throw new Win32Exception(error, "Could not create the current user's reflection directory.");
            }

            if (!Directory.Exists(directory))
                throw new IOException("The current user's reflection path is not a directory.");
            ReflectionCanvasPath.EnsureNoReparsePoints(directory);
            if (!SetFileSecurity(directory,
                    DaclSecurityInformation | ProtectedDaclSecurityInformation, descriptor))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not secure the current user's reflection directory.");
        }
        finally
        {
            _ = LocalFree(descriptor);
        }
    }
}
