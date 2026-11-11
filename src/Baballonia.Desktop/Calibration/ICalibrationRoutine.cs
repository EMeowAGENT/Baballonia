using Baballonia.CaptureBin.IO;
using Baballonia.Contracts;
using Baballonia.Services;
using Microsoft.Extensions.Logging;
using Baballonia.Services.Calibration;
using Baballonia.Services.events;
using OpenCvSharp;
using OverlaySDK;
using OverlaySDK.Packets;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Baballonia.Desktop.Calibration;

public interface ICalibrationStep
{
    string Name { get; }
    Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct);
}

public sealed class BaseTutorialStep(string name, TimeSpan time) : PacketHandlerAdapter, ICalibrationStep
{
    public string Name { get; } = name;
    public TimeSpan TimeToRun { get; } = time;
    private TaskCompletionSource Token = new();

    public BaseTutorialStep(string name) : this(name, TimeSpan.FromSeconds(30))
    {
    }

    public async Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct)
    {
        dispatcher.RegisterHandler(this);

        dispatcher.Dispatch(new RunVariableLenghtRoutinePacket(Name, TimeToRun));
        await WaitForRoutineFinishAsync(ct);

        dispatcher.UnRegisterHandler(this);
    }

    private async Task WaitForRoutineFinishAsync(CancellationToken ct)
    {
        await Token.Task.WaitAsync(ct);
    }

    public override void OnRoutineFinishedPacket(RoutineFinishedPacket packet)
    {
        Token.SetResult();
    }
}

public abstract class PositionalAwareCaptureStep(string name, uint flags, TimeSpan time)
    : PacketHandlerAdapter, ICalibrationStep
{
    public string Name { get; } = name;
    public uint Flags { get; } = flags;

    protected PositionalBinCollector PositionalBinCollector = new(flags);
    protected TaskCompletionSource Token = new();
    protected bool ShouldCollect = false;
    protected TimeSpan TimeToTun = time;

    public abstract Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct);

    public override void OnHmdPositionalData(HmdPositionalDataPacket positionalData)
    {
        if (!ShouldCollect)
            return;
        PositionalBinCollector.UpdatePositionalData(positionalData);
    }

    public virtual void OnNewEyeFrame(EyePipelineEvents.NewTransformedFrameEvent frame)
    {
        if (!ShouldCollect)
            return;

        var images = frame.image.Split();
        try
        {
            PositionalBinCollector.AddFrame(images[1], images[0]);
        }
        finally
        {
            foreach (var image in images)
                image.Dispose();
        }
    }

    protected void StartCollecting()
    {
        ShouldCollect = true;
    }

    protected void StopCollecting()
    {
        ShouldCollect = false;
    }

    protected async Task WaitForRoutineFinishAsync(CancellationToken ct)
    {
        await Token.Task.WaitAsync(ct);
    }

    public override void OnRoutineFinishedPacket(RoutineFinishedPacket packet)
    {
        Token.SetResult();
    }

    public void Dispose()
    {
        Token.SetCanceled();
    }
}

public abstract class BaseCaptureStep(string name, uint flags, TimeSpan time) : PacketHandlerAdapter, ICalibrationStep
{
    public string Name { get; } = name;
    public uint Flags { get; } = flags;

    protected BinCollector BinCollector = new(flags);
    protected TaskCompletionSource Token = new();
    protected bool ShouldCollect = false;
    protected TimeSpan TimeToTun = time;

    public abstract Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct);

    public virtual void OnNewEyeFrame(EyePipelineEvents.NewTransformedFrameEvent frame)
    {
        if (!ShouldCollect)
            return;

        var images = frame.image.Split();
        try
        {
            AddFrame(images);
        }
        finally
        {
            foreach (var image in images)
                image.Dispose();
        }
    }

    public virtual Frame AddFrame(Mat[] images)
    {
        return BinCollector.AddFrame(images[1], images[0]);
    }

    protected void StartCollecting()
    {
        ShouldCollect = true;
    }

    protected void StopCollecting()
    {
        ShouldCollect = false;
    }

    protected async Task WaitForRoutineFinishAsync(CancellationToken ct)
    {
        await Token.Task.WaitAsync(ct);
    }

    public override void OnRoutineFinishedPacket(RoutineFinishedPacket packet)
    {
        Token.SetResult();
    }

    public void Dispose()
    {
        Token.SetCanceled();
    }
}

public class GazeCaptureStep(IEyePipelineEventBus bus, TimeSpan time) : BasePositionalAwareEyeCaptureStep(bus, "gaze",
    CaptureFlags.FLAG_GOOD_DATA |
    CaptureFlags.FLAG_IN_MOVEMENT |
    CaptureFlags.FLAG_VERSION_BIT1 |
    CaptureFlags.FLAG_ROUTINE_BIT1, time)
{
    private readonly IEyePipelineEventBus _bus = bus;
    private readonly Stopwatch _posDataTimer = new();
    private readonly TimeSpan _posDataTimeout = TimeSpan.FromSeconds(0.2);
    private readonly Stopwatch _sampleClock = Stopwatch.StartNew();
    private readonly object _sampleLock = new();
    private readonly List<GazeCalibrationSample> _samples = new();
    private Frame? _pendingFrame;

    public GazeCaptureStep(IEyePipelineEventBus bus) : this(bus, TimeSpan.FromSeconds(120))
    {
    }

    /// <summary>
    /// Raw model-output/label pairs collected alongside the bin. Used by the
    /// fast affine calibration; empty if the pipeline or pose data was unavailable.
    /// </summary>
    public IReadOnlyList<GazeCalibrationSample> GetSamples()
    {
        lock (_sampleLock)
            return _samples.ToArray();
    }

    public int SampleCount
    {
        get
        {
            lock (_sampleLock)
                return _samples.Count;
        }
    }

    public override async Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct)
    {
        _bus.Subscribe<EyePipelineEvents.GazeCalibrationSampleEvent>(OnGazeCalibrationSample);
        try
        {
            await base.ExecuteAsync(dispatcher, ct);
        }
        finally
        {
            _bus.Unsubscribe<EyePipelineEvents.GazeCalibrationSampleEvent>(OnGazeCalibrationSample);
            lock (_sampleLock)
                _pendingFrame = null;
        }
    }

    public override void OnHmdPositionalData(HmdPositionalDataPacket positionalData)
    {
        if (!ShouldCollect)
            return;

        PositionalBinCollector.UpdatePositionalData(positionalData);
        _posDataTimer.Restart();
    }

    public override void OnNewEyeFrame(EyePipelineEvents.NewTransformedFrameEvent frame)
    {
        if (!ShouldCollect)
        {
            lock (_sampleLock)
                _pendingFrame = null;
            return;
        }

        Frame? added = null;
        if (_posDataTimer.Elapsed <= _posDataTimeout)
        {
            var images = frame.image.Split();
            try
            {
                added = PositionalBinCollector.AddFrame(images[1], images[0]);
            }
            finally
            {
                foreach (var image in images)
                    image.Dispose();
            }

            if (added is not null)
            {
                added.Header = added.Header with
                {
                    RoutineLeftLid = 1,
                    RoutineRightLid = 1,
                };
            }
        }

        // The calibration sample event for this same frame is published just
        // after inference; pair it with this header.
        lock (_sampleLock)
            _pendingFrame = added;
    }

    private void OnGazeCalibrationSample(EyePipelineEvents.GazeCalibrationSampleEvent sample)
    {
        Frame? frame;
        lock (_sampleLock)
        {
            frame = _pendingFrame;
            _pendingFrame = null;
            if (frame is null)
                return;

            _samples.Add(new GazeCalibrationSample(
                sample.Expressions,
                new[]
                {
                    frame.Header.LeftEyePitch,
                    frame.Header.LeftEyeYaw,
                    frame.Header.RightEyePitch,
                    frame.Header.RightEyeYaw
                },
                (ulong)_sampleClock.ElapsedMilliseconds));
        }
    }
}

public class BasePositionalAwareEyeCaptureStep(
    IEyePipelineEventBus eyePipelineEvent,
    string name,
    uint flags,
    TimeSpan time)
    : PositionalAwareCaptureStep(name, flags, time)
{
    public override async Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct)
    {
        dispatcher.RegisterHandler(this);

        eyePipelineEvent.Subscribe<EyePipelineEvents.NewTransformedFrameEvent>(OnNewEyeFrame);

        dispatcher.Dispatch(new RunVariableLenghtRoutinePacket(Name, TimeToTun));
        StartCollecting();
        await WaitForRoutineFinishAsync(ct);

        eyePipelineEvent.Unsubscribe<EyePipelineEvents.NewTransformedFrameEvent>(OnNewEyeFrame);
        dispatcher.UnRegisterHandler(this);

        if (ct.IsCancellationRequested)
            return;

        PositionalBinCollector.WriteBin(Name + ".bin");
    }
}

public class BaseEyeCaptureStep(
    IEyePipelineEventBus eyePipelineEvent,
    string name,
    uint flags,
    TimeSpan time,
    float lid = 0,
    float browRaise = 0,
    float browAngry = 0,
    float widen = 0,
    float squint = 0,
    float dilate = 0)
    : BaseCaptureStep(name, flags, time)
{
    public override async Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct)
    {
        dispatcher.RegisterHandler(this);

        eyePipelineEvent.Subscribe<EyePipelineEvents.NewTransformedFrameEvent>(OnNewEyeFrame);

        dispatcher.Dispatch(new RunVariableLenghtRoutinePacket(Name, TimeToTun));
        StartCollecting();
        await WaitForRoutineFinishAsync(ct);

        eyePipelineEvent.Unsubscribe<EyePipelineEvents.NewTransformedFrameEvent>(OnNewEyeFrame);
        dispatcher.UnRegisterHandler(this);

        if (ct.IsCancellationRequested)
            return;

        BinCollector.WriteBin(Name + ".bin");
    }

    public override Frame AddFrame(Mat[] images)
    {
        var frame = base.AddFrame(images);
        frame.Header = frame.Header with
        {
            RoutineLeftLid = lid,
            RoutineRightLid = lid,
            RoutineBrowRaise = browRaise,
            RoutineBrowAngry = browAngry,
            RoutineWiden = widen,
            RoutineSquint = squint,
            RoutineDilate = dilate,
        };
        return frame;
    }
}

public class CommandDispatchStep(string name) : ICalibrationStep
{
    public string Name { get; } = name;

    public Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct)
    {
        dispatcher.Dispatch(new RunFixedLenghtRoutinePacket(Name));
        return Task.CompletedTask;
    }
}

public class TrainerCalibrationStep(
    ITrainerService overlayTrainer,
    ProcessingLoopService processingLoop,
    TrainerOptions? options = null) : ICalibrationStep
{
    public string Name => "trainer";

    public async Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct)
    {
        var trainerOptions = options ?? new TrainerOptions();
        dispatcher.Dispatch(new RunVariableLenghtRoutinePacket(Name, TimeSpan.FromSeconds(180)));

        // The trainer already throttles its own output, but keep a small
        // interval here as well so a slow socket or a fast training step cannot
        // flood the overlay.
        var lastDispatch = Stopwatch.StartNew();
        var progressEvery = Math.Max(1, trainerOptions.ProgressEvery);
        var onProgressHandler = (TrainerProgressReportPacket packet) =>
        {
            if (packet.ProgressName == "Batch")
            {
                if (packet.CurrentProgress % progressEvery != 0)
                    return;
                if (lastDispatch.ElapsedMilliseconds < 100)
                    return;
            }

            lastDispatch.Restart();
            dispatcher.Dispatch(packet);
        };
        overlayTrainer.OnProgress += onProgressHandler;

        // Training is CPU-bound. Keep the live face/eye pipelines and the
        // preview from competing with it; the calibration overlay and its
        // progress socket run on their own threads and keep working.
        processingLoop.Pause();
        try
        {
            overlayTrainer.RunTraining(Path.Combine(Utils.ModelDataDirectory, "user_cal.bin"),
                Path.Combine(Utils.ModelDataDirectory, "tuned_temporal_eye_tracking_latest.onnx"),
                trainerOptions);
            await overlayTrainer.WaitAsync();
        }
        finally
        {
            overlayTrainer.OnProgress -= onProgressHandler;
            processingLoop.Start();
        }
    }
}

public class EyeCaptureStepFactory(IEyePipelineEventBus eyePipelineEvent)
{
    public BaseEyeCaptureStep Create(string name, uint flags, TimeSpan time,
        float lid = 0,
        float browRaise = 0,
        float browAngry = 0,
        float widen = 0,
        float squint = 0,
        float dilate = 0) =>
        new(eyePipelineEvent, name, flags, time, lid, browRaise, browAngry, widen, squint, dilate);
}

public class MergeBinsStep(params string[] binNames) : ICalibrationStep
{
    public string Name => "bin_merger";

    public Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct)
    {
        MergeBins("user_cal.bin", binNames);
        return Task.CompletedTask;
    }

    private static void MergeBins(string result, params string[] inputs)
    {
        var resultPath = Path.Combine(Utils.ModelDataDirectory, result);
        var inputPaths = inputs
            .Select(i => Path.Combine(Utils.ModelDataDirectory, i))
            .Where(File.Exists)
            .ToArray();

        if (inputPaths.Length == 0)
            throw new FileNotFoundException(
                $"No capture files found to merge into {result}: {string.Join(", ", inputs)}");

        CaptureBin.IO.CaptureBin.Concatenate(resultPath, inputPaths);
    }
}

public class EyeCalibration(
    EyeCaptureStepFactory eyeCaptureStepFactory,
    ITrainerService trainer,
    ProcessingLoopService processingLoop,
    IEyePipelineEventBus eyePipelineEventBus,
    GazeCalibrationService gazeCalibration,
    EyePipelineManager eyePipelineManager,
    ILocalSettingsService localSettings,
    ILogger<AffineGazeCalibrationStep> affineLogger)
{
    private const string EyelidEnhancerSetting = "EyeHome_EyelidEnhancerType";

    private static readonly TimeSpan ShortTutorial = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BlinkTutorial = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Set by the active calibration routine. False means the affine path was
    /// used and no new ONNX model should be moved into the model directory.
    /// </summary>
    public bool LastCalibrationTrainedModel { get; private set; }

    private bool UseAffineGazeCalibration =>
        localSettings.ReadSetting("AppSettings_UseAffineGazeCalibration", true);

    private bool IsPfldEnabled()
    {
        var enhancerType = localSettings.ReadSetting<string>(EyelidEnhancerSetting, "pfld") ?? "pfld";
        // EyePipelineManager treats anything except an explicit "disabled" as
        // PFLD (unknown values fall back to PFLD), but it also disables the
        // enhancer when the model file is missing. Mirror both conditions so we
        // do not skip blink training while the runtime has no PFLD model.
        if (string.Equals(enhancerType, "disabled", StringComparison.OrdinalIgnoreCase))
            return false;

        var modelName = localSettings.ReadSetting<string>("EyeHome_EyelidModel", "pfld-sim.onnx")
                        ?? "pfld-sim.onnx";
        return File.Exists(Path.Combine(AppContext.BaseDirectory, modelName));
    }

    private TrainerOptions CreateTrainerOptions(params string[] parts) => new()
    {
        Parts = parts,
        Epochs = 12,
        MinSteps = 200,
        WarmStart = true,
        ProgressEvery = 25,
    };

    private BaseEyeCaptureStep CreateBlinkCapture() =>
        eyeCaptureStepFactory.Create("blink",
            CaptureFlags.FLAG_GOOD_DATA |
            CaptureFlags.FLAG_IN_MOVEMENT |
            CaptureFlags.FLAG_VERSION_BIT1 |
            CaptureFlags.FLAG_ROUTINE_BIT1,
            TimeSpan.FromSeconds(15),
            lid: 0
        );

    private void AddGazeCalibrationSteps(List<ICalibrationStep> steps, GazeCaptureStep gazeStep)
    {
        // Gaze-only calibration must not mix blink frames into the gaze model;
        // the trainer reuses a cached blink submodel for export when needed.
        steps.Add(new MergeBinsStep("gaze.bin"));

        if (UseAffineGazeCalibration)
        {
            LastCalibrationTrainedModel = false;
            var fallbackTrainer = new TrainerCalibrationStep(
                trainer, processingLoop, CreateTrainerOptions("gaze"));
            steps.Add(new AffineGazeCalibrationStep(
                gazeStep.GetSamples,
                () => eyePipelineManager.CurrentEyeModelHash,
                gazeCalibration,
                (dispatcher, ct) => fallbackTrainer.ExecuteAsync(dispatcher, ct),
                trained => LastCalibrationTrainedModel = trained,
                affineLogger));
        }
        else
        {
            LastCalibrationTrainedModel = true;
            steps.Add(new TrainerCalibrationStep(
                trainer, processingLoop, CreateTrainerOptions("gaze")));
        }
    }

    public IEnumerable<ICalibrationStep> BasicAllCalibration()
    {
        LastCalibrationTrainedModel = true;
        var pfldEnabled = IsPfldEnabled();
        var gazeStep = new GazeCaptureStep(eyePipelineEventBus, TimeSpan.FromSeconds(45));
        List<ICalibrationStep> steps =
        [
            new BaseTutorialStep("gazetutorialshort", ShortTutorial),
            gazeStep,
            new ValidateGazeCaptureStep(),
        ];

        if (pfldEnabled)
        {
            // PFLD owns the eyelid channels at runtime, so blink samples would
            // only spend capture time and produce an unused blink submodel.
            AddGazeCalibrationSteps(steps, gazeStep);
        }
        else
        {
            steps.Add(new BaseTutorialStep("blinktutorial", BlinkTutorial));
            steps.Add(CreateBlinkCapture());
            steps.Add(new MergeBinsStep("gaze.bin", "blink.bin"));
            steps.Add(new TrainerCalibrationStep(trainer, processingLoop,
                CreateTrainerOptions("gaze", "blink")));
        }

        steps.Add(new CommandDispatchStep("close"));
        return steps;
    }

    public IEnumerable<ICalibrationStep> BasicAllCalibrationQuick()
    {
        LastCalibrationTrainedModel = true;
        var pfldEnabled = IsPfldEnabled();
        var gazeStep = new GazeCaptureStep(eyePipelineEventBus, TimeSpan.FromSeconds(20));
        List<ICalibrationStep> steps =
        [
            new BaseTutorialStep("gazetutorialshort", ShortTutorial),
            gazeStep,
            new ValidateGazeCaptureStep(),
        ];

        if (pfldEnabled)
        {
            AddGazeCalibrationSteps(steps, gazeStep);
        }
        else
        {
            steps.Add(new BaseTutorialStep("blinktutorial", BlinkTutorial));
            steps.Add(CreateBlinkCapture());
            steps.Add(new MergeBinsStep("gaze.bin", "blink.bin"));
            steps.Add(new TrainerCalibrationStep(trainer, processingLoop,
                CreateTrainerOptions("gaze", "blink")));
        }

        steps.Add(new CommandDispatchStep("close"));
        return steps;
    }

    public IEnumerable<ICalibrationStep> GazeCalibration()
    {
        LastCalibrationTrainedModel = true;
        var gazeStep = new GazeCaptureStep(eyePipelineEventBus, TimeSpan.FromSeconds(30));
        List<ICalibrationStep> steps =
        [
            new BaseTutorialStep("gazetutorialshort", ShortTutorial),
            gazeStep,
            new ValidateGazeCaptureStep()
        ];

        AddGazeCalibrationSteps(steps, gazeStep);
        steps.Add(new CommandDispatchStep("close"));
        return steps;
    }

    public IEnumerable<ICalibrationStep> BlinkCalibration()
    {
        LastCalibrationTrainedModel = true;
        List<ICalibrationStep> steps =
        [
            new BaseTutorialStep("blinktutorial", BlinkTutorial),
            CreateBlinkCapture(),

            // Open-eye frames from gaze.bin act as blink negatives. The merge
            // step skips the file when it does not exist (first-ever run).
            new MergeBinsStep("gaze.bin", "blink.bin"),
            new TrainerCalibrationStep(trainer, processingLoop,
                CreateTrainerOptions("blink")),
            new CommandDispatchStep("close")
        ];

        return steps;
    }
}
