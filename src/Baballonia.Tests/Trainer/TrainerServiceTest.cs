using System.IO;
using Baballonia.Desktop.Calibration;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Baballonia.Tests.Trainer;

[TestClass]
[TestSubject(typeof(TrainerService))]
public class TrainerServiceTest
{
    [TestMethod]
    public void RunTraining_MissingCaptureFile_Throws()
    {
        var factory = LoggerFactory.Create(builder => builder.AddConsole().AddDebug());
        var log = factory.CreateLogger<TrainerService>();
        using var service = new TrainerService(log);

        Assert.ThrowsExactly<FileNotFoundException>(
            () => service.RunTraining("test.bin", "model.onnx"));
    }
}
