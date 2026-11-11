using Baballonia.Services.Calibration;
using Microsoft.Extensions.Logging;
using OverlaySDK;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Baballonia.Desktop.Calibration;

/// <summary>
/// Fits the cheap per-user affine gaze correction from the samples collected by
/// <see cref="GazeCaptureStep"/>. When the fit is accepted the full CNN retrain is
/// skipped; otherwise the existing trainer step runs as a fallback.
/// </summary>
public sealed class AffineGazeCalibrationStep(
    Func<IReadOnlyList<GazeCalibrationSample>> sampleProvider,
    Func<string?> modelHashProvider,
    GazeCalibrationService calibration,
    Func<OverlayMessageDispatcher, CancellationToken, Task> trainFallback,
    Action<bool> reportTrained,
    ILogger<AffineGazeCalibrationStep> logger) : ICalibrationStep
{
    public string Name => "affine_gaze";

    public async Task ExecuteAsync(OverlayMessageDispatcher dispatcher, CancellationToken ct)
    {
        IReadOnlyList<GazeCalibrationSample> samples;
        try
        {
            samples = sampleProvider();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read gaze calibration samples; falling back to the trainer");
            samples = Array.Empty<GazeCalibrationSample>();
        }

        var modelHash = modelHashProvider();
        GazeCalibrationReport? report = null;
        var accepted = !string.IsNullOrWhiteSpace(modelHash) &&
                       calibration.TryFitAndSave(samples, modelHash, out report) &&
                       report.Success;
        if (accepted && report is not null)
        {
            logger.LogInformation(
                "Affine gaze calibration accepted: samples={Samples}, RMS {Before:F2}deg -> {After:F2}deg, noChange={NoChange}",
                report.SampleCount, report.RmsBeforeDeg, report.RmsAfterDeg, report.NoChangeNeeded);

            reportTrained(false);
            return;
        }

        logger.LogWarning(
            "Affine gaze calibration was rejected ({Reason}); falling back to the full trainer",
            report?.FailureReason ?? "no model hash or too few samples");

        reportTrained(true);
        await trainFallback(dispatcher, ct);
    }
}
