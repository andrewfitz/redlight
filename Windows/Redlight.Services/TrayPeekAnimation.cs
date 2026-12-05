namespace Redlight.Services;

internal sealed class TrayPeekAnimation
{
    private const int SwapMilliseconds = 200, GazeMilliseconds = 1800;
    internal const int GazeSteps = 8;
    private static readonly double GazeLimit = Math.Tanh(2.4);

    private double amount, gaze;
    private long last, gazeStart;
    private bool target;

    internal bool IsRunning { get; private set; }
    internal (double Amount, double Gaze) Frame
    {
        get
        {
            double frameAmount = Math.Round(amount * 12) / 12;
            return (frameAmount, frameAmount == 0 ? 0 : Math.Round(gaze * GazeSteps) / GazeSteps);
        }
    }

    internal void Set(bool peeking, bool animate, long now)
    {
        if (!animate)
        {
            target = peeking;
            amount = peeking ? 1 : 0;
            gaze = 0;
            IsRunning = false;
            return;
        }
        if (target == peeking && IsRunning)
            return;
        if (IsRunning)
            AdvanceAmount(now);
        if (peeking && (amount == 0 || !IsRunning))
        {
            gazeStart = now;
            gaze = 0;
        }
        target = peeking;
        last = now;
        IsRunning = target || amount > 0;
    }

    internal void Tick(long now)
    {
        if (!IsRunning)
            return;

        AdvanceAmount(now);
        if (target)
        {
            double phase = (now - gazeStart) % GazeMilliseconds / (double)GazeMilliseconds;
            gaze = Math.Tanh(2.4 * Math.Sin(2 * Math.PI * phase)) / GazeLimit;
        }
        else if (amount == 0)
        {
            gaze = 0;
            IsRunning = false;
        }
    }

    private void AdvanceAmount(long now)
    {
        double step = (now - last) / (double)SwapMilliseconds;
        amount = Math.Clamp(amount + (target ? step : -step), 0, 1);
        last = now;
    }
}
