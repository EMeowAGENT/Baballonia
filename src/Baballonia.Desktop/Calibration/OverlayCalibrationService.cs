using Baballonia.Contracts;
using Baballonia.Helpers;
using Baballonia.Services;
using Microsoft.Extensions.Logging;
using OverlaySDK;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Baballonia.Desktop.Calibration;

public class OverlayTrainerService(
    ILogger<OverlayTrainerService> logger,
    IOverlayProgram overlayProgram,
    ILocalSettingsService localSettingsService,
    EyePipelineManager eyePipelineManager,
    EyeCalibration eyeCalibration,
    DataUploaderService dataUploaderService)
    : IVROverlay
{

    private readonly CancellationTokenSource _tokenSource = new();

    public void Dispose()
    {
        overlayProgram.Dispose();
    }

    public async Task<(bool success, string status)> EyeTrackingCalibrationRequested(
        CalibrationRoutine.Routines routine)
    {
        if (!overlayProgram.CanStart())
        {
            return (false, "Cannot start Overlay");
        }

        try
        {
            overlayProgram.Start();

            await Task.Delay(TimeSpan.FromSeconds(0.25));

            var overlayLogger = new OverlayLogger(logger);

            var sfactory = new SocketFactory();
            var sock = sfactory.CreateServer("127.0.0.1", 2425);
            overlayLogger.Info("Accepted connection");

            var tcp = new EventDrivenTcpClient(sock);
            var client = new EventDrivenJsonClient(tcp);

            var messageDispatcher = new OverlayMessageDispatcher(overlayLogger, client);

            if (!Directory.Exists(Utils.ModelDataDirectory)) Directory.CreateDirectory(Utils.ModelDataDirectory);
            if (!Directory.Exists(Utils.ModelsDirectory)) Directory.CreateDirectory(Utils.ModelsDirectory);

            var steps = routine switch
            {
                CalibrationRoutine.Routines.BasicCalibration => eyeCalibration.BasicAllCalibration(),
                CalibrationRoutine.Routines.BasicCalibrationNoTutorial => eyeCalibration.BasicAllCalibrationQuick(),
                CalibrationRoutine.Routines.GazeOnly => eyeCalibration.GazeCalibration(),
                CalibrationRoutine.Routines.BlinkOnly => eyeCalibration.BlinkCalibration(),
                _ => eyeCalibration.BasicAllCalibration()
            };
            foreach (var calibrationStep in steps)
            {
                await calibrationStep.ExecuteAsync(messageDispatcher, _tokenSource.Token);
            }

            if (eyeCalibration.LastCalibrationTrainedModel)
            {
                var srcPath = Path.Combine(Utils.ModelDataDirectory, "tuned_temporal_eye_tracking_latest.onnx");
                if (!File.Exists(srcPath))
                {
                    overlayProgram.Dispose();
                    return (false, "Trainer did not produce an eye model");
                }

                var destPath = Path.Combine(Utils.ModelsDirectory,
                    $"tuned_temporal_eye_tracking_{DateTime.Now:yyyyMMdd_HHmmss}.onnx");

                File.Move(srcPath, destPath);

                // A full retrain produces a new model; an affine fitted for the old
                // model must not leak into the new one.
                eyePipelineManager.GazeCalibration.Reset();
                localSettingsService.SaveSetting("EyeHome_EyeModel", destPath);
                await eyePipelineManager.LoadInferenceAsync();
            }
            else
            {
                // Fast path: only the affine state changed. No ONNX move/reload.
                eyePipelineManager.LoadGazeCalibration();
            }

            if (localSettingsService.ReadSetting<bool>("AppSettings_ShareEyeData"))
            {
                var userCal = Path.Combine(Utils.ModelDataDirectory, "user_cal.bin");
                await dataUploaderService.UploadDataAsync(userCal);
            }

            return (true, string.Empty);
        }
        catch
        {
            // Validation failures, trainer errors and port conflicts are normal
            // user-facing outcomes now; never leave the overlay process running.
            overlayProgram.Dispose();
            throw;
        }
        finally
        {
            try
            {
                await overlayProgram.WaitForExitAsync();
            }
            catch
            {
                // The process may already be gone after Dispose.
            }
        }
    }
}
