using Baballonia.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Newtonsoft.Json;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Baballonia.Services;

public class DefaultInferenceRunner(ILoggerFactory loggerFactory) : IInferenceRunner
{
    public Size InputSize { get; private set; }
    public int OutputSize { get; private set; }
    public DenseTensor<float> InputTensor;
    private ILogger _logger;
    private string _inputName;
    private InferenceSession _session;
    private string[] _outputExpressionNames;
    private bool _isOldEyeModel;
    private string _activeProvider = "CPUExecutionProvider";

    /// <summary>
    /// Execution provider that was successfully registered for the current session
    /// ("CPUExecutionProvider" when no accelerator could be used).
    /// </summary>
    public string ActiveProvider => _activeProvider;


    /// <summary>
    /// Loads/reloads the ONNX model and setups the environment
    /// </summary>
    public void Setup(string modelPath, bool useGpu = true)
    {
        if (!File.Exists(modelPath))
            throw new FileNotFoundException($"{modelPath} does not exist");

        _logger = loggerFactory.CreateLogger(this.GetType().Name + "." + Path.GetFileName(modelPath));

        SessionOptions sessionOptions = SetupSessionOptions();
        if (useGpu)
            ConfigurePlatformSpecificGpu(sessionOptions, modelPath);
        else
        {
            sessionOptions.AppendExecutionProvider_CPU();
            _activeProvider = "CPUExecutionProvider";
        }

        _session = new InferenceSession(modelPath, sessionOptions);
        LogActiveExecutionProviders(modelPath);
        _inputName = _session.InputMetadata.Keys.First();
        var dimensions = _session.InputMetadata.Values.First().Dimensions;
        InputSize = new Size(dimensions[2], dimensions[3]);

        InputTensor = new DenseTensor<float>([1, dimensions[1], dimensions[2], dimensions[3]]);

        InitializeModelMetadata();

        _logger.LogInformation("{} initialization finished", modelPath);
    }

    /// <summary>
    /// Reads and caches model metadata once during initialization
    /// </summary>
    private void InitializeModelMetadata()
    {
        _isOldEyeModel = _session.ModelMetadata.CustomMetadataMap.Count() == 0;

        if (!_isOldEyeModel)
        {
            var metadataJson = _session.ModelMetadata.CustomMetadataMap["blendshape_names"];
            _outputExpressionNames = JsonConvert.DeserializeObject<string[]>(metadataJson)!;
        }
    }

    /// <summary>
    /// Per-platform hardware accel. detection/activation
    /// </summary>
    /// <param name="sessionOptions"></param>
    /// <param name="modelName"></param>
    private void ConfigurePlatformSpecificGpu(SessionOptions sessionOptions, string modelName)
    {
        // "The Android Neural Networks API (NNAPI) is an Android C API designed for
        // running computationally intensive operations for machine learning on Android devices."
        // It was added in Android 8.1 and will be deprecated in Android 15
        if (OperatingSystem.IsAndroid() &&
            OperatingSystem.IsAndroidVersionAtLeast(8, 1) && // At least 8.1
            !OperatingSystem.IsAndroidVersionAtLeast(15)) // At most 15
        {
            sessionOptions.AppendExecutionProvider_Nnapi();
            _activeProvider = "NnapiExecutionProvider";
            _logger.LogInformation("Initialized ExecutionProvider: nnAPI for {ModelName}", modelName);
            return;
        }

        if (OperatingSystem.IsIOS() ||
            OperatingSystem.IsMacCatalyst() ||
            OperatingSystem.IsMacOS() ||
            OperatingSystem.IsWatchOS() ||
            OperatingSystem.IsTvOS())
        {
            sessionOptions.AppendExecutionProvider_CoreML();
            _activeProvider = "CoreMLExecutionProvider";
            _logger.LogInformation("Initialized ExecutionProvider: CoreML for {ModelName}", modelName);
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            // If DirectML is supported on the user's system, try using it first.
            // This has support for both AMD and Nvidia GPUs, and uses less memory in my testing
            try
            {
                sessionOptions.AppendExecutionProvider_DML();
                _activeProvider = "DmlExecutionProvider";
                _logger.LogInformation("Initialized ExecutionProvider: DirectML for {ModelName}", modelName);
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Failed to create DML Execution Provider on Windows. Falling back to CUDA...");
            }
        }

        // If the user's system does not support DirectML (for whatever reason,
        // it's shipped with Windows 10, version 1903(10.0; Build 18362)+
        // Fallback on good ol' CUDA
        PreloadCudaDependencies();
        try
        {
            sessionOptions.AppendExecutionProvider_CUDA();
            _activeProvider = "CUDAExecutionProvider";
            _logger.LogInformation("Initialized ExecutionProvider: CUDA for {ModelName}", modelName);
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to create CUDA Execution Provider for {ModelName}", modelName);
        }

        // And, if CUDA fails (or we have an AMD card)
        // Try one more time with MiGraphX
        try
        {
            sessionOptions.AppendExecutionProvider_MIGraphX();
            _activeProvider = "MIGraphXExecutionProvider";
            _logger.LogInformation("Initialized ExecutionProvider: MIGraphX for {ModelName}", modelName);
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to create MIGraphX Execution Provider for {ModelName}", modelName);
        }

        // Finally, try OpenVINO (for Intel CPUs/GPUs)
        try
        {
            sessionOptions.AppendExecutionProvider_OpenVINO();
            _activeProvider = "OpenVINOExecutionProvider";
            _logger.LogInformation("Initialized ExecutionProvider: OpenVINO for {ModelName}", modelName);
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to create OpenVINO Execution Provider for {ModelName}", modelName);
        }

        _logger.LogWarning("No GPU acceleration will be applied for {ModelName}.", modelName);
        sessionOptions.AppendExecutionProvider_CPU();
        _activeProvider = "CPUExecutionProvider";
    }

    /// <summary>
    /// Loads the CUDA EP's runtime dependencies into the global symbol scope before the
    /// provider shared library is opened.
    /// <para>
    /// The Arch <c>onnxruntime-cuda</c> package builds <c>libonnxruntime_providers_cuda.so</c>
    /// with references to cuDNN symbols but without a corresponding <c>DT_NEEDED</c> entry for
    /// <c>libcudnn.so</c>. Loading the provider then fails with
    /// "Failed to load shared library" / "undefined symbol: cudnnGetConvolutionBackwardDataAlgorithm_v7".
    /// <c>NativeLibrary.Load</c> uses <c>RTLD_LOCAL</c>, so the dependency has to be opened with
    /// <c>RTLD_GLOBAL</c> for the provider library to resolve against it.
    /// </para>
    /// </summary>
    private void PreloadCudaDependencies()
    {
        if (!OperatingSystem.IsLinux())
            return;

        foreach (var library in CudnnLibraries)
        {
            try
            {
                if (DlOpen(library, RtldNow | RtldGlobal) != IntPtr.Zero)
                {
                    _logger.LogDebug("Preloaded {Library} for the CUDA Execution Provider", library);
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not preload {Library} for the CUDA Execution Provider", library);
            }
        }

        _logger.LogDebug(
            "Could not preload cuDNN; the CUDA Execution Provider will fail to load if the provider library does not declare it");
    }

    /// <summary>
    /// Logs which execution providers the session actually ended up with.
    /// Runs once per model load, never per inference frame.
    /// </summary>
    private void LogActiveExecutionProviders(string modelPath)
    {
        var modelName = Path.GetFileName(modelPath);
        string ortVersion;
        string[] availableProviders;
        try
        {
            ortVersion = OrtEnv.Instance().GetVersionString() ?? "unknown";
            availableProviders = OrtEnv.Instance().GetAvailableProviders();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not query the ONNX Runtime environment for {ModelName}", modelName);
            availableProviders = [];
            ortVersion = "unknown";
        }

        _logger.LogInformation(
            "{ModelName}: execution provider {ActiveProvider} requested; native ORT {OrtVersion}; compiled providers: {AvailableProviders}",
            modelName, _activeProvider, ortVersion,
            availableProviders.Length > 0 ? string.Join(", ", availableProviders) : "unknown");

        try
        {
            // GetEpDeviceForInputs was added in ONNX Runtime 1.23. The library project still
            // compiles against the managed 1.22 package pulled in by Microsoft.ML.OnnxTransformer,
            // so probe for it at runtime instead of taking a hard compile-time dependency.
            var method = typeof(InferenceSession).GetMethod(
                "GetEpDeviceForInputs", Type.EmptyTypes);
            if (method?.Invoke(_session, null) is System.Collections.IEnumerable devices)
            {
                var inputProviders = devices
                    .Cast<object>()
                    .Select(device => device.GetType().GetProperty("EpName")?.GetValue(device) as string)
                    .Where(name => !string.IsNullOrEmpty(name))
                    .Distinct()
                    .ToArray();
                if (inputProviders.Length > 0)
                    _logger.LogDebug("{ModelName}: input EP device(s): {InputProviders}",
                        modelName, string.Join(", ", inputProviders));
            }
        }
        catch (Exception ex)
        {
            // Requires native ORT >= 1.23; an older system library does not expose this query.
            _logger.LogDebug(ex, "{ModelName}: could not query per-input EP devices", modelName);
        }
    }

    /// <summary>
    /// Make our SessionOptions *fancy*
    /// </summary>
    /// <returns></returns>
    private SessionOptions SetupSessionOptions()
    {
        // Random environment variable(s) to speed up webcam opening on the MSMF backend.
        // https://github.com/opencv/opencv/issues/17687
        Environment.SetEnvironmentVariable("OPENCV_VIDEOIO_MSMF_ENABLE_HW_TRANSFORMS", "0");
        Environment.SetEnvironmentVariable("OMP_NUM_THREADS", "1");

        // Setup inference backend
        var sessionOptions = new SessionOptions();
        sessionOptions.InterOpNumThreads = 1;
        sessionOptions.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
        // ~3% savings worth ~6ms avg latency. Not noticeable at 60fps?
        sessionOptions.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        sessionOptions.EnableMemoryPattern = true;
        return sessionOptions;
    }

    private const int RtldNow = 2;
    private const int RtldGlobal = 0x100;

    private static readonly string[] CudnnLibraries = ["libcudnn.so.9", "libcudnn.so"];

    [DllImport("libdl.so.2", EntryPoint = "dlopen", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr DlOpen(string fileName, int flags);

    /// <summary>
    /// Runs inference on current InputTensor
    /// </summary>
    /// <returns></returns>
    public float[] Run()
    {
        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor(_inputName, InputTensor)
        };

        using var results = _session.Run(inputs);

        var tensors = results
            .Select(result => result.AsEnumerable<float>().ToArray())
            .ToArray();
        var flattened = tensors.SelectMany(values => values).ToArray();

        float[] output;
        if (_outputExpressionNames is { Length: > 0 } names &&
            flattened.Length == names.Length &&
            EyePipelineNames.All(name => names.Contains(name)))
        {
            // Newer trainers export one tensor per sub-model (gaze/blink/brow,
            // per side) instead of the old single [batch, 6] tensor. The
            // metadata lists the logical channel order, so flatten the output
            // tensors and select the six channels the eye pipeline consumes.
            var nameToIndex = new Dictionary<string, int>(names.Length);
            for (var i = 0; i < names.Length; i++)
                nameToIndex[names[i]] = i;

            output = EyePipelineNames
                .Select(name => flattened[nameToIndex[name]])
                .ToArray();

            _logger.LogDebug(
                "Mapped {Model} output ({TensorCount} tensors, {ValueCount} values) to the 6-channel eye layout",
                _outputExpressionNames, tensors.Length, flattened.Length);
        }
        else if (tensors.Length == 1)
        {
            output = tensors[0];
        }
        else
        {
            // Multiple outputs without usable metadata. Keep all values so a
            // future runner can map them; the caller logs the size mismatch.
            output = flattened;
            _logger.LogWarning(
                "Model returned {TensorCount} output tensors without a usable blendshape_names mapping",
                tensors.Length);
        }

        OutputSize = output.Length;
        return output;
    }

    private static readonly string[] EyePipelineNames =
    [
        "leftEyePitch",
        "leftEyeYaw",
        "leftEyeLid",
        "rightEyePitch",
        "rightEyeYaw",
        "rightEyeLid"
    ];

    // Dictionary mapping eye output names to their indices
    private static readonly Dictionary<string, int> OutputIndexMap = new()
    {
        { "leftEyePitch", 0 },
        { "leftEyeYaw", 1 },
        { "leftEyeLid", 2 },
        { "leftEyeWiden", 3 },
        { "leftBrow", 4 },
        { "rightEyePitch", 5 },
        { "rightEyeYaw", 6 },
        { "rightEyeLid", 7 },
        { "rightEyeWiden", 8 },
        { "rightBrow", 9 }
    };


    public DenseTensor<float> GetInputTensor()
    {
        return InputTensor;
    }
}
