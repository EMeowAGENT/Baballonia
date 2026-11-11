using Baballonia.Contracts;
using Baballonia.Services.Calibration;
using Baballonia.Services.Inference;
using Baballonia.Services.Inference.Filters;
using Baballonia.Services.Inference.Models;
using Baballonia.Services.Inference.VideoSources;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Baballonia.Services;

/// <summary>
/// This class should be the only place where direct Pipeline modifications happen
/// </summary>
public class EyePipelineManager
{
    private readonly ILogger<EyePipelineManager> _logger;
    private readonly EyeProcessingPipeline _pipeline;
    private readonly ILocalSettingsService _localSettings;
    private readonly InferenceFactory _inferenceFactory;
    private readonly SingleCameraSourceFactory _singleCameraSourceFactory;
    private readonly GazeCalibrationService _gazeCalibration;

    private string? _currentLeftAddress;
    private string? _currentRightAddress;
    private string? _currentEyeModelHash;

    private bool _hasLoadedEyelidEnhancer;
    private string? _loadedEyelidEnhancerType;
    private string? _loadedEyelidModel;
    private EyeProcessingPipeline.EyelidMode _loadedEyelidMode;

    /// <summary>
    /// MD5 of the currently loaded eye model, or null when it could not be hashed.
    /// Pass this to <see cref="GazeCalibrationService.TryFitAndSave"/> from the
    /// capture step so the saved affine is bound to the model it was fitted for.
    /// </summary>
    public string? CurrentEyeModelHash => _currentEyeModelHash;

    /// <summary>The shared gaze calibration service used by the eye pipeline.</summary>
    public GazeCalibrationService GazeCalibration => _gazeCalibration;

    public EyePipelineManager(ILogger<EyePipelineManager> logger, EyeProcessingPipeline pipeline,
        ILocalSettingsService localSettings, InferenceFactory inferenceFactory,
        SingleCameraSourceFactory singleCameraSourceFactory, GazeCalibrationService gazeCalibration)
    {
        _logger = logger;
        _pipeline = pipeline;
        _localSettings = localSettings;
        _inferenceFactory = inferenceFactory;
        _singleCameraSourceFactory = singleCameraSourceFactory;
        _gazeCalibration = gazeCalibration;

        InitializePipeline();
    }


    public void InitializePipeline()
    {
        _pipeline.ImageConverter = new MatToFloatTensorConverter();
        var dualTransformer = new DualImageTransformer();
        dualTransformer.LeftTransformer.TargetSize = new Size(128, 128);
        dualTransformer.RightTransformer.TargetSize = new Size(128, 128);
        _pipeline.ImageTransformer = dualTransformer;
        _pipeline.GazeCalibration = _gazeCalibration;

        _ = LoadInferenceAsync();
        LoadFilter();
        LoadEyeStabilization();
        LoadEyelidEnhancer();
    }

    public async Task LoadInferenceAsync()
    {
        var inf = await Task.Run(CreateInference);
        _pipeline.InferenceService = inf;
        LoadGazeCalibration();
    }

    private DefaultInferenceRunner CreateInference()
    {
        return _inferenceFactory.Create(ResolveEyeModelPath());
    }

    private string ResolveEyeModelPath()
    {
        const string defaultEyeModelName = "eyeModel.onnx";
        var eyeModelName = _localSettings.ReadSetting<string>("EyeHome_EyeModel", defaultEyeModelName);
        var eyeModelPath = Path.Combine(AppContext.BaseDirectory, eyeModelName);

        if (File.Exists(eyeModelPath)) return eyeModelPath;
        _logger.LogError("{} Does not exists, Loading default...", eyeModelPath);

        return Path.Combine(AppContext.BaseDirectory, defaultEyeModelName);
    }

    public void LoadInference()
    {
        _pipeline.InferenceService = CreateInference();
        LoadGazeCalibration();
    }

    /// <summary>
    /// (Re)loads the affine gaze calibration for the currently active eye model.
    /// Call this after changing <c>EyeHome_EyeModel</c> or after training a new
    /// model so stale affine state from a previous model can never be applied.
    /// </summary>
    public void LoadGazeCalibration()
    {
        string hash;
        try
        {
            var modelPath = ResolveEyeModelPath();
            hash = File.Exists(modelPath) ? Utils.GenerateMD5(modelPath) : string.Empty;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not hash the active eye model; gaze calibration disabled");
            hash = string.Empty;
        }

        _currentEyeModelHash = string.IsNullOrEmpty(hash) ? null : hash;
        _gazeCalibration.Load(hash);
    }

    public void LoadFilter()
    {
        var enabled = _localSettings.ReadSetting("AppSettings_OneEuroEnabled", true);
        var cutoff = _localSettings.ReadSetting("AppSettings_OneEuroMinFreqCutoff", 0.5f);
        var speedCutoff = _localSettings.ReadSetting("AppSettings_OneEuroSpeedCutoff", 3f);

        if (!enabled)
        {
            _pipeline.Filter = null;
            return;
        }

        // Gaze needs to follow saccades, while the eyelid channels benefit from
        // more smoothing. Keep the existing global setting for the lids and give
        // the four gaze channels a faster default cutoff (tunable via settings).
        var gazeCutoff = _localSettings.ReadSetting("AppSettings_EyeOneEuroGazeMinFreqCutoff",
            Math.Max(cutoff, 4f));
        var gazeBeta = _localSettings.ReadSetting("AppSettings_EyeOneEuroGazeSpeedCutoff",
            Math.Max(speedCutoff, 2f));

        var eyeArray = new float[Utils.EyeRawExpressions];
        var minCutoffs = new[]
        {
            gazeCutoff, gazeCutoff, cutoff,
            gazeCutoff, gazeCutoff, cutoff
        };
        var betas = new[]
        {
            gazeBeta, gazeBeta, speedCutoff,
            gazeBeta, gazeBeta, speedCutoff
        };

        _pipeline.Filter = new OneEuroFilter(eyeArray, minCutoffs, betas);
    }

    public void LoadEyeStabilization()
    {
        var stabilizeEyes = _localSettings.ReadSetting<bool>("AppSettings_StabilizeEyes", true);
        _pipeline.StabilizeEyes = stabilizeEyes;
    }

    public void SetEyelidMode(EyeProcessingPipeline.EyelidMode mode)
    {
        _pipeline.EyelidModeSetting = mode;
        try
        {
            _localSettings.SaveSetting("EyeHome_EyelidMode", mode.ToString());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save eyelid mode");
        }

        LoadEyelidEnhancer(force: true);
    }

    public Task<bool> CalibrateEyelidsAsync(TimeSpan duration, CancellationToken cancellationToken = default)
    {
        if (_pipeline.EyelidEnhancer == null)
        {
            _logger.LogWarning("Eyelid calibration requested but no eyelid enhancer is loaded.");
            return Task.FromResult(false);
        }

        return _pipeline.EyelidEnhancer.CalibrateAsync(duration, cancellationToken);
    }

    public void LoadEyelidEnhancer()
    {
        LoadEyelidEnhancer(force: false);
    }

    private void LoadEyelidEnhancer(bool force)
    {
        var enhancerType = _localSettings.ReadSetting<string>("EyeHome_EyelidEnhancerType", "pfld") ?? "pfld";
        var modelName = _localSettings.ReadSetting<string>("EyeHome_EyelidModel", "pfld-sim.onnx") ?? "pfld-sim.onnx";
        var modeStr = _localSettings.ReadSetting<string>("EyeHome_EyelidMode", "Both") ?? "Both";
        var mode = modeStr switch
        {
            "LeftOnly" => EyeProcessingPipeline.EyelidMode.LeftOnly,
            "RightOnly" => EyeProcessingPipeline.EyelidMode.RightOnly,
            _ => EyeProcessingPipeline.EyelidMode.Both
        };

        _pipeline.EyelidModeSetting = mode;

        if (!force &&
            _hasLoadedEyelidEnhancer &&
            string.Equals(_loadedEyelidEnhancerType, enhancerType, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_loadedEyelidModel, modelName, StringComparison.OrdinalIgnoreCase) &&
            _loadedEyelidMode == mode)
        {
            return;
        }

        var previousEnhancer = _pipeline.EyelidEnhancer;
        _pipeline.EyelidEnhancer = null;
        previousEnhancer?.Dispose();
        _hasLoadedEyelidEnhancer = true;
        _loadedEyelidEnhancerType = enhancerType;
        _loadedEyelidModel = modelName;
        _loadedEyelidMode = mode;

        if (string.Equals(enhancerType, "disabled", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation("Eyelid enhancer disabled through settings.");
            return;
        }

        if (!string.Equals(enhancerType, "pfld", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "Unknown eyelid enhancer type '{Type}', falling back to PFLD",
                enhancerType);
            _loadedEyelidEnhancerType = "pfld";
        }

        var modelPath = Path.Combine(AppContext.BaseDirectory, modelName);
        if (!File.Exists(modelPath))
        {
            _logger.LogWarning(
                "PFLD eyelid model {ModelPath} was not found; eyelid enhancer disabled",
                modelPath);
            return;
        }

        try
        {
            var runner = _inferenceFactory.Create(modelPath);
            _pipeline.EyelidEnhancer = new PfldSimEyelidEnhancer(runner, _logger, _localSettings, mode);
            _logger.LogInformation(
                "Initialized PFLD eyelid enhancer with {Model} (mode={Mode})",
                modelName,
                mode);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize PFLD eyelid enhancer using {ModelPath}", modelPath);
        }
    }

    public void SetLeftTransformation(CameraSettings cameraSettings)
    {
        if (_pipeline.ImageTransformer is DualImageTransformer dualImageTransformer)
        {
            dualImageTransformer.LeftTransformer.Transformation = cameraSettings;
        }
    }
    public void SetRightTransformation(CameraSettings cameraSettings)
    {
        if (_pipeline.ImageTransformer is DualImageTransformer dualImageTransformer)
        {
            dualImageTransformer.RightTransformer.Transformation = cameraSettings;
        }
    }

    public async Task<bool> StartLeftVideoSource(string cameraAddress, string preferredBackend)
    {
        if (string.IsNullOrEmpty(cameraAddress))
            return false;

        if (_pipeline.VideoSource == null)
        {
            SingleCameraSource cam;
            if (string.IsNullOrEmpty(preferredBackend))
                cam = await _singleCameraSourceFactory.CreateStart(cameraAddress);
            else
                cam = await _singleCameraSourceFactory.CreateStart(cameraAddress, preferredBackend);

            if (cam == null)
                return false;

            var source = new DualCameraSource();
            source.LeftCam = cam;
            _pipeline.VideoSource = source;
            _currentLeftAddress = cameraAddress;
            return true;
        }

        if (_pipeline.VideoSource is DualCameraSource dualCameraSource)
            if (cameraAddress == _currentRightAddress && _currentRightAddress != null)
            {
                var tmp = dualCameraSource.RightCam;
                _pipeline.VideoSource = tmp;
                _currentLeftAddress = cameraAddress;
                return true;
            }
            else
            {
                if (dualCameraSource.LeftCam != null)
                {
                    dualCameraSource.LeftCam.Dispose();
                    dualCameraSource.LeftCam = null;
                }

                var cam = await _singleCameraSourceFactory.CreateStart(cameraAddress, preferredBackend);
                if (cam == null)
                    return false;
                dualCameraSource.LeftCam = cam;
                _currentLeftAddress = cameraAddress;
                return true;
            }

        if (_pipeline.VideoSource is SingleCameraSource singleCameraSource)
        {
            if (_currentLeftAddress == cameraAddress && _currentLeftAddress != null)
                return true;

            var cam = await _singleCameraSourceFactory.CreateStart(cameraAddress, preferredBackend);
            if (cam == null)
                return false;

            var tmp = singleCameraSource;
            _pipeline.VideoSource = null;
            var source = new DualCameraSource();
            source.LeftCam = cam;
            source.RightCam = tmp;

            _currentLeftAddress = cameraAddress;
            return true;
        }

        return true;
    }

    public async Task<bool> StartRightVideoSource(string cameraAddress, string preferredBackend)
    {
        if (string.IsNullOrEmpty(cameraAddress))
            return false;

        if (_pipeline.VideoSource == null)
        {
            SingleCameraSource cam;
            if (string.IsNullOrEmpty(preferredBackend))
                cam = await _singleCameraSourceFactory.CreateStart(cameraAddress);
            else
                cam = await _singleCameraSourceFactory.CreateStart(cameraAddress, preferredBackend);

            if (cam == null)
                return false;

            var source = new DualCameraSource();
            source.RightCam = cam;
            _pipeline.VideoSource = source;
            _currentRightAddress = cameraAddress;
            return true;
        }

        if (_pipeline.VideoSource is DualCameraSource dualCameraSource)
            if (cameraAddress == _currentLeftAddress && _currentLeftAddress != null)
            {
                var tmp = dualCameraSource.LeftCam;
                _pipeline.VideoSource = tmp;
                _currentRightAddress = cameraAddress;
                return true;
            }
            else
            {
                if (dualCameraSource.RightCam != null)
                {
                    dualCameraSource.RightCam.Dispose();
                    dualCameraSource.RightCam = null;
                }

                var cam = await _singleCameraSourceFactory.CreateStart(cameraAddress, preferredBackend);
                if (cam == null)
                    return false;
                dualCameraSource.RightCam = cam;
                _currentRightAddress = cameraAddress;
                return true;
            }

        if (_pipeline.VideoSource is SingleCameraSource singleCameraSource)
        {
            if (_currentRightAddress == cameraAddress && _currentRightAddress != null)
                return true;

            var cam = await _singleCameraSourceFactory.CreateStart(cameraAddress, preferredBackend);
            if (cam == null)
                return false;

            var tmp = singleCameraSource;
            _pipeline.VideoSource = null;
            var source = new DualCameraSource();
            source.RightCam = cam;
            source.LeftCam = tmp;

            _currentRightAddress = cameraAddress;
            return true;
        }

        return true;
    }

    public async Task<bool> TryStartLeftIfNotRunning(string cameraAddress, string preferredBackend)
    {
        switch (_pipeline.VideoSource)
        {
            case SingleCameraSource singleCameraSource:
            case DualCameraSource { LeftCam: not null }:
                return true;
            default:
                return await StartLeftVideoSource(cameraAddress, preferredBackend);
        }
    }
    public async Task<bool> TryStartRightIfNotRunning(string cameraAddress, string preferredBackend)
    {
        switch (_pipeline.VideoSource)
        {
            case SingleCameraSource singleCameraSource:
            case DualCameraSource { RightCam: not null }:
                return true;
            default:
                return await StartRightVideoSource(cameraAddress, preferredBackend);
        }
    }
    public void StopLeftCamera()
    {
        _currentLeftAddress = null;
        if (_pipeline.VideoSource is DualCameraSource dualCameraSource)
        {
            dualCameraSource.LeftCam?.Dispose();
            dualCameraSource.LeftCam = null;
        }

        if (_pipeline.VideoSource is SingleCameraSource singleCameraSource)
        {
            singleCameraSource.Dispose();
            _pipeline.VideoSource = null;
            _currentRightAddress = null;
        }
    }

    public void StopRightCamera()
    {
        _currentRightAddress = null;
        if (_pipeline.VideoSource is DualCameraSource dualCameraSource)
        {
            dualCameraSource.RightCam?.Dispose();
            dualCameraSource.RightCam = null;
        }

        if (_pipeline.VideoSource is SingleCameraSource singleCameraSource)
        {
            singleCameraSource.Dispose();
            _pipeline.VideoSource = null;
            _currentLeftAddress = null;
        }
    }

    public void StopAllCameras()
    {
        _currentRightAddress = null;
        _currentLeftAddress = null;
        _pipeline.VideoSource?.Dispose();
        _pipeline.VideoSource = null;
    }

    public bool IsUsingSameCamera()
    {
        return _currentLeftAddress == _currentRightAddress && _currentLeftAddress != null;
    }

    public void SetFilter(IFilter? filter)
    {
        _pipeline.Filter = filter;
    }
}
