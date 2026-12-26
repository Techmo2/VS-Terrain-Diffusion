using System;
using System.Threading;
using System.Threading.Tasks;

namespace VSTerrainDiffusion.Scheduling;

/// <summary>
/// A consumer's connection for callers that must not wait - another mod's request from the server's main thread, an
/// async API call - from any thread: each request is a task, completed when its product is in its slot.
///
/// <list type="bullet">
/// <item><b>Submission queue</b> (<see cref="MpscQueue{T}"/>): written by any thread, wait-free; read only by the device
/// thread.</item>
/// <item><b>Slots</b> (<see cref="TaskSlot{TResult}"/>): one per request, owning its task. Terrain Diffusion writes the
/// product in and completes the task; the task runs its continuations on the thread pool, never on the thread that
/// completed it, so no caller's code runs on Terrain Diffusion's threads.</item>
/// <item><b>Withdrawal</b>: cancelling a request's token completes its task as cancelled at once and tells the device,
/// which drops the product if nobody else is waiting for it (<see cref="ProductLine{TResult}"/>'s withdrawal), so
/// abandoned terrain is not made.</item>
/// </list>
///
/// <para>One per consumer (<see cref="TileConsumer{TResult}.Requests"/>), registered on first use, kept for the
/// scheduler's life.</para>
/// </summary>
/// <typeparam name="TResult">The product type.</typeparam>
internal sealed class RequestHandle<TResult> : ConsumerHandle
{
    /// <summary>Where the products come from; read directly for products already made.</summary>
    private readonly ProductLine<TResult> _line;

    /// <summary>Requests and withdrawals, from any thread to the device thread.</summary>
    private readonly MpscQueue<TileRequest> _submissions = new();

    /// <summary>A request handle for <paramref name="consumer"/>. Made by the consumer, which registers it.</summary>
    internal RequestHandle(TileConsumer consumer, ProductLine<TResult> line) : base(consumer) => _line = line;

    /// <inheritdoc/>
    internal override bool TryTakeSubmission(out TileRequest request) => _submissions.TryDequeue(out request);

    /// <inheritdoc/>
    internal override bool HasSubmissions => !_submissions.IsEmpty;

    /// <inheritdoc/>
    internal override bool IsEnded => false;

    /// <inheritdoc/>
    internal override void Notify(ResultSlot slot) => ((TaskSlot<TResult>)slot).Complete();

    /// <summary>
    /// Asks for the product at <paramref name="key"/> without waiting for it. Any thread; never blocks.
    /// </summary>
    /// <param name="key">What to make.</param>
    /// <param name="urgency">Smaller is sooner, among this consumer's requests.</param>
    /// <param name="cancellation">Withdraws the request: the task is cancelled, and the product is not made for it.</param>
    /// <returns>
    /// The product; or fails with <see cref="ProductFailedException"/> if it could not be made,
    /// <see cref="ObjectDisposedException"/> if the scheduler stopped first, or is cancelled.
    /// </returns>
    public Task<TResult> Request(long key, long urgency, CancellationToken cancellation)
    {
        if (_line.TryGetPublished(key, out TResult published)) return Task.FromResult(published);
        if (cancellation.IsCancellationRequested) return Task.FromCanceled<TResult>(cancellation);

        var slot = new TaskSlot<TResult>(Consumer.Name, key, Consumer.Scheduler.Name);

        // Watched before it is submitted, so a cancellation never misses it; one that comes first leaves the slot
        // abandoned, and the device skips its request.
        if (cancellation.CanBeCanceled) slot.WithdrawOn(cancellation, () => Submit(new TileRequest(key, 0, slot, withdrawal: true)));
        if (!Submit(new TileRequest(key, urgency, slot)))
        {
            slot.StopWatching();
            return Task.FromException<TResult>(
                new ObjectDisposedException(Consumer.Scheduler.Name, "The terrain scheduler has stopped."));
        }
        return slot.Task;
    }

    /// <summary>Queues a request or withdrawal and wakes the device; false once the scheduler is stopping.</summary>
    private bool Submit(in TileRequest request)
    {
        DeviceScheduler scheduler = Consumer.Scheduler;
        if (!scheduler.TryBeginSubmit()) return false;
        try
        {
            _submissions.Enqueue(request);
        }
        finally
        {
            scheduler.EndSubmit();
        }
        scheduler.Wake();
        return true;
    }
}

/// <summary>
/// A request handle's slot: the product's place, and the task its caller awaits. Written once by Terrain Diffusion,
/// then completed (<see cref="Complete"/>); or cancelled first by its caller, when it is abandoned.
/// </summary>
/// <typeparam name="TResult">The product type.</typeparam>
internal sealed class TaskSlot<TResult> : ResultSlot<TResult>
{
    /// <summary>The caller's task. Continuations run on the thread pool, never on the thread completing it.</summary>
    private readonly TaskCompletionSource<TResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Who asked, what for, and whose scheduler: for the exceptions.</summary>
    private readonly string _consumer, _scheduler;
    private readonly long _key;

    /// <summary>The watch on the request's cancellation token, if it has one.</summary>
    private CancellationTokenRegistration _watch;

    /// <summary>A slot for the request at <paramref name="key"/>. Its index is unused: its task is its notice.</summary>
    public TaskSlot(string consumer, long key, string scheduler) : base(-1)
    {
        _consumer = consumer;
        _key = key;
        _scheduler = scheduler;
    }

    /// <summary>The caller's task.</summary>
    public Task<TResult> Task => _completion.Task;

    /// <inheritdoc/>
    internal override bool Abandoned => _completion.Task.IsCanceled;

    /// <summary>
    /// Cancels the task when <paramref name="cancellation"/> is, then runs <paramref name="withdraw"/>, which tells the
    /// device. Before the request is submitted.
    /// </summary>
    internal void WithdrawOn(CancellationToken cancellation, Action withdraw) =>
        _watch = cancellation.UnsafeRegister(_ =>
        {
            if (_completion.TrySetCanceled(cancellation)) withdraw();
        }, null);

    /// <summary>Stops watching the token, without waiting for a callback running on another thread. Never blocks.</summary>
    internal void StopWatching() => _watch.Unregister();

    /// <summary>
    /// Completes the task from what was written into the slot. Terrain Diffusion's thread that wrote it; never blocks:
    /// continuations are queued to the thread pool.
    /// </summary>
    internal void Complete()
    {
        StopWatching();
        switch (Error)
        {
            case null:
                _completion.TrySetResult(Result);
                break;
            case OperationCanceledException:
                _completion.TrySetCanceled();
                break;
            case ObjectDisposedException disposed:
                _completion.TrySetException(new ObjectDisposedException(_scheduler, disposed.Message));
                break;
            default:
                _completion.TrySetException(new ProductFailedException(_consumer, _key, Error));
                break;
        }
    }
}
