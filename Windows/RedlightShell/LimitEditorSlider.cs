using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace RedlightShell;

internal sealed class LimitEditorSlider : Slider
{
    private readonly Func<double, string> format;

    internal LimitEditorSlider(Func<double, string> format)
    {
        this.format = format;
        ValueChanged += (_, change) => FrameworkElementAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(
            ValuePatternIdentifiers.ValueProperty, format(change.OldValue), format(change.NewValue));
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    // Keep Slider's writable RangeValue and real endpoints. Its formatted Value
    // describes the setting, which can differ from progress along this shorter track.
    private sealed class Peer(LimitEditorSlider slider) : SliderAutomationPeer(slider), IValueProvider
    {
        protected override object GetPatternCore(PatternInterface pattern) =>
            pattern == PatternInterface.Value ? this : base.GetPatternCore(pattern);

        string IValueProvider.Value => slider.format(slider.Value);
        bool IValueProvider.IsReadOnly => true;
        void IValueProvider.SetValue(string value) => throw new InvalidOperationException("Use the numeric range to change this limit.");
    }
}
