using Baballonia.Services.events;
using Baballonia.Services.Inference;
using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Baballonia.Services;

/// <summary>
/// Drives the face and eye processing pipelines on a dedicated background
/// worker instead of the Avalonia UI thread. The worker runs one face update
/// followed by one eye update per tick and publishes a single expression
/// event whenever at least one pipeline produced a result.
/// </summary>
public class ProcessingLoopService : IDisposable
{
    public record struct Expressions(float[]? FaceExpression, float[]? EyeExpression);

    public event Action<Expressions>? ExpressionChangeEvent;

    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan TimingReportInterval = TimeSpan.FromSeconds(5);

    // ~5 seconds of samples at 10 ms; enough for stable percentiles without
    // unbounded growth. Surfaced only when Debug logging is enabled.
    private const int TimingSampleCapacity = 512;
    private const int MaxTrackingExceptions = 3;

    private readonly ILogger<ProcessingLoopService> _logger;
    private readonly FaceProcessingPipeline _faceProcessingPipeline;
    private readonly FacePipelineManager _facePipelineManager;
    private readonly IFacePipelineEventBus _facePipelineEventBus;
    private readonly EyeProcessingPipeline _eyeProcessingPipeline;
    private readonly EyePipelineManager _eyePipelineManager;
    private readonly IEyePipelineEventBus _eyePipelineEventBus;

    private readonly object _lifecycleLock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly ManualResetEventSlim _runSignal = new(true);
    private readonly ManualResetEventSlim _iterationCompleted = new(true);
    private readonly Task _workerTask;

    private readonly bool _timingEnabled;
    private readonly long[] _faceTimingSamples = new long[TimingSampleCapacity];
    private readonly long[] _eyeTimingSamples = new long[TimingSampleCapacity];
    private readonly long[] _faceTimingScratch = new long[TimingSampleCapacity];
    private readonly long[] _eyeTimingScratch = new long[TimingSampleCapacity];
    private int _faceTimingCount;
    private int _eyeTimingCount;
    private int _faceTimingIndex;
    private int _eyeTimingIndex;
    private long _nextTimingReport;

    private int _faceTrackingExceptions;
    private int _eyeTrackingExceptions;
    private volatile bool _running = true;
    private volatile int _workerThreadId;
    private bool _disposed;

    public ProcessingLoopService(
        ILogger<ProcessingLoopService> logger,
        EyeProcessingPipeline eyeProcessingPipeline, FaceProcessingPipeline faceProcessingPipeline,
        IFacePipelineEventBus facePipelineEventBus, IEyePipelineEventBus eyePipelineEventBus,
        FacePipelineManager facePipelineManager, EyePipelineManager eyePipelineManager)
    {
        _logger = logger;
        _eyeProcessingPipeline = eyeProcessingPipeline;
        _faceProcessingPipeline = faceProcessingPipeline;
        _facePipelineEventBus = facePipelineEventBus;
        _eyePipelineEventBus = eyePipelineEventBus;
        _facePipelineManager = facePipelineManager;
        _eyePipelineManager = eyePipelineManager;

        _timingEnabled = logger.IsEnabled(LogLevel.Debug);
        if (_timingEnabled)
        {
            _nextTimingReport = Stopwatch.GetTimestamp() + ToStopwatchTicks(TimingReportInterval);
        }

        // LongRunning keeps the blocking wait/sleep off the thread pool; this is
        // a single permanent worker for the lifetime of the service.
        _workerTask = Task.Factory.StartNew(
            WorkerLoop,
            _cts.Token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private void WorkerLoop()
    {
        _workerThreadId = Environment.CurrentManagedThreadId;
        var cancellationToken = _cts.Token;
        var nextTick = Stopwatch.GetTimestamp();

        while (!cancellationToken.IsCancellationRequested)
        {
            lock (_lifecycleLock)
            {
                if (!_running)
                {
                    // Nothing in flight while paused.
                    _iterationCompleted.Set();
                }
                else
                {
                    _iterationCompleted.Reset();
                }
            }

            if (!_running)
            {
                try
                {
                    _runSignal.Wait(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                nextTick = Stopwatch.GetTimestamp();
                continue;
            }

            try
            {
                RunFrame();
            }
            catch (Exception ex)
            {
                // RunFrame handles pipeline failures itself; this is a last
                // resort so an unexpected fault can never kill the worker.
                _logger.LogError("Unexpected exception escaped the processing loop: {}", ex);
            }
            finally
            {
                _iterationCompleted.Set();
            }

            nextTick += ToStopwatchTicks(FrameInterval);
            var now = Stopwatch.GetTimestamp();
            var remaining = nextTick - now;
            if (remaining <= 0)
            {
                // Fell behind (or a long frame): resynchronize instead of
                // trying to catch up with a burst of iterations.
                nextTick = now;
                continue;
            }

            if (cancellationToken.WaitHandle.WaitOne(ToMillisecondsCeiling(remaining)))
                break;
        }

        _iterationCompleted.Set();
    }

    private void RunFrame()
    {
        var expressions = new Expressions();

        long faceStart = _timingEnabled ? Stopwatch.GetTimestamp() : 0;
        try
        {
            var faceExpression = _faceProcessingPipeline.RunUpdate();
            if (faceExpression != null)
                expressions.FaceExpression = faceExpression;
            _faceTrackingExceptions = 0;
        }
        catch (Exception ex)
        {
            if (_faceTrackingExceptions++ < MaxTrackingExceptions)
                _logger.LogError("Unexpected exception in Face Tracking pipeline; allowing it to continue in case it is anomalous: {}", ex);
            else
            {
                _logger.LogError("Unexpected exception in Face Tracking pipeline; stopping due to exceeding the failure limit: {}", ex);
                _facePipelineManager.StopCamera();
            }

            _facePipelineEventBus.Publish(new FacePipelineEvents.ExceptionEvent(ex));
        }
        finally
        {
            if (_timingEnabled)
                RecordTiming(_faceTimingSamples, ref _faceTimingCount, ref _faceTimingIndex,
                    Stopwatch.GetTimestamp() - faceStart);
        }

        long eyeStart = _timingEnabled ? Stopwatch.GetTimestamp() : 0;
        try
        {
            var eyeExpression = _eyeProcessingPipeline.RunUpdate();
            if (eyeExpression != null)
                expressions.EyeExpression = eyeExpression;
            _eyeTrackingExceptions = 0;
        }
        catch (Exception ex)
        {
            if (_eyeTrackingExceptions++ < MaxTrackingExceptions)
                _logger.LogError("Unexpected exception in Eye Tracking pipeline; allowing it to continue in case it is anomalous: {}", ex);
            else
            {
                _logger.LogError("Unexpected exception in Eye Tracking pipeline; stopping due to exceeding the failure limit: {}", ex);
                _eyePipelineManager.StopAllCameras();
            }

            _eyePipelineEventBus.Publish(new EyePipelineEvents.ExceptionEvent(ex));
        }
        finally
        {
            if (_timingEnabled)
                RecordTiming(_eyeTimingSamples, ref _eyeTimingCount, ref _eyeTimingIndex,
                    Stopwatch.GetTimestamp() - eyeStart);
        }

        if (expressions.FaceExpression != null || expressions.EyeExpression != null)
            PublishExpressions(expressions);

        if (_timingEnabled)
            MaybeReportTimings();
    }

    private void PublishExpressions(Expressions expressions)
    {
        // Snapshot the invocation list: subscriptions may change concurrently.
        var handler = ExpressionChangeEvent;
        if (handler == null)
            return;

        try
        {
            handler(expressions);
        }
        catch (Exception ex)
        {
            // A misbehaving subscriber must not stop the pipeline.
            _logger.LogError("An ExpressionChangeEvent subscriber threw an exception: {}", ex);
        }
    }

    private static void RecordTiming(long[] samples, ref int count, ref int index, long elapsedTicks)
    {
        samples[index] = elapsedTicks;
        index++;
        if (index == samples.Length)
            index = 0;
        if (count < samples.Length)
            count++;
    }

    private void MaybeReportTimings()
    {
        var now = Stopwatch.GetTimestamp();
        if (now < _nextTimingReport)
            return;

        _nextTimingReport = now + ToStopwatchTicks(TimingReportInterval);

        var (faceP50, faceP95, faceMax, faceAvg) =
            Summarize(_faceTimingSamples, _faceTimingCount, _faceTimingScratch);
        var (eyeP50, eyeP95, eyeMax, eyeAvg) =
            Summarize(_eyeTimingSamples, _eyeTimingCount, _eyeTimingScratch);

        _logger.LogDebug(
            "Processing loop timings (last {Window:F0}s): face p50={FaceP50:F2}ms p95={FaceP95:F2}ms max={FaceMax:F2}ms avg={FaceAvg:F2}ms; eye p50={EyeP50:F2}ms p95={EyeP95:F2}ms max={EyeMax:F2}ms avg={EyeAvg:F2}ms",
            TimingReportInterval.TotalSeconds,
            faceP50, faceP95, faceMax, faceAvg,
            eyeP50, eyeP95, eyeMax, eyeAvg);

        _faceTimingCount = 0;
        _eyeTimingCount = 0;
        _faceTimingIndex = 0;
        _eyeTimingIndex = 0;
    }

    private static (double p50, double p95, double max, double avg) Summarize(
        long[] samples, int count, long[] scratch)
    {
        if (count == 0)
            return (0, 0, 0, 0);

        Array.Copy(samples, scratch, count);
        Array.Sort(scratch, 0, count);

        long sum = 0;
        for (var i = 0; i < count; i++)
            sum += scratch[i];

        var msPerTick = 1000.0 / Stopwatch.Frequency;
        var p50 = scratch[count / 2] * msPerTick;
        var p95 = scratch[Math.Min(count - 1, (int)Math.Ceiling(count * 0.95) - 1)] * msPerTick;
        var max = scratch[count - 1] * msPerTick;
        var avg = sum / (double)count * msPerTick;
        return (p50, p95, max, avg);
    }

    private static long ToStopwatchTicks(TimeSpan interval)
    {
        return (long)(interval.TotalSeconds * Stopwatch.Frequency);
    }

    private static int ToMillisecondsCeiling(long stopwatchTicks)
    {
        return (int)Math.Ceiling(stopwatchTicks * 1000.0 / Stopwatch.Frequency);
    }

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;

            _running = true;
            _runSignal.Set();
        }
    }

    public void Pause()
    {
        bool waitForIteration;
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;

            _running = false;
            _runSignal.Reset();
            waitForIteration = _workerThreadId != Environment.CurrentManagedThreadId;
        }

        // Let an already-started iteration finish before returning so callers
        // (e.g. the trainer) do not compete with it. Never wait when called
        // from inside the worker itself (a subscriber), which would deadlock.
        if (waitForIteration)
        {
            try
            {
                _iterationCompleted.Wait(TimeSpan.FromMilliseconds(500));
            }
            catch (ObjectDisposedException)
            {
                // Dispose won the race; there is no iteration left to wait for.
            }
        }
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            _running = false;
            _runSignal.Set();
            _cts.Cancel();
        }

        var completed = false;
        if (_workerThreadId != Environment.CurrentManagedThreadId)
        {
            try
            {
                completed = _workerTask.Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException)
            {
                // Cancellation during shutdown is expected.
            }
        }

        if (!completed && !_workerTask.IsCompleted)
        {
            // A frame is still running. Do not dispose the video sources out
            // from under the worker; the process is shutting down anyway.
            _logger.LogWarning("Processing worker did not stop within 5s; leaving video sources to process teardown");
            return;
        }

        _faceProcessingPipeline.VideoSource?.Dispose();
        _eyeProcessingPipeline.VideoSource?.Dispose();

        _cts.Dispose();
        _runSignal.Dispose();
        _iterationCompleted.Dispose();
    }
}
