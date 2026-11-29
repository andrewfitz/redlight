namespace Redlight.Engine;

public enum LearningActionKind { Sample, Tick, Nudge, Reset, Restore, Disable, Enable, Preset, ResetChannel, SetLimits }
public enum LearningChannel { Color, Whitepoint, Both }

public sealed record LearningAction(
    LearningActionKind Kind = LearningActionKind.Sample,
    LearningChannel Channel = LearningChannel.Both,
    double? Value = null,
    double? OtherValue = null,
    bool Slider = false,
    bool Attended = false,
    bool Away = false,
    bool Active = true,
    double ColorOffset = 0,
    double WhitepointOffset = 0,
    bool CloseDayIfDue = false,
    bool? UpperLimit = null);

public sealed record LearnedAutoResult(
    AutoSample Sample, LimitStatus Limits, string State, LearningStatus Learning,
    double ColorOffset, double WhitepointOffset, bool StateUnavailable = false, bool DayClosed = false);

public interface ILearnedAutoCalculator : IAutoCalculator
{
    LearnedAutoResult EvaluateLearning(AutoInput input, string? state, LearningAction action);
}
