using System;
using System.Threading;

namespace VSTerrainDiffusion.Scheduling;

/// <summary>
/// Puts one thread to sleep until another says there is something for it: a single permit, like Java's
/// <c>LockSupport.park</c>/<c>unpark</c>. <see cref="Unpark"/> grants the permit; <see cref="Park()"/> takes it,
/// sleeping only if it is not there. A permit granted before the sleeper parks is kept, so a wake is never lost.
///
/// <para><b>What holds what.</b> The permit and the sleeper's flag are plain words changed with atomic exchanges;
/// nobody ever holds them. Sleeping needs the operating system, reached through a
/// <see cref="ManualResetEventSlim"/>, which spins briefly and then blocks; its own internal lock is taken only by
/// the runtime, for a few instructions, and only while a sleeper is actually blocked. No code from any mod - this
/// one included - ever runs while it is held. An <see cref="Unpark"/> with nobody asleep costs one exchange.</para>
///
/// <para><b>Spurious returns.</b> <see cref="Park()"/> may return without a fresh permit (a late wake meant for the
/// previous sleep). Callers always look at what they wait for and park again if it is not there, so this costs a
/// loop, never a missed item.</para>
///
/// <para><b>Use.</b> One sleeping thread per parker: a consumer thread waiting on its completions
/// (<c>ConsumerHandle</c>), or a Terrain Diffusion thread waiting for work. Any number of threads may wake it.</para>
/// </summary>
internal sealed class Parker : IDisposable
{
    /// <summary>1 when a wake is waiting to be taken, else 0.</summary>
    private int _permit;

    /// <summary>1 while the sleeper is in, or about to enter, the event's wait; else 0.</summary>
    private int _sleeping;

    /// <summary>What the sleeper blocks on.</summary>
    private readonly ManualResetEventSlim _event = new(false);

    /// <summary>Grants the permit, waking the sleeper if it is asleep. Any thread; never blocks.</summary>
    public void Unpark()
    {
        // The exchange is a full fence, so the read of _sleeping below cannot move before it: either the sleeper's
        // own exchange on _permit came after this one (and it takes the permit without sleeping), or it came first,
        // in which case its write of _sleeping is already visible here and the event is set.
        if (Interlocked.Exchange(ref _permit, 1) == 0 && Volatile.Read(ref _sleeping) != 0) _event.Set();
    }

    /// <summary>
    /// Takes the permit, sleeping until there is one. May return spuriously (see the class remarks). The sleeping
    /// thread only.
    /// </summary>
    public void Park() => Park(Timeout.Infinite);

    /// <summary>
    /// Takes the permit, sleeping until there is one or <paramref name="timeoutMilliseconds"/> have passed, for a
    /// sleeper that also has something to look at now and then. May return spuriously. The sleeping thread only.
    /// </summary>
    /// <param name="timeoutMilliseconds">The longest sleep; <see cref="Timeout.Infinite"/> for none.</param>
    public void Park(int timeoutMilliseconds)
    {
        if (Interlocked.Exchange(ref _permit, 0) == 1) return;

        _event.Reset();
        Interlocked.Exchange(ref _sleeping, 1);

        // Looked at again after saying it sleeps: a permit granted between the first look and now was granted by
        // an Unpark that may have read _sleeping as 0 and not set the event.
        if (Interlocked.Exchange(ref _permit, 0) == 0) _event.Wait(timeoutMilliseconds);

        // Takes the permit that woke it. A permit granted after waking is taken too, which loses nothing: taking
        // it with an exchange makes everything its granter did first visible here, so the caller's next look at
        // what it waits for sees it.
        Interlocked.Exchange(ref _sleeping, 0);
        Interlocked.Exchange(ref _permit, 0);
    }

    /// <summary>Releases the event. Wake the sleeper first; a thread parked on a disposed parker is a caller's bug.</summary>
    public void Dispose() => _event.Dispose();
}
