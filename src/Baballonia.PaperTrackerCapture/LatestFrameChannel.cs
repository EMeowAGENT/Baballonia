using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;

namespace Baballonia.PaperTrackerCapture;

internal enum FrameOfferResult
{
    /// <summary>The frame was queued (the channel was not full).</summary>
    Accepted,

    /// <summary>The frame was queued and the previously pending frame was evicted.</summary>
    ReplacedPending,

    /// <summary>The channel is closed; the frame was not queued.</summary>
    Rejected,
}

/// <summary>
/// Bounded, newest-wins hand-off from the UDP receive thread to the decode worker.
/// The capacity is intentionally tiny: when the decoder falls behind, stale frames
/// are dropped instead of growing an unbounded backlog. The worker always drains to
/// the newest pending item, so the latest frame wins.
/// </summary>
internal sealed class LatestFrameChannel<T> : IDisposable where T : class
{
    private readonly Channel<T> _channel;
    private readonly Action<T>? _discard;
    private readonly int _capacity;
    private long _dropped;
    private int _disposed;

    public LatestFrameChannel(int capacity = 1, Action<T>? discard = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _capacity = capacity;
        _discard = discard;
        _channel = Channel.CreateBounded<T>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
            // Never run the decode worker continuation inline on the UDP receive thread.
            AllowSynchronousContinuations = false,
        });
    }

    public ChannelReader<T> Reader => _channel.Reader;

    /// <summary>Number of pending frames evicted by newer ones.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>
    /// Queues <paramref name="item"/> without blocking. When the channel is full,
    /// <see cref="BoundedChannelFullMode.DropOldest"/> evicts the oldest pending item, so the
    /// newest frame is always the one kept.
    /// </summary>
    public FrameOfferResult Offer(T item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (Volatile.Read(ref _disposed) != 0)
            return FrameOfferResult.Rejected;

        // DropOldest makes TryWrite report success even when it silently evicted the
        // pending frame, so sample the count first to keep a useful backpressure stat.
        var replacesPending = _channel.Reader.CanCount && _channel.Reader.Count >= _capacity;
        if (!_channel.Writer.TryWrite(item))
            return FrameOfferResult.Rejected;

        if (!replacesPending)
            return FrameOfferResult.Accepted;

        Interlocked.Increment(ref _dropped);
        return FrameOfferResult.ReplacedPending;
    }

    /// <summary>
    /// Drains every pending item and returns only the newest one. Superseded items are
    /// released through the optional discard callback.
    /// </summary>
    public bool TryReadLatest([NotNullWhen(true)] out T? item)
    {
        item = null;
        while (_channel.Reader.TryRead(out var next))
        {
            if (item is not null)
                _discard?.Invoke(item);

            item = next;
        }

        return item is not null;
    }

    public ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken) =>
        _channel.Reader.WaitToReadAsync(cancellationToken);

    /// <summary>Stops accepting new items; the reader drains what is already queued.</summary>
    public void Complete() => _channel.Writer.TryComplete();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _channel.Writer.TryComplete();
        while (_channel.Reader.TryRead(out var pending))
            _discard?.Invoke(pending);
    }
}
