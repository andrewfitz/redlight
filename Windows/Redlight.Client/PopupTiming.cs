using System.Diagnostics.Tracing;

namespace Redlight.Client;

[EventSource(Name = "Redlight-Windows-Popup")]
public sealed class PopupTiming : EventSource
{
    public static readonly PopupTiming Log = new();

    private PopupTiming() { }

    [Event(1)]
    public void Milestone(string phase)
    {
        if (IsEnabled())
            WriteEvent(1, phase);
    }
}
