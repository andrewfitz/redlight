using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Redlight.Client;

internal static class HostAuthenticode
{
    // Release clients require an independently verified host from their publisher.
    // A local unsigned build remains usable from its own output directory.
    internal static void VerifySibling(string path)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var client = Environment.ProcessPath;
        using var clientSigner = client is null ? null : ReadSigner(client);
        if (clientSigner is null)
            return;

        using var hostSigner = ReadSigner(path);
        if (hostSigner is null || !hostSigner.GetRawCertData().AsSpan().SequenceEqual(clientSigner.GetRawCertData()) || !VerifyTrust(path))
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

    private static bool VerifyTrust(string path)
    {
        var fileInfo = new FileInfo { Size = Marshal.SizeOf<FileInfo>(), Path = path };
        var file = Marshal.AllocHGlobal(fileInfo.Size);
        Marshal.StructureToPtr(fileInfo, file, false);
        try
        {
            var policy = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
            var data = new TrustData
            {
                Size = Marshal.SizeOf<TrustData>(),
                UiChoice = 2,      // WTD_UI_NONE
                UnionChoice = 1,   // WTD_CHOICE_FILE
                File = file,
                Flags = 0x00001000 // WTD_CACHE_ONLY_URL_RETRIEVAL
            };
            return WinVerifyTrust(new IntPtr(-1), ref policy, ref data) == 0;
        }
        finally
        {
            Marshal.DestroyStructure<FileInfo>(file);
            Marshal.FreeHGlobal(file);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileInfo
    {
        public int Size;
        [MarshalAs(UnmanagedType.LPWStr)] public string Path;
        public nint FileHandle;
        public nint KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public int Size;
        public nint PolicyData;
        public nint SipClientData;
        public int UiChoice;
        public int RevocationChecks;
        public int UnionChoice;
        public nint File;
        public int StateAction;
        public nint State;
        public nint UrlReference;
        public int Flags;
        public int UiContext;
        public nint SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(nint hwnd, ref Guid action, ref TrustData data);
}
