using System;
using System.Collections.Generic;
using System.Linq;

namespace TwinSync;

// Synchronized route collection shared by the capture callback and UI dispatcher.
// Snapshot() prevents enumeration from racing with a route being isolated.
internal sealed class RouteRegistry<T> where T : class
{
    private readonly object gate = new();
    private readonly Dictionary<string, T> items = new(StringComparer.OrdinalIgnoreCase);

    public int Count
    {
        get { lock (gate) return items.Count; }
    }

    public bool TryAdd(string key, T value)
    {
        lock (gate) return items.TryAdd(key, value);
    }

    public bool TryGetValue(string key, out T? value)
    {
        lock (gate)
        {
            bool found = items.TryGetValue(key, out var item);
            value = item;
            return found;
        }
    }

    public KeyValuePair<string, T>[] Snapshot()
    {
        lock (gate) return items.ToArray();
    }

    // A delayed fault callback must not remove a newer route for the same device.
    public bool TryRemove(string key, T expected, out T? removed)
    {
        lock (gate)
        {
            if (!items.TryGetValue(key, out var current) || !ReferenceEquals(current, expected))
            {
                removed = null;
                return false;
            }

            items.Remove(key);
            removed = current;
            return true;
        }
    }

    public void Clear()
    {
        lock (gate) items.Clear();
    }
}
