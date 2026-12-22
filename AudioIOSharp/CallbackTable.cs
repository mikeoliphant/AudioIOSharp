using System.Collections.Concurrent;

namespace AudioIOSharp;

/// <summary>What a system's callbacks are given to find their object by: a number, not a handle, so a callback that comes
/// late (after it was removed) finds nothing. Finding doesn't lock or allocate.</summary>
internal class CallbackTable<T> where T : class
{
    private readonly ConcurrentDictionary<nint, T> targets = new();
    private long last;

    public nint Add(T target)
    {
        nint id = (nint)Interlocked.Increment(ref last);

        targets[id] = target;

        return id;
    }

    public void Remove(nint id) => targets.TryRemove(id, out _);

    public T? Find(nint id) => targets.TryGetValue(id, out T? target) ? target : null;
}
