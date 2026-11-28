using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;

namespace Redlight.Client;

public static class PipeProtocol
{
    public const int Version = 9;
    public const int MaximumFrameBytes = 256 * 1024;
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 32
    };

    public static string SessionName()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Redlight's desktop host runs on Windows.");

        using var user = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        var sid = user.User?.Value ?? throw new InvalidOperationException("Cannot identify the current Windows user.");
        return $"Redlight.Command.{sid}.{process.SessionId}";
    }

    public static async Task<byte[]> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var size = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(size, cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(size);
        if (length <= 0 || length > MaximumFrameBytes)
            throw new InvalidDataException("Invalid frame length. Command frames must be 1 byte to 256 KiB.");

        var payload = GC.AllocateUninitializedArray<byte>(length);
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return payload;
    }

    public static async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (payload.Length == 0 || payload.Length > MaximumFrameBytes)
            throw new InvalidDataException("Invalid frame length. Command frames must be 1 byte to 256 KiB.");

        var size = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(size, payload.Length);
        await stream.WriteAsync(size, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
