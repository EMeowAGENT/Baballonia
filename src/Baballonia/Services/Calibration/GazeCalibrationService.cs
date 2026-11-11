using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Baballonia.Contracts;
using Microsoft.Extensions.Logging;

namespace Baballonia.Services.Calibration;

/// <summary>
/// A single raw eye-model output paired with the gaze label that produced it.
/// <para>
/// <see cref="ModelExpressions"/> must be the post-eyelid-enhancement, pre-affine,
/// pre-OneEuro six-channel eye model output (index 2/5 are lid closedness, 1 = closed).
/// </para>
/// <para>
/// <see cref="Labels"/> are <c>[leftPitchDeg, leftYawDeg, rightPitchDeg, rightYawDeg]</c>
/// in the same sign convention as <c>CaptureFrameHeader</c> (the values the trainer
/// consumes for gaze). <see cref="TimestampMs"/> is a monotonic capture timestamp.
/// </para>
/// </summary>
public record GazeCalibrationSample(float[] ModelExpressions, float[] Labels, ulong TimestampMs);

/// <summary>
/// Persisted affine gaze calibration. Matrices are row-major 2x3:
/// <c>[a, b, c, d, e, f]</c> maps normalized model output <c>(x, y)</c> to
/// normalized label space via <c>(a*x + b*y + c, d*x + e*y + f)</c>.
/// </summary>
public sealed class GazeCalibrationState
{
    public float[] LeftMatrix { get; set; } = new float[6];
    public float[] RightMatrix { get; set; } = new float[6];
    public string ModelHash { get; set; } = string.Empty;
    public int SampleCount { get; set; }
    public int HoldoutSampleCount { get; set; }
    public double RmsBeforeDeg { get; set; }
    public double RmsAfterDeg { get; set; }
    public ulong TimestampMs { get; set; }
}

/// <summary>
/// Result of the last <see cref="GazeCalibrationService.TryFitAndSave"/> attempt.
/// Safe to surface to UI/logs even when the fit was rejected.
/// </summary>
public sealed record GazeCalibrationReport
{
    public bool Success { get; init; }
    /// <summary>
    /// True when the existing calibration (or identity, when there is none) is
    /// already within tolerance and no new correction was saved. Callers should
    /// treat this as success and skip the full retrain.
    /// </summary>
    public bool NoChangeNeeded { get; init; }
    public string? FailureReason { get; init; }
    public string ModelHash { get; init; } = string.Empty;
    public int SampleCount { get; init; }
    public int UsedSampleCount { get; init; }
    public int HoldoutSampleCount { get; init; }
    public double PitchSpanDeg { get; init; }
    public double YawSpanDeg { get; init; }
    public double RmsBeforeDeg { get; init; }
    public double RmsAfterDeg { get; init; }
    public ulong TimestampMs { get; init; }

    public double ImprovementDeg => RmsBeforeDeg - RmsAfterDeg;
}

/// <summary>
/// Fits, persists and applies a per-eye 2x3 affine correction for eye gaze.
/// <para>
/// The fit runs in normalized model-output space (0..1). Labels are converted with
/// <c>(deg + 45) / 90</c>. Model channels <c>[0, 1]</c> are paired with the
/// left-eye labels and channels <c>[3, 4]</c> with the right-eye labels, matching
/// <c>trainer/main.py</c> <c>select_gaze</c> (left &lt;- header 5/6, right &lt;- 7/8).
/// </para>
/// <para>
/// The hot path (<see cref="Apply"/>) reads an immutable snapshot and performs no
/// allocations.
/// </para>
/// </summary>
public sealed class GazeCalibrationService
{
    public const string SettingsKey = "GazeCalibrationState";

    private const int MinSamplesPerEye = 200;
    private const int MinHoldoutSamples = 15;
    private const double HoldoutFraction = 0.15;
    private const double MinSpanDeg = 15.0;
    private const double MinAxisSpanDeg = 5.0;
    private const float ClosednessThreshold = 0.5f;
    private const double MinRelativeImprovement = 0.02;
    private const double MinAbsoluteImprovementDeg = 0.05;
    private const double AcceptableRmsDeg = 5.0;
    private const double MinDeterminant = 1e-3;
    private const double MaxDeterminant = 100.0;
    private const double MaxSlopeMagnitude = 20.0;
    private const double RidgeScale = 1e-3;
    private const int ReweightIterations = 2;

    private readonly ILocalSettingsService _localSettings;
    private readonly ILogger<GazeCalibrationService>? _logger;

    private volatile Snapshot? _snapshot;
    private GazeCalibrationReport? _lastReport;

    public GazeCalibrationService(ILocalSettingsService localSettings,
        ILogger<GazeCalibrationService>? logger = null)
    {
        _localSettings = localSettings;
        _logger = logger;
    }

    public bool HasActiveCalibration => _snapshot != null;

    public string? ActiveModelHash => _snapshot?.ModelHash;

    public GazeCalibrationReport? LastReport => Volatile.Read(ref _lastReport);

    /// <summary>
    /// Loads the persisted state for <paramref name="modelHash"/>. A state saved for
    /// a different model is ignored (the active correction is cleared, the persisted
    /// state is left untouched so switching back restores it).
    /// </summary>
    /// <returns><c>true</c> when a correction is active after the call.</returns>
    public bool Load(string? modelHash)
    {
        try
        {
            var state = _localSettings.ReadSetting<GazeCalibrationState?>(SettingsKey);
            if (state is null || !IsSaneMatrix(state.LeftMatrix) || !IsSaneMatrix(state.RightMatrix))
            {
                _snapshot = null;
                return false;
            }

            if (string.IsNullOrWhiteSpace(modelHash) ||
                !string.Equals(state.ModelHash, modelHash, StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(state.ModelHash))
                {
                    _logger?.LogInformation(
                        "Ignoring gaze calibration for model {ModelHash} (state belongs to {StateHash})",
                        modelHash, state.ModelHash);
                }

                _snapshot = null;
                return false;
            }

            _snapshot = new Snapshot(state);
            Volatile.Write(ref _lastReport, new GazeCalibrationReport
            {
                Success = true,
                ModelHash = state.ModelHash,
                SampleCount = state.SampleCount,
                HoldoutSampleCount = state.HoldoutSampleCount,
                RmsBeforeDeg = state.RmsBeforeDeg,
                RmsAfterDeg = state.RmsAfterDeg,
                TimestampMs = state.TimestampMs
            });
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to load gaze calibration state");
            _snapshot = null;
            return false;
        }
    }

    /// <summary>
    /// Removes the active correction and deletes the persisted state. Use after a
    /// full eye-model retrain or when the user asks to reset gaze calibration.
    /// </summary>
    public void Reset()
    {
        _snapshot = null;
        Volatile.Write(ref _lastReport, null);
        try
        {
            _localSettings.SaveSetting<GazeCalibrationState?>(SettingsKey, null);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to clear gaze calibration state");
        }
    }

    /// <summary>Alias for <see cref="Reset"/>.</summary>
    public void Invalidate() => Reset();

    /// <summary>
    /// Applies the active affine correction in place to model channels
    /// <c>[0, 1]</c> and <c>[3, 4]</c>, clamping to 0..1. No-op when no
    /// calibration is active. Allocation-free.
    /// </summary>
    public void Apply(ref float[] expressions)
    {
        var snapshot = _snapshot;
        if (snapshot is null)
            return;

        var values = expressions;
        if (values is null || values.Length < 6)
            return;

        ApplyEye(snapshot.Left, values, 0, 1);
        ApplyEye(snapshot.Right, values, 3, 4);
    }

    /// <summary>
    /// Fits both eyes from <paramref name="samples"/>, validates the result on a
    /// time-based holdout and persists it on success.
    /// </summary>
    public bool TryFitAndSave(IReadOnlyList<GazeCalibrationSample>? samples, string modelHash,
        out GazeCalibrationReport report)
    {
        if (string.IsNullOrWhiteSpace(modelHash))
        {
            report = Failure("missing model hash");
            return false;
        }

        if (samples is null || samples.Count == 0)
        {
            report = Failure("no samples", modelHash);
            return false;
        }

        // Time-based holdout: train on the first 85%, validate on the last 15%.
        var ordered = samples.OrderBy(s => s.TimestampMs).ToArray();
        var holdoutStart = (int)Math.Floor(ordered.Length * (1.0 - HoldoutFraction));
        var holdoutCount = ordered.Length - holdoutStart;
        if (holdoutCount < MinHoldoutSamples)
        {
            report = Failure(
                $"not enough holdout samples ({holdoutCount} < {MinHoldoutSamples})",
                modelHash, ordered.Length);
            return false;
        }

        var leftTrain = new List<FitPoint>(ordered.Length);
        var leftHoldout = new List<FitPoint>(holdoutCount);
        var rightTrain = new List<FitPoint>(ordered.Length);
        var rightHoldout = new List<FitPoint>(holdoutCount);

        for (var i = 0; i < ordered.Length; i++)
        {
            var sample = ordered[i];
            if (sample?.ModelExpressions is not { Length: >= 6 } model ||
                sample.Labels is not { Length: >= 4 } labels)
                continue;

            var isHoldout = i >= holdoutStart;

            // Left pair: model channels [0, 1], lid closedness at [2].
            if (model[2] <= ClosednessThreshold &&
                TryCreatePoint(model[0], model[1], labels[0], labels[1], out var leftPoint))
            {
                (isHoldout ? leftHoldout : leftTrain).Add(leftPoint);
            }

            // Right pair: model channels [3, 4], lid closedness at [5].
            if (model[5] <= ClosednessThreshold &&
                TryCreatePoint(model[3], model[4], labels[2], labels[3], out var rightPoint))
            {
                (isHoldout ? rightHoldout : rightTrain).Add(rightPoint);
            }
        }

        var leftUsable = leftTrain.Count + leftHoldout.Count;
        var rightUsable = rightTrain.Count + rightHoldout.Count;
        if (leftTrain.Count < MinSamplesPerEye || rightTrain.Count < MinSamplesPerEye)
        {
            report = Failure(
                $"not enough open-eye samples (left={leftUsable}, right={rightUsable}, need {MinSamplesPerEye} per eye)",
                modelHash, ordered.Length, leftUsable, rightUsable);
            return false;
        }

        if (leftHoldout.Count < MinHoldoutSamples || rightHoldout.Count < MinHoldoutSamples)
        {
            report = Failure(
                $"not enough open-eye holdout samples (left={leftHoldout.Count}, right={rightHoldout.Count}, need {MinHoldoutSamples})",
                modelHash, ordered.Length, leftUsable, rightUsable);
            return false;
        }

        if (!HasSufficientSpan(leftTrain, out var leftPitchSpan, out var leftYawSpan))
        {
            report = Failure(
                $"left eye span too small (pitch={leftPitchSpan:F1}deg, yaw={leftYawSpan:F1}deg)",
                modelHash, ordered.Length, leftUsable, rightUsable);
            return false;
        }

        if (!HasSufficientSpan(rightTrain, out var rightPitchSpan, out var rightYawSpan))
        {
            report = Failure(
                $"right eye span too small (pitch={rightPitchSpan:F1}deg, yaw={rightYawSpan:F1}deg)",
                modelHash, ordered.Length, leftUsable, rightUsable);
            return false;
        }

        var leftMatrix = FitAffine(leftTrain);
        var rightMatrix = FitAffine(rightTrain);
        if (leftMatrix is null || rightMatrix is null)
        {
            report = Failure("affine fit was singular", modelHash, ordered.Length, leftUsable, rightUsable);
            return false;
        }

        if (!IsSaneMatrix(leftMatrix) || !IsSaneMatrix(rightMatrix))
        {
            report = Failure("affine fit produced an implausible matrix", modelHash, ordered.Length,
                leftUsable, rightUsable);
            return false;
        }

        // Measure the error of the calibration that is currently active (identity
        // if none) rather than always comparing against identity. If it is already
        // good enough, keep it and report success so the caller skips a full retrain.
        var active = _snapshot is null
            ? ((float[] Left, float[] Right)?)null
            : (_snapshot.Left, _snapshot.Right);
        var rmsBefore = ComputeRms(leftHoldout, rightHoldout, active);
        var rmsAfter = ComputeRms(leftHoldout, rightHoldout, (leftMatrix, rightMatrix));
        if (!double.IsFinite(rmsBefore) || !double.IsFinite(rmsAfter))
        {
            report = Failure("holdout RMS was not finite", modelHash, ordered.Length, leftUsable, rightUsable);
            return false;
        }

        var improvement = rmsBefore - rmsAfter;
        var minImprovement = Math.Max(MinAbsoluteImprovementDeg, rmsBefore * MinRelativeImprovement);

        if (improvement < minImprovement)
        {
            // If the active calibration is already good enough, keep it and
            // report success so the caller can skip a full retrain. Otherwise
            // the fit is not worth saving and the caller should fall back.
            if (rmsBefore <= AcceptableRmsDeg)
            {
                report = new GazeCalibrationReport
                {
                    Success = true,
                    NoChangeNeeded = true,
                    ModelHash = modelHash,
                    SampleCount = ordered.Length,
                    UsedSampleCount = leftUsable + rightUsable,
                    HoldoutSampleCount = holdoutCount,
                    PitchSpanDeg = Math.Min(leftPitchSpan, rightPitchSpan),
                    YawSpanDeg = Math.Min(leftYawSpan, rightYawSpan),
                    RmsBeforeDeg = rmsBefore,
                    RmsAfterDeg = rmsBefore,
                    TimestampMs = ordered[^1].TimestampMs
                };
                Volatile.Write(ref _lastReport, report);
                _logger?.LogInformation(
                    "Gaze calibration not changed: model {ModelHash} holdout RMS is already {Rms:F2}deg (fit would be {Fit:F2}deg)",
                    modelHash, rmsBefore, rmsAfter);
                return true;
            }

            report = Failure(
                $"fit improvement was negligible (before={rmsBefore:F2}deg, after={rmsAfter:F2}deg)",
                modelHash, ordered.Length, leftUsable, rightUsable,
                leftPitchSpan, leftYawSpan, rmsBefore, rmsAfter);
            return false;
        }

        var timestamp = ordered[^1].TimestampMs;
        var state = new GazeCalibrationState
        {
            LeftMatrix = leftMatrix,
            RightMatrix = rightMatrix,
            ModelHash = modelHash,
            SampleCount = ordered.Length,
            HoldoutSampleCount = holdoutCount,
            RmsBeforeDeg = rmsBefore,
            RmsAfterDeg = rmsAfter,
            TimestampMs = timestamp
        };

        try
        {
            _localSettings.SaveSetting(SettingsKey, state);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to save gaze calibration state");
            report = Failure($"could not persist state: {ex.Message}", modelHash, ordered.Length,
                leftUsable, rightUsable, leftPitchSpan, leftYawSpan, rmsBefore, rmsAfter);
            return false;
        }

        _snapshot = new Snapshot(state);

        report = new GazeCalibrationReport
        {
            Success = true,
            ModelHash = modelHash,
            SampleCount = ordered.Length,
            UsedSampleCount = leftUsable + rightUsable,
            HoldoutSampleCount = holdoutCount,
            PitchSpanDeg = Math.Min(leftPitchSpan, rightPitchSpan),
            YawSpanDeg = Math.Min(leftYawSpan, rightYawSpan),
            RmsBeforeDeg = rmsBefore,
            RmsAfterDeg = rmsAfter,
            TimestampMs = timestamp
        };
        Volatile.Write(ref _lastReport, report);

        _logger?.LogInformation(
            "Gaze calibration saved for model {ModelHash}: samples={Samples}, holdout={Holdout}, RMS {Before:F2}deg -> {After:F2}deg",
            modelHash, ordered.Length, holdoutCount, rmsBefore, rmsAfter);
        return true;
    }

    private static bool TryCreatePoint(float modelX, float modelY, float pitchDeg, float yawDeg,
        out FitPoint point)
    {
        point = default;
        if (!float.IsFinite(modelX) || !float.IsFinite(modelY) ||
            !float.IsFinite(pitchDeg) || !float.IsFinite(yawDeg))
            return false;

        var labelPitch = (pitchDeg + 45.0) / 90.0;
        var labelYaw = (yawDeg + 45.0) / 90.0;
        if (labelPitch < 0.0 || labelPitch > 1.0 || labelYaw < 0.0 || labelYaw > 1.0)
            return false;

        point = new FitPoint(modelX, modelY, labelPitch, labelYaw);
        return true;
    }

    private static bool HasSufficientSpan(List<FitPoint> points, out double pitchSpanDeg,
        out double yawSpanDeg)
    {
        pitchSpanDeg = 0.0;
        yawSpanDeg = 0.0;
        if (points.Count == 0)
            return false;

        double minPitch = double.MaxValue, maxPitch = double.MinValue;
        double minYaw = double.MaxValue, maxYaw = double.MinValue;
        double minModelX = double.MaxValue, maxModelX = double.MinValue;
        double minModelY = double.MaxValue, maxModelY = double.MinValue;

        foreach (var point in points)
        {
            minPitch = Math.Min(minPitch, point.LabelX);
            maxPitch = Math.Max(maxPitch, point.LabelX);
            minYaw = Math.Min(minYaw, point.LabelY);
            maxYaw = Math.Max(maxYaw, point.LabelY);
            minModelX = Math.Min(minModelX, point.ModelX);
            maxModelX = Math.Max(maxModelX, point.ModelX);
            minModelY = Math.Min(minModelY, point.ModelY);
            maxModelY = Math.Max(maxModelY, point.ModelY);
        }

        pitchSpanDeg = (maxPitch - minPitch) * 90.0;
        yawSpanDeg = (maxYaw - minYaw) * 90.0;

        var maxSpan = Math.Max(pitchSpanDeg, yawSpanDeg);
        var minSpan = Math.Min(pitchSpanDeg, yawSpanDeg);
        return maxSpan >= MinSpanDeg &&
               minSpan >= MinAxisSpanDeg &&
               maxModelX - minModelX > 1e-3 &&
               maxModelY - minModelY > 1e-3;
    }

    private static float[]? FitAffine(List<FitPoint> points)
    {
        if (points.Count == 0)
            return null;

        var weights = new double[points.Count];
        Array.Fill(weights, 1.0);

        float[]? matrix = null;
        for (var iteration = 0; iteration <= ReweightIterations; iteration++)
        {
            matrix = SolveWeighted(points, weights);
            if (matrix is null)
                return null;

            if (iteration < ReweightIterations)
                UpdateRobustWeights(points, matrix, weights);
        }

        return matrix;
    }

    private static float[]? SolveWeighted(List<FitPoint> points, double[] weights)
    {
        var ata = new double[3, 3];
        var atb = new double[3, 2];
        double totalWeight = 0.0;

        for (var i = 0; i < points.Count; i++)
        {
            var weight = weights[i];
            if (weight <= 0.0)
                continue;

            var point = points[i];
            var row = new[] { point.ModelX, point.ModelY, 1.0 };
            totalWeight += weight;

            for (var r = 0; r < 3; r++)
            {
                for (var c = 0; c < 3; c++)
                    ata[r, c] += weight * row[r] * row[c];

                atb[r, 0] += weight * row[r] * point.LabelX;
                atb[r, 1] += weight * row[r] * point.LabelY;
            }
        }

        if (totalWeight <= 0.0)
            return null;

        // Ridge on the slope terms only; the intercept stays unpenalized.
        var ridge = RidgeScale * totalWeight;
        ata[0, 0] += ridge;
        ata[1, 1] += ridge;

        var pitch = Solve3x3(ata, atb[0, 0], atb[1, 0], atb[2, 0]);
        var yaw = Solve3x3(ata, atb[0, 1], atb[1, 1], atb[2, 1]);
        if (pitch is null || yaw is null)
            return null;

        return
        [
            (float)pitch[0], (float)pitch[1], (float)pitch[2],
            (float)yaw[0], (float)yaw[1], (float)yaw[2]
        ];
    }

    private static void UpdateRobustWeights(List<FitPoint> points, float[] matrix, double[] weights)
    {
        var residuals = new double[points.Count];
        for (var i = 0; i < points.Count; i++)
        {
            var point = points[i];
            var predictedX = matrix[0] * point.ModelX + matrix[1] * point.ModelY + matrix[2];
            var predictedY = matrix[3] * point.ModelX + matrix[4] * point.ModelY + matrix[5];
            var errorX = predictedX - point.LabelX;
            var errorY = predictedY - point.LabelY;
            residuals[i] = Math.Sqrt((errorX * errorX + errorY * errorY) * 0.5);
        }

        var sorted = (double[])residuals.Clone();
        Array.Sort(sorted);
        var median = sorted[sorted.Length / 2];
        var scale = Math.Max(median * 1.4826, 0.01);

        for (var i = 0; i < points.Count; i++)
        {
            var z = residuals[i] / scale;
            weights[i] = Math.Max(1.0 / (1.0 + z * z), 0.02);
        }
    }

    private static double[]? Solve3x3(double[,] matrix, double b0, double b1, double b2)
    {
        var a = new double[3, 4];
        for (var r = 0; r < 3; r++)
        {
            for (var c = 0; c < 3; c++)
                a[r, c] = matrix[r, c];
        }

        a[0, 3] = b0;
        a[1, 3] = b1;
        a[2, 3] = b2;

        for (var column = 0; column < 3; column++)
        {
            var pivot = column;
            for (var row = column + 1; row < 3; row++)
            {
                if (Math.Abs(a[row, column]) > Math.Abs(a[pivot, column]))
                    pivot = row;
            }

            if (Math.Abs(a[pivot, column]) < 1e-12)
                return null;

            if (pivot != column)
            {
                for (var c = column; c < 4; c++)
                    (a[column, c], a[pivot, c]) = (a[pivot, c], a[column, c]);
            }

            var divisor = a[column, column];
            for (var c = column; c < 4; c++)
                a[column, c] /= divisor;

            for (var row = 0; row < 3; row++)
            {
                if (row == column)
                    continue;

                var factor = a[row, column];
                if (factor == 0.0)
                    continue;

                for (var c = column; c < 4; c++)
                    a[row, c] -= factor * a[column, c];
            }
        }

        return [a[0, 3], a[1, 3], a[2, 3]];
    }

    private static double ComputeRms(List<FitPoint> left, List<FitPoint> right,
        (float[] Left, float[] Right)? matrices)
    {
        double sumSquares = 0.0;
        var count = 0;

        Accumulate(left, matrices?.Left, ref sumSquares, ref count);
        Accumulate(right, matrices?.Right, ref sumSquares, ref count);

        return count == 0 ? double.NaN : Math.Sqrt(sumSquares / count);
    }

    private static void Accumulate(List<FitPoint> points, float[]? matrix, ref double sumSquares,
        ref int count)
    {
        foreach (var point in points)
        {
            double predictedX, predictedY;
            if (matrix is null)
            {
                predictedX = point.ModelX;
                predictedY = point.ModelY;
            }
            else
            {
                predictedX = matrix[0] * point.ModelX + matrix[1] * point.ModelY + matrix[2];
                predictedY = matrix[3] * point.ModelX + matrix[4] * point.ModelY + matrix[5];
            }

            var errorPitchDeg = (predictedX - point.LabelX) * 90.0;
            var errorYawDeg = (predictedY - point.LabelY) * 90.0;
            sumSquares += errorPitchDeg * errorPitchDeg + errorYawDeg * errorYawDeg;
            count += 2;
        }
    }

    private static void ApplyEye(float[] matrix, float[] values, int xIndex, int yIndex)
    {
        var x = values[xIndex];
        var y = values[yIndex];
        if (!float.IsFinite(x) || !float.IsFinite(y))
            return;

        var correctedX = matrix[0] * x + matrix[1] * y + matrix[2];
        var correctedY = matrix[3] * x + matrix[4] * y + matrix[5];
        values[xIndex] = Math.Clamp(correctedX, 0.0f, 1.0f);
        values[yIndex] = Math.Clamp(correctedY, 0.0f, 1.0f);
    }

    private static bool IsSaneMatrix(float[]? matrix)
    {
        if (matrix is null || matrix.Length != 6)
            return false;

        foreach (var value in matrix)
        {
            if (!float.IsFinite(value))
                return false;
        }

        var determinant = (double)matrix[0] * matrix[4] - (double)matrix[1] * matrix[3];
        var determinantMagnitude = Math.Abs(determinant);
        if (determinantMagnitude < MinDeterminant || determinantMagnitude > MaxDeterminant)
            return false;

        var maxSlope = Math.Max(
            Math.Max(Math.Abs(matrix[0]), Math.Abs(matrix[1])),
            Math.Max(Math.Abs(matrix[3]), Math.Abs(matrix[4])));
        return maxSlope <= MaxSlopeMagnitude;
    }

    private static GazeCalibrationReport Failure(string reason, string modelHash = "",
        int sampleCount = 0, int usedSampleCount = 0, int holdoutSampleCount = 0,
        double pitchSpanDeg = 0.0, double yawSpanDeg = 0.0,
        double rmsBeforeDeg = 0.0, double rmsAfterDeg = 0.0)
    {
        return new GazeCalibrationReport
        {
            Success = false,
            FailureReason = reason,
            ModelHash = modelHash,
            SampleCount = sampleCount,
            UsedSampleCount = usedSampleCount,
            HoldoutSampleCount = holdoutSampleCount,
            PitchSpanDeg = pitchSpanDeg,
            YawSpanDeg = yawSpanDeg,
            RmsBeforeDeg = rmsBeforeDeg,
            RmsAfterDeg = rmsAfterDeg
        };
    }

    private readonly record struct FitPoint(double ModelX, double ModelY, double LabelX, double LabelY);

    /// <summary>Immutable runtime view of a persisted calibration.</summary>
    private sealed class Snapshot
    {
        public readonly float[] Left;
        public readonly float[] Right;
        public readonly string ModelHash;

        public Snapshot(GazeCalibrationState state)
        {
            Left = (float[])state.LeftMatrix.Clone();
            Right = (float[])state.RightMatrix.Clone();
            ModelHash = state.ModelHash;
        }
    }
}
