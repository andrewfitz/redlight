using Redlight.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Redlight.Client;

internal static class HostAuthenticode
{
    // Release clients require an independently verified host from their publisher.
    // A local unsigned build remains usable from its own output directory.
    internal static void VerifySibling(string path, FileStream host)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var client = Environment.ProcessPath;
        using var clientSigner = client is null ? null : ReadSigner(client);
        if (clientSigner is null)
            return;

        using var executable = File.OpenRead(client!);
        if (!Authenticode.SameVerifiedPublisher(client!, executable.SafeFileHandle, path, host.SafeFileHandle))
            throw new UnauthorizedAccessException("Redlight's command host failed publisher verification.");
    }

    private static X509Certificate? ReadSigner(string path)
    {
        try
        {
// X509CertificateLoader handles certificate blobs, not Signed PE files.
#pragma warning disable SYSLIB0057
            return X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
