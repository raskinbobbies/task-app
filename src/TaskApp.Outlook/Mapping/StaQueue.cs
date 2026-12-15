using System.Collections.Concurrent;

namespace TaskApp.Outlook.Mapping;

/// <summary>
/// The work list of the one Outlook thread, COM-free so it is unit-tested on Mac. Work runs in order, one at a time.
/// Urgent work (the connection check, the calendar read behind the meeting-end prompt) goes first, and also runs
/// inside a long piece of work whenever that work calls <see cref="RunUrgent"/> between its items, so a mail read of
/// several minutes doesn't make a short call wait until it times out. Urgent work runs nested on the same thread, so
/// it must not depend on the state of the work it interrupts (each call fetches its own Outlook objects).
/// </summary>
public sealed class StaQueue
{
    private readonly BlockingCollection<Action> _queue = new();
    private readonly ConcurrentQueue<Action> _urgent = new();

    private readonly object _gate = new(); // adding and closing are atomic, so no work is left behind after closing

    /// <summary>False when the queue is closed (<see cref="CompleteAdding"/>); the work then never runs.</summary>
    public bool TryAdd(Action work, bool urgent = false)
    {
        lock (_gate)
        {
            if (_queue.IsAddingCompleted) return false;
            if (urgent) _urgent.Enqueue(work);
            _queue.Add(urgent ? static () => { } : work); // urgent: just wake the thread, Run drains _urgent first
            return true;
        }
    }

    /// <summary>Runs the waiting urgent work now. Only for the thread in <see cref="Run"/>, from inside its work.</summary>
    public void RunUrgent()
    {
        while (_urgent.TryDequeue(out var work)) work();
    }

    /// <summary>Runs work on the calling thread until <see cref="CompleteAdding"/>; work already queued still runs.</summary>
    public void Run()
    {
        foreach (var work in _queue.GetConsumingEnumerable())
        {
            RunUrgent();
            work();
        }
        RunUrgent();
    }

    public void CompleteAdding() { lock (_gate) _queue.CompleteAdding(); }
}
