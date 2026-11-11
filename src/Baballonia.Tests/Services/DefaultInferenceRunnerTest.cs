using System;
using System.IO;
using System.Linq;
using Baballonia.Services;
using Baballonia.Services.Inference;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Baballonia.Tests.Services;

[TestClass]
[TestSubject(typeof(DefaultInferenceRunner))]
public class DefaultInferenceRunnerTest
{
    private DefaultInferenceRunner _defaultInference;

    [TestInitialize]
    public void Initialize()
    {
        var loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.AddConsole(); // Or AddDebug()
            builder.SetMinimumLevel(LogLevel.Debug);
        });

        try
        {
            _defaultInference = new DefaultInferenceRunner(loggerFactory);
            _defaultInference.Setup("faceModel.onnx", false);
        }
        catch (Exception ex)
        {
            Assert.Fail("Expected no exception, but got: " + ex);
        }
    }

    [TestMethod]
    public void TestUseGpuNotThrows()
    {
        try
        {
            _defaultInference.Setup("faceModel.onnx", true);
        }
        catch (Exception ex)
        {
            Assert.Fail("Expected no exception, but got: " + ex);
        }
    }

    [TestMethod]
    public void TestSinglePass()
    {
        var image = new Mat(_defaultInference.InputSize.Height, _defaultInference.InputSize.Width,
            MatType.CV_32F, new Scalar(0.5f));
        var conv = new MatToFloatTensorConverter();
        conv.Convert(image, _defaultInference.InputTensor);
        var result = _defaultInference.Run();
        Assert.IsNotNull(result);
    }

    [TestMethod]
    public void TestMultiPass()
    {
        for (var i = 0; i < 10; i++)
        {
            var image = new Mat(224, 224, MatType.CV_32F, new Scalar(0.5f));
            var conv = new MatToFloatTensorConverter();
            conv.Convert(image, _defaultInference.InputTensor);
            var result = _defaultInference.Run();
            Assert.IsNotNull(result);
        }
    }

    [TestMethod]
    public void TestReportsExecutionProviders()
    {
        var version = OrtEnv.Instance().GetVersionString();
        var available = OrtEnv.Instance().GetAvailableProviders();
        Console.WriteLine($"ONNX Runtime {version}; compiled execution providers: {string.Join(", ", available)}");
        Console.WriteLine($"Active execution provider for faceModel.onnx: {_defaultInference.ActiveProvider}");

        Assert.IsTrue(available.Length > 0, "The native onnxruntime should expose at least the CPU provider.");
        Assert.IsFalse(string.IsNullOrEmpty(_defaultInference.ActiveProvider));
    }

    /// <summary>
    /// Diagnostic-only check: exercises the CUDA EP when a GPU is actually present.
    /// Skipped on machines without an NVIDIA device or a CUDA-enabled onnxruntime.
    /// </summary>
    [TestMethod]
    public void TestCudaProviderWhenGpuPresent()
    {
        var available = OrtEnv.Instance().GetAvailableProviders();
        if (!available.Contains("CUDAExecutionProvider", StringComparer.Ordinal))
            Assert.Inconclusive("Native onnxruntime was built without the CUDA execution provider.");
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("CUDA EP assertion is only meaningful on the Linux build.");
        if (!new[] { "/dev/nvidia0", "/dev/nvidiactl" }.Any(File.Exists))
            Assert.Inconclusive("No NVIDIA device nodes in /dev; skipping the CUDA execution provider test.");

        _defaultInference.Setup("faceModel.onnx", true);
        Console.WriteLine($"Active execution provider for faceModel.onnx: {_defaultInference.ActiveProvider}");
        Assert.AreEqual("CUDAExecutionProvider", _defaultInference.ActiveProvider);
    }
}
