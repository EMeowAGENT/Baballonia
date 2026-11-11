using Baballonia.CaptureBin.IO;
using Baballonia.Contracts;
using Baballonia.Services;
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
        PositionalBinCollector.AddFrame(images[1], images[0]);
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
        AddFrame(images);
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
    private Stopwatch _posDataTimer = new();
    private readonly TimeSpan _posDataTimeout = TimeSpan.FromSeconds(0.2);

    public GazeCaptureStep(IEyePipelineEventBus bus) : this(bus, TimeSpan.FromSeconds(120))
    {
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
            return;
        if (_posDataTimer.Elapsed <= _posDataTimeout)
        {
            var images = frame.image.Split();
            var f = PositionalBinCollector.AddFrame(images[1], images[0]);
            if (f is not null)
            {
                f.Header = f.Header with
                {
                    RoutineLeftLid = 1,
                    RoutineRightLid = 1,
                };
            }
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
    ILocalSettingsService localSettings)
{
    private const string EyelidEnhancerSetting = "EyeHome_EyelidEnhancerType";

    private static readonly TimeSpan ShortTutorial = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BlinkTutorial = TimeSpan.FromSeconds(4);

    private bool IsPfldEnabled()
    {
        var enhancerType = localSettings.ReadSetting<string>(EyelidEnhancerSetting, "pfld") ?? "pfld";
        // EyePipelineManager treats anything except an explicit "disabled" as
        // PFLD (unknown values fall back to PFLD), so mirror that here.
        return !string.Equals(enhancerType, "disabled", StringComparison.OrdinalIgnoreCase);
    }

    private TrainerOptions CreateTrainerOptions(params string[] parts) => new()
    {
        Parts = parts,
        Epochs = 12,
        MinSteps = 400,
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

    public IEnumerable<ICalibrationStep> BasicAllCalibration()
    {
        var pfldEnabled = IsPfldEnabled();

        List<ICalibrationStep> steps =
        [
            new BaseTutorialStep("gazetutorialshort", ShortTutorial),
            new GazeCaptureStep(eyePipelineEventBus, TimeSpan.FromSeconds(45)),
            new ValidateGazeCaptureStep(),
        ];

        if (pfldEnabled)
        {
            // PFLD owns the eyelid channels at runtime, so blink samples would
            // only spend capture time and produce an unused blink submodel.
            steps.Add(new MergeBinsStep("gaze.bin"));
            steps.Add(new TrainerCalibrationStep(trainer, processingLoop,
                CreateTrainerOptions("gaze")));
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
        var pfldEnabled = IsPfldEnabled();

        List<ICalibrationStep> steps =
        [
            new BaseTutorialStep("gazetutorialshort", ShortTutorial),
            new GazeCaptureStep(eyePipelineEventBus, TimeSpan.FromSeconds(20)),
            new ValidateGazeCaptureStep(),
        ];

        if (pfldEnabled)
        {
            steps.Add(new MergeBinsStep("gaze.bin"));
            steps.Add(new TrainerCalibrationStep(trainer, processingLoop,
                CreateTrainerOptions("gaze")));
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
        List<ICalibrationStep> steps =
        [
            new BaseTutorialStep("gazetutorialshort", ShortTutorial),
            new GazeCaptureStep(eyePipelineEventBus, TimeSpan.FromSeconds(30)),
            new ValidateGazeCaptureStep(),

            // Gaze-only calibration must not mix blink frames into the gaze
            // model; the trainer reuses a cached blink submodel for export.
            new MergeBinsStep("gaze.bin"),
            new TrainerCalibrationStep(trainer, processingLoop,
                CreateTrainerOptions("gaze")),
            new CommandDispatchStep("close")
        ];

        return steps;
    }

    public IEnumerable<ICalibrationStep> BlinkCalibration()
    {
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
