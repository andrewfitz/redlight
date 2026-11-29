using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32.SafeHandles;

namespace Redlight.Security;

internal static class Authenticode
{
    private const int CacheOnlyUrlRetrieval = 0x1000;
    private const int CheckChainExceptRoot = 0x80;
    private const int NoRevocationCheck = 0x10;
    private const int DisableMd2Md4 = 0x2000;
    private const uint RevocationUnknown = 0x80092012;
    private const uint RevocationOffline = 0x80092013;
    private const uint RevocationCheckFailed = 0x800B010E;

    internal static bool SameVerifiedPublisher(string host, SafeFileHandle hostHandle, string script, SafeFileHandle scriptHandle)
    {
        using var hostSigner = VerifiedSigner(host, hostHandle);
        using var scriptSigner = VerifiedSigner(script, scriptHandle);
        return hostSigner is not null && scriptSigner is not null &&
            hostSigner.RawDataMemory.Span.SequenceEqual(scriptSigner.RawDataMemory.Span);
    }

    private static X509Certificate2? VerifiedSigner(string path, SafeFileHandle handle)
    {
        var certificate = Verify(path, handle, CheckChainExceptRoot, out int result);
        // Local launcher trust cannot depend on a network request while the host is
        // answering an IPC command. Only retry when revocation data is unavailable.
        // A known revocation or any other trust error still prevents script execution.
        return (uint)result is RevocationUnknown or RevocationOffline or RevocationCheckFailed
            ? Verify(path, handle, NoRevocationCheck, out _) : certificate;
    }

    private static X509Certificate2? Verify(string path, SafeFileHandle handle, int revocationPolicy, out int result)
    {
        var file = new TrustFile { Size = Marshal.SizeOf<TrustFile>(), Path = path, FileHandle = handle.DangerousGetHandle() };
        var filePointer = Marshal.AllocHGlobal(file.Size);
        Marshal.StructureToPtr(file, filePointer, false);
        var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
        var data = new TrustData
        {
            Size = Marshal.SizeOf<TrustData>(), File = filePointer, UiChoice = 2, UnionChoice = 1,
            StateAction = 1, Flags = CacheOnlyUrlRetrieval | DisableMd2Md4 | revocationPolicy
        };
        try
        {
            result = WinVerifyTrust(-1, ref action, ref data);
            if (result != 0)
                return null;
            nint provider = WTHelperProvDataFromStateData(data.State);
            nint signer = provider == 0 ? 0 : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
            nint certificate = signer == 0 ? 0 : WTHelperGetProvCertFromChain(signer, 0);
            if (certificate == 0)
                return null;
            var context = Marshal.PtrToStructure<ProviderCertificate>(certificate).CertificateContext;
            return context == 0 ? null : new X509Certificate2(context);
        }
        finally
        {
            data.StateAction = 2;
            WinVerifyTrust(-1, ref action, ref data);
            Marshal.DestroyStructure<TrustFile>(filePointer);
            Marshal.FreeHGlobal(filePointer);
        }
    }

    // Only the header of CRYPT_PROVIDER_CERT is needed to copy the verified certificate.
    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderCertificate
    {
        public uint Size;
        public nint CertificateContext;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustFile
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

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperProvDataFromStateData(nint state);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperGetProvSignerFromChain(nint provider, uint index,
        [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterSignerIndex);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern nint WTHelperGetProvCertFromChain(nint signer, uint index);
}
