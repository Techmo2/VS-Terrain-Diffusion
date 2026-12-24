using System.Collections.Generic;
using System.Threading;

namespace VSTDWatershedsCompat.Determinism;

/// <summary>
/// One re-entrant lock per key, made when first taken and dropped once no thread holds or waits for it, so the table
/// only ever holds the keys in use.
/// </summary>
/// <remarks>
/// Locking by key rather than on an object of the thing locked stays correct when that thing is read back as a new
/// object (a chunk reloaded from a database, say). The usual rule against deadlock applies: threads that hold one
/// key while taking another must take keys in one global order.
/// </remarks>
/// <typeparam name="TKey">The key.</typeparam>
internal sealed class KeyedLocks<TKey> where TKey : notnull
{
    /// <summary>A key's lock and how many threads hold it or wait for it, each entry counting once.</summary>
    public sealed class Holder
    {
        internal int Users;
    }

    private readonly Dictionary<TKey, Holder> _holders = new();

    /// <summary>Takes the key's lock, waiting while another thread holds it; re-entrant.</summary>
    /// <returns>The lock, to hand back to <see cref="Exit"/>.</returns>
    public Holder Enter(TKey key)
    {
        Holder holder;
        lock (_holders)
        {
            if (!_holders.TryGetValue(key, out holder)) _holders[key] = holder = new Holder();
            holder.Users++;
        }
        Monitor.Enter(holder);
        return holder;
    }

    /// <summary>Releases one <see cref="Enter"/> of the key's lock.</summary>
    public void Exit(TKey key, Holder holder)
    {
        Monitor.Exit(holder);
        lock (_holders)
        {
            if (--holder.Users == 0) _holders.Remove(key);
        }
    }
}
