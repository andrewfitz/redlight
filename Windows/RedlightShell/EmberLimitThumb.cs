using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace RedlightShell;

internal sealed class EmberLimitThumb : ContentControl
{
    internal required Func<double> Read { get; init; }
    internal required Action<double> Write { get; init; }
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    internal void RaiseValueChanged(double previous, double current)
    {
        if (previous != current)
            FrameworkElementAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(
                RangeValuePatternIdentifiers.ValueProperty, previous, current);
    }

    private sealed class Peer(EmberLimitThumb thumb) : FrameworkElementAutomationPeer(thumb), IRangeValueProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
        protected override object GetPatternCore(PatternInterface pattern) =>
            pattern == PatternInterface.RangeValue ? this : base.GetPatternCore(pattern);
        public bool IsReadOnly => !thumb.IsEnabled;
        public double Value => thumb.Read();
        public double Minimum => 0;
        public double Maximum => 100;
        public double SmallChange => 1;
        public double LargeChange => 10;
        public void SetValue(double value)
        {
            if (!IsReadOnly && double.IsFinite(value)) thumb.Write(value);
        }
    }
}
