using System;
using System.Threading;

namespace VSTerrainDiffusion.Scheduling;

/// <summary>
/// Terrain Diffusion's own work that must run on the device thread between rounds (a cache clear, the world-creation
/// survey, a reload): posted from any thread, run once, and optionally waited for on the poster's own signal.
///
/// <para>Only Terrain Diffusion posts control jobs, and a job runs only Terrain Diffusion's code: the device thread
/// never runs a consumer's code, so no consumer can stall it.</para>
/// </summary>
internal sealed class ControlJob
{
    /// <summary>The work.</summary>
    private readonly Action _work;

    /// <summary>Wakes the poster once the job is done; null when nobody waits.</summary>
    private readonly Parker _waiter;

    /// <summary>1 once the job has run or been failed.</summary>
    private int _done;

    /// <summary>A job running <paramref name="work"/>, waited for when <paramref name="waited"/>.</summary>
    internal ControlJob(Action work, bool waited)
    {
        _work = work ?? throw new ArgumentNullException(nameof(work));
        if (waited) _waiter = new Parker();
    }

    /// <summary>Whether the job has run (or will never run).</summary>
    public bool IsDone => Volatile.Read(ref _done) == 1;

    /// <summary>What the job threw, or why it never ran; null when it ran cleanly. Valid once <see cref="IsDone"/>.</summary>
    public Exception Error { get; private set; }

    /// <summary>Runs the job. Device thread only, once.</summary>
    internal void Run()
    {
        try
        {
            _work();
        }
        catch (Exception e)
        {
            Error = e;
        }
        finally
        {
            Finish();
        }
    }

    /// <summary>
    /// Marks the job as never to run, with <paramref name="reason"/>: by the device thread as it stops, or by the poster
    /// when the scheduler had already stopped. Once, instead of <see cref="Run"/>.
    /// </summary>
    internal void Fail(Exception reason)
    {
        Error = reason;
        Finish();
    }

    /// <summary>
    /// Sleeps until the job is done, then rethrows its error wrapped. The posting thread only, and only for a job
    /// posted to be waited for.
    /// </summary>
    /// <exception cref="InvalidOperationException">Not posted to be waited for, or called on a producing thread.</exception>
    public void Wait()
    {
        if (_waiter == null) throw new InvalidOperationException("This control job was not posted to be waited for.");
        SchedulerThreads.ThrowIfMayNotWaitFor(SchedulerThreads.Producer, "a device job");

        while (!IsDone) _waiter.Park();
        _waiter.Dispose();
        if (Error is ObjectDisposedException) throw new ObjectDisposedException(Error.Message, Error);
        if (Error != null) throw new InvalidOperationException("A terrain device job failed: " + Error.Message, Error);
    }

    /// <summary>Publishes the outcome, then wakes the poster.</summary>
    private void Finish()
    {
        Volatile.Write(ref _done, 1);
        _waiter?.Unpark();
    }
}
