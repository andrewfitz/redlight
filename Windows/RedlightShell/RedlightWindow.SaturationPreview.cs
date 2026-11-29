using Microsoft.UI.Xaml;

namespace RedlightShell;

internal sealed partial class RedlightWindow
{
    private const string SaturationPreviewKey = "saturation-preview";
    private bool saturationPreviewActive;
    private readonly DispatcherTimer saturationRenewal = new() { Interval = TimeSpan.FromMilliseconds(500) };

    private void WireSaturationPreview()
    {
        saturation.SliderInteractionStarted += () =>
        {
            if (!connected || capturingAppRuleContext || sliderGestureRule is not null || Bool(status, "saturationEnabled"))
                return;
            saturationPreviewActive = true;
            QueueSaturationPreview(saturation.Value);
            saturationRenewal.Start();
        };
        saturation.SliderInteractionEnded += EndSaturationPreview;
        saturationRenewal.Tick += (_, _) => QueueSaturationPreview(saturation.Value);
        Closed += (_, _) => saturationRenewal.Stop();
    }

    private void EndSaturationPreview()
    {
        if (!saturationPreviewActive)
            return;
        saturationPreviewActive = false;
        saturationRenewal.Stop();
        if (connected)
            QueueSaturationPreview(null);
    }

    private void QueueSaturationPreview(double? value)
    {
        if (!value.HasValue)
            pending.Remove(SaturationPreviewKey);
        pending[SaturationPreviewKey] = new SaturationPreviewCommand(value);
        ScheduleInputWrite();
    }

    private sealed record SaturationPreviewCommand(double? Value)
    {
        public string Command => "saturationPreview";
    }
}
