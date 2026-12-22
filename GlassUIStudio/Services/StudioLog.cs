using System.IO.Pipes;
using System.Text;

namespace GlassUIStudio.Services;

/// <summary>
/// Best-effort client for LogViewer's \\.\pipe\GlassPlatform.Log protocol
/// (MessageHeader + UTF-16 LogLine). If LogViewer is not running, messages are
/// dropped and reconnection is throttled.
/// </summary>
public static class StudioLog
{
    private const string PipeName = "GlassPlatform.Log";
    private static readonly object Gate = new();
    private static NamedPipeClientStream? _pipe;
    private static long _nextConnectUtcTicks;

    public static void Trace(string message) => Write(0, message);
    public static void Info(string message) => Write(1, message);
    public static void Warn(string message) => Write(2, message);
    public static void Error(string message) => Write(3, message);

    private static void Write(int level, string message)
    {
        var line = "[GlassUIStudio] " + message;
        System.Diagnostics.Debug.WriteLine(line);
        try
        {
            lock (Gate)
            {
                if (_pipe is null || !_pipe.IsConnected)
                {
                    var now = DateTime.UtcNow.Ticks;
                    if (now < _nextConnectUtcTicks)
                        return;
                    _pipe?.Dispose();
                    _pipe = null;
                    var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.None,
                        System.Security.Principal.TokenImpersonationLevel.Identification);
                    try
                    {
                        pipe.Connect(30);
                    }
                    catch
                    {
                        pipe.Dispose();
                        _nextConnectUtcTicks = DateTime.UtcNow.AddSeconds(2).Ticks;
                        return;
                    }
                    _pipe = pipe;
                }

                var payload = Encoding.Unicode.GetBytes(line + "\0");
                const int headerSize = 12;
                var packet = new byte[headerSize + payload.Length];
                BitConverter.TryWriteBytes(packet.AsSpan(0, 4), (uint)packet.Length);
                var flags = (ushort)(0x0001 | ((level & 0xFF) << 8)); // WideChar | level
                BitConverter.TryWriteBytes(packet.AsSpan(4, 2), (ushort)2); // MessageType::LogLine
                BitConverter.TryWriteBytes(packet.AsSpan(6, 2), flags);
                BitConverter.TryWriteBytes(packet.AsSpan(8, 4), NativeMethods.GetCurrentThreadId());
                Buffer.BlockCopy(payload, 0, packet, headerSize, payload.Length);
                _pipe.Write(packet, 0, packet.Length);
                _pipe.Flush();
            }
        }
        catch
        {
            lock (Gate)
            {
                _pipe?.Dispose();
                _pipe = null;
                _nextConnectUtcTicks = DateTime.UtcNow.AddSeconds(2).Ticks;
            }
        }
    }
}
