namespace Redlight.Services;

internal static class TrayNotification
{
    internal const uint IconId = 1;

    internal static bool IsContextMenu(bool version4, nuint wParam, nint lParam) => version4
        ? (uint)lParam >> 16 == IconId && ((uint)lParam & 0xffff) == 0x007b // WM_CONTEXTMENU
        : wParam == IconId && lParam == 0x0205; // WM_RBUTTONUP

    internal static bool IsActivation(bool version4, nuint wParam, nint lParam)
    {
        if (!version4)
            return wParam == IconId && lParam == 0x202; // WM_LBUTTONUP

        uint notification = (uint)lParam;
        // NIN_SELECT and NIN_KEYSELECT cover primary and keyboard activation. Win32
        // can send raw mouse messages as well; processing those would toggle twice.
        return notification >> 16 == IconId && (notification & 0xffff) is 0x400 or 0x401;
    }
}
