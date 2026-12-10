using System.Diagnostics;
using Baballonia.SDK;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using PaperTracker.Protocol;

namespace Baballonia.PaperTrackerCapture;

/// <summary>
/// Baballonia capture source backed by a PaperTracker UDP or USB stream.
/// Address form: paperudp://0.0.0.0:45454/face  (also /left and /right)
/// or paperusb:///face (also /left and /right, or an explicit /dev/ttyACM*).
/// </summary>
/// <remarks>
/// The transport invokes subscribers on its receive thread, so <see cref="OnFrame"/>
/// only publishes the frame to a one-slot channel. JPEG decoding runs on a dedicated worker
/// (LongRunning task), which keeps packet reassembly and ACKs responsive when face/left/right
/// arrive at 30 fps each. Frames are decoded newest-first; when the decoder lags, the oldest
/// pending frame is dropped instead of queueing without bound.
/// </remarks>
public sealed class PaperTrackerCapture : Capture
{
    private const int QueueCapacity = 1;
    private const int MetricsLogInterval = 300;
    private static readonly TimeSpan DecodeDrainTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DecodeAbortTimeout = TimeSpan.FromSeconds(2);

    private readonly ILogger _logger;
    private readonly string _bindHost;
    private readonly int _port;
    private readonly int _slot;
    private readonly PaperUsbAddress? _usbAddress;
    private readonly object _lifecycleGate = new();

    private PaperUdpSession? _session;
    private PaperUsbSession? _usbSession;
    private IDisposable? _subscription;
    private LatestFrameChannel<PaperFrame>? _queue;
    private CancellationTokenSource? _decodeCts;
    private Task? _decodeWorker;

    private long _decoded;
    private long _failed;
    private long _dropped;
    private long _decodeTicks;
    private long _decodeAttempts;

    public PaperTrackerCapture(string source, ILogger logger) : base(source, logger)
    {
        _logger = logger;
        if (source.StartsWith("paperusb://", StringComparison.OrdinalIgnoreCase))
        {
            _usbAddress = PaperUsbAddress.Parse(source);
            _slot = _usbAddress.Slot;
            _bindHost = "";
        }
        else
        {
            var (bindHost, port, slot) = ParseAddress(source);
            _bindHost = bindHost;
            _port = port;
            _slot = slot;
        }
    }

    public long DecodedFrames => Interlocked.Read(ref _decoded);
    public long FailedFrames => Interlocked.Read(ref _failed);

    /// <summary>Frames evicted from the one-slot queue because the decoder had not caught up.</summary>
    public long DroppedFrames => Interlocked.Read(ref _dropped);

    /// <summary>Mean time spent in <see cref="Cv2.ImDecode"/> per attempted frame, in milliseconds.</summary>
    public double AverageDecodeMilliseconds
    {
        get
        {
            var attempts = Interlocked.Read(ref _decodeAttempts);
            if (attempts == 0)
                return 0;

            var ticks = Interlocked.Read(ref _decodeTicks);
            return ticks * 1000.0 / Stopwatch.Frequency / attempts;
        }
    }

    public static (string BindHost, int Port, int Slot) ParseAddress(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals("paperudp", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Not a paperudp address: {address}", nameof(address));
        }

        string host = string.IsNullOrWhiteSpace(uri.Host) ? "0.0.0.0" : uri.Host;
        int port = uri.IsDefaultPort ? PaperUdpSession.DefaultPort : uri.Port;
        string role = uri.AbsolutePath.Trim('/').ToLowerInvariant();
        int slot = role switch
        {
            "" or "face" => 0,
            "left" or "left_eye" or "lefteye" => 1,
            "right" or "right_eye" or "righteye" => 2,
            _ => throw new ArgumentException($"Unknown PaperTracker role '{role}'", nameof(address)),
        };

        return (host, port, slot);
    }

    public override Task<bool> StartCapture()
    {
        lock (_lifecycleGate)
        {
            if (_subscription != null || _usbSession != null)
                return Task.FromResult(IsReady);

            return Task.FromResult(StartCaptureLocked());
        }
    }

    private bool StartCaptureLocked()
    {
        var queue = new LatestFrameChannel<PaperFrame>(QueueCapacity);
        var cts = new CancellationTokenSource();
        try
        {
            _queue = queue;
            _decodeCts = cts;
            _decodeWorker = Task.Factory.StartNew(
                    () => DecodeLoopAsync(queue, cts),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default)
                .Unwrap();
            if (_usbAddress is not null)
                _usbSession = new PaperUsbSession(_usbAddress, _logger, OnFrame);
            else
            {
                _session = PaperUdpSession.Acquire(_bindHost, _port, _logger);
                _subscription = _session.Subscribe(_slot, OnFrame);
            }
            IsReady = true;
            _logger.LogInformation(
                "PaperTracker capture started: {Source} (slot {Slot})", Source, _slot);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PaperTracker capture failed to start for {Source}", Source);

            // Detach without waiting: the worker observes the closed queue and exits on
            // its own (it owns disposal of the CTS).
            var worker = _decodeWorker;
            _subscription?.Dispose();
            _subscription = null;
            _usbSession?.Dispose();
            _usbSession = null;
            _queue = null;
            _decodeCts = null;
            _decodeWorker = null;
            _session?.Release();
            _session = null;
            IsReady = false;

            queue.Complete();
            queue.Dispose();
            if (worker is null)
                cts.Dispose(); // Worker never started and therefore will not dispose it.

            return false;
        }
    }

    public override async Task<bool> StopCapture()
    {
        IDisposable? subscription;
        LatestFrameChannel<PaperFrame>? queue;
        CancellationTokenSource? cts;
        Task? worker;
        PaperUdpSession? session;
        PaperUsbSession? usbSession;

        lock (_lifecycleGate)
        {
            subscription = _subscription;
            queue = _queue;
            cts = _decodeCts;
            worker = _decodeWorker;
            session = _session;
            usbSession = _usbSession;

            _subscription = null;
            _queue = null;
            _decodeCts = null;
            _decodeWorker = null;
            _session = null;
            _usbSession = null;
            IsReady = false;
        }

        // No new frames can reach this capture after the handler is removed. A handler
        // snapshot taken by the receive loop may still call OnFrame once; that call sees
        // a closed (or detached) queue and is discarded.
        subscription?.Dispose();
        usbSession?.Dispose();
        queue?.Complete();

        if (worker is not null && !worker.IsCompleted)
        {
            // The closed queue lets the worker drain the newest frame and exit. If a
            // decode is unusually slow, cancel the wait and bound the shutdown latency.
            var finished = await Task.WhenAny(worker, Task.Delay(DecodeDrainTimeout))
                .ConfigureAwait(false);
            if (!ReferenceEquals(finished, worker))
            {
                try
                {
                    cts?.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // The worker exited between the timeout and the cancel; nothing to do.
                }

                await Task.WhenAny(worker, Task.Delay(DecodeAbortTimeout)).ConfigureAwait(false);
            }
        }

        queue?.Dispose();
        session?.Release();
        return true;
    }

    /// <summary>
    /// Runs on the PaperTracker transport receive thread. It must stay allocation-free apart
    /// from the frame hand-off: the JPEG is decoded by <see cref="DecodeLoopAsync"/>.
    /// </summary>
    private void OnFrame(PaperFrame frame)
    {
        var queue = Volatile.Read(ref _queue);
        if (queue is null)
            return;

        if (queue.Offer(frame) == FrameOfferResult.ReplacedPending)
            Interlocked.Increment(ref _dropped);
    }

    private async Task DecodeLoopAsync(LatestFrameChannel<PaperFrame> queue, CancellationTokenSource cts)
    {
        try
        {
            while (await queue.WaitToReadAsync(cts.Token).ConfigureAwait(false))
            {
                // Drain to the newest frame so a backlog of stale frames is skipped.
                while (queue.TryReadLatest(out var frame))
                {
                    Decode(frame);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PaperTracker decode worker stopped unexpectedly (slot {Slot})", _slot);
        }
        finally
        {
            cts.Dispose();
        }
    }

    private void Decode(PaperFrame frame)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var mat = Cv2.ImDecode(frame.Jpeg, ImreadModes.Grayscale);
            if (mat.Empty())
            {
                mat.Dispose();
                Interlocked.Increment(ref _failed);
                return;
            }

            // The host takes ownership of the Mat (it disposes the previous one).
            SetRawMat(mat);
            Interlocked.Increment(ref _decoded);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _failed);
            _logger.LogDebug(ex, "PaperTracker frame decode failed (slot {Slot})", _slot);
        }
        finally
        {
            Interlocked.Add(ref _decodeTicks, Stopwatch.GetTimestamp() - started);
            var attempts = Interlocked.Increment(ref _decodeAttempts);
            if (attempts % MetricsLogInterval == 0)
                LogMetrics();
        }
    }

    private void LogMetrics()
    {
        _logger.LogDebug(
            "PaperTracker slot {Slot}: decoded={Decoded} failed={Failed} dropped={Dropped} avgDecode={AvgMs:F1}ms",
            _slot, DecodedFrames, FailedFrames, DroppedFrames, AverageDecodeMilliseconds);
    }

    public override void Dispose()
    {
        try
        {
            StopCapture().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "PaperTracker stop during dispose failed for {Source}", Source);
        }

        base.Dispose();
    }
}
