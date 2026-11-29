using System.Runtime.InteropServices;

namespace Redlight.Output;

internal static unsafe partial class DisplayConfiguration
{
    internal static bool TryGetSdrWhiteLevel(Output output, out uint level)
    {
        const uint getSdrWhiteLevel = 11;
        var request = new SdrWhiteLevel
        {
            Header = new(getSdrWhiteLevel, (uint)sizeof(SdrWhiteLevel), output.TargetAdapter, output.TargetId)
        };
        level = 0;
        if (output.Mode != ColorMode.Hdr || DisplayConfigGetDeviceInfo(&request.Header) != 0 ||
            request.Level is 0 or > HdrTint.MaximumSdrWhiteLevel)
            return false;

        // Windows expresses the SDR white level as thousandths of the 80-nit reference.
        level = request.Level;
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SdrWhiteLevel
    {
        internal DeviceHeader Header;
        internal uint Level;
    }
}
