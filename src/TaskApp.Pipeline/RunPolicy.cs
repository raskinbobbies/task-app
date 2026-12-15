namespace TaskApp.Pipeline;

/// <summary>Whether the model may run now. Manual captures don't go through the model, so they never ask.</summary>
public interface IRunPolicy
{
    RunDecision Evaluate();
}

/// <param name="Reason">One line for the status bar, e.g. "Waiting for power or idle".</param>
public sealed record RunDecision(bool Allowed, string Reason)
{
    public static RunDecision Yes(string reason) => new(true, reason);
    public static RunDecision No(string reason) => new(false, reason);
}

/// <summary>Machine state the policy reads. Windows: <see cref="WindowsSystemConditions"/>; tests use a fake.</summary>
public interface ISystemConditions
{
    /// <summary>True when plugged in. False on battery or when unknown.</summary>
    bool OnAcPower { get; }

    /// <summary>Time since the last keyboard or mouse input.</summary>
    TimeSpan IdleFor { get; }
}

/// <summary>Runs on AC power, when the user has been idle long enough, or for a while after "run now".</summary>
// TODO(meetings PR): don't run the model during a calendar meeting (screen sharing, fan noise), even on AC power.
public sealed class ConditionsRunPolicy(ISystemConditions system, TimeSpan minIdle, TimeProvider? clock = null) : IRunPolicy
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private long _runNowUntilTicks;

    /// <summary>The reason given on battery; the status line offers "Read now" for it.</summary>
    public const string OnBattery = "On battery: waiting until plugged in or idle";

    /// <summary>Lets the worker run regardless of power and idle for <paramref name="duration"/> (default 30 min).</summary>
    public void RunNow(TimeSpan? duration = null) =>
        Interlocked.Exchange(ref _runNowUntilTicks, (_clock.GetUtcNow() + (duration ?? TimeSpan.FromMinutes(30))).UtcTicks);

    public RunDecision Evaluate()
    {
        if (_clock.GetUtcNow().UtcTicks < Interlocked.Read(ref _runNowUntilTicks)) return RunDecision.Yes("Run now");
        if (system.OnAcPower) return RunDecision.Yes("On power");
        if (system.IdleFor >= minIdle) return RunDecision.Yes("Idle");
        return RunDecision.No(OnBattery);
    }
}
