namespace Vega.Contracts.Threading;

/// <summary>
/// Schedules work that must execute on Terraria's authoritative game thread.
/// </summary>
public interface IGameThreadDispatcher
{
    bool IsGameThreadKnown { get; }

    bool IsGameThread { get; }

    void AssertGameThread();

    bool TryPost(string name, Action action);

    /// <summary>Schedules independent host control work. It may overtake ordinary work.
    /// Submit dependent mutations to the same lane and validate their target on execution.</summary>
    bool TryPostControl(string name, Action action) => TryPost(name, action);

    bool TrySchedule(string name, Func<bool> step);
}
