using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Baballonia.Desktop.Calibration;
using Baballonia.Services.Calibration;
using Baballonia.Tests.Calibration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OverlaySDK;

namespace Baballonia.Tests.Calibration;

[TestClass]
public class AffineGazeCalibrationStepTest
{
    [TestMethod]
    public void AcceptsFitAndSkipsTrainer()
    {
        var settings = new InMemorySettingsService();
        var calibration = new GazeCalibrationService(settings);
        var trained = false;
        var fallbackRan = false;

        var step = new AffineGazeCalibrationStep(
            () => GazeCalibrationServiceTest.CreateSamples(300),
            () => GazeCalibrationServiceTest.ModelHash,
            calibration,
            (_, _) =>
            {
                fallbackRan = true;
                return Task.CompletedTask;
            },
            value => trained = value,
            NullLogger<AffineGazeCalibrationStep>.Instance);

        step.ExecuteAsync(null!, CancellationToken.None).GetAwaiter().GetResult();

        Assert.IsFalse(fallbackRan, "the trainer must not run when the affine fit succeeds");
        Assert.IsFalse(trained, "the model was not retrained");
        Assert.IsTrue(calibration.HasActiveCalibration);
    }

    [TestMethod]
    public void FallsBackToTrainerWhenFitIsRejected()
    {
        var settings = new InMemorySettingsService();
        var calibration = new GazeCalibrationService(settings);
        var trained = false;
        var fallbackRan = false;

        var step = new AffineGazeCalibrationStep(
            () => GazeCalibrationServiceTest.CreateSamples(100), // too few
            () => GazeCalibrationServiceTest.ModelHash,
            calibration,
            (_, _) =>
            {
                fallbackRan = true;
                return Task.CompletedTask;
            },
            value => trained = value,
            NullLogger<AffineGazeCalibrationStep>.Instance);

        step.ExecuteAsync(null!, CancellationToken.None).GetAwaiter().GetResult();

        Assert.IsTrue(fallbackRan, "the trainer must run when the affine fit is rejected");
        Assert.IsTrue(trained, "the model-retrain path must be reported");
        Assert.IsFalse(calibration.HasActiveCalibration);
    }
}
