using System;
using System.Collections.Generic;
using Baballonia.Contracts;
using Baballonia.Services.Calibration;
using JetBrains.Annotations;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Baballonia.Tests.Calibration;

[TestClass]
[TestSubject(typeof(GazeCalibrationService))]
public class GazeCalibrationServiceTest
{
    internal const string ModelHash = "MODEL-HASH-A";

    internal static readonly float[] LeftAffine = [0.8f, 0.1f, 0.12f, -0.05f, 0.9f, 0.08f];
    internal static readonly float[] RightAffine = [1.1f, -0.08f, -0.03f, 0.06f, 0.85f, 0.07f];

    [TestMethod]
    public void TryFitAndSave_RecoversAffineFromSyntheticData()
    {
        var settings = new InMemorySettingsService();
        var service = new GazeCalibrationService(settings);
        var samples = CreateSamples(Count, noiseDeg: 0.4);

        var saved = service.TryFitAndSave(samples, ModelHash, out var report);

        Assert.IsTrue(saved, report.FailureReason);
        Assert.IsTrue(report.Success);
        Assert.IsTrue(report.RmsAfterDeg < report.RmsBeforeDeg,
            $"after={report.RmsAfterDeg:F3} before={report.RmsBeforeDeg:F3}");
        Assert.IsTrue(report.RmsAfterDeg < 2.0,
            $"holdout RMS after fit was {report.RmsAfterDeg:F3} deg");
        Assert.IsTrue(service.HasActiveCalibration);
        Assert.AreEqual(ModelHash, service.ActiveModelHash);
        Assert.IsNotNull(service.LastReport);

        var random = new Random(7);
        for (var i = 0; i < 100; i++)
        {
            var lx = (float)(0.15 + random.NextDouble() * 0.7);
            var ly = (float)(0.15 + random.NextDouble() * 0.7);
            var rx = (float)(0.15 + random.NextDouble() * 0.7);
            var ry = (float)(0.15 + random.NextDouble() * 0.7);

            var expressions = new[] { lx, ly, 0.05f, rx, ry, 0.05f };
            service.Apply(ref expressions);

            Assert.AreEqual(Apply(LeftAffine, lx, ly), expressions[0], 0.025f, "left pitch");
            Assert.AreEqual(Apply(LeftAffine, lx, ly, row: 1), expressions[1], 0.025f, "left yaw");
            Assert.AreEqual(0.05f, expressions[2], "left lid must be untouched");
            Assert.AreEqual(Apply(RightAffine, rx, ry), expressions[3], 0.025f, "right pitch");
            Assert.AreEqual(Apply(RightAffine, rx, ry, row: 1), expressions[4], 0.025f, "right yaw");
            Assert.AreEqual(0.05f, expressions[5], "right lid must be untouched");
        }
    }

    [TestMethod]
    public void TryFitAndSave_AcceptsAlreadyGoodModelWithoutSaving()
    {
        // The raw model already matches the labels, so there is nothing to
        // correct. This must be a success (skip the full retrain), but no
        // unnecessary identity calibration should be persisted.
        var random = new Random(11);
        var samples = new List<GazeCalibrationSample>();
        for (var i = 0; i < Count; i++)
        {
            var lx = 0.15f + (float)random.NextDouble() * 0.7f;
            var ly = 0.15f + (float)random.NextDouble() * 0.7f;
            var rx = 0.15f + (float)random.NextDouble() * 0.7f;
            var ry = 0.15f + (float)random.NextDouble() * 0.7f;
            samples.Add(new GazeCalibrationSample(
                new[] { lx, ly, 0.05f, rx, ry, 0.05f },
                new[] { ToDegrees(lx), ToDegrees(ly), ToDegrees(rx), ToDegrees(ry) },
                (ulong)(i * 16)));
        }

        var service = new GazeCalibrationService(new InMemorySettingsService());
        var saved = service.TryFitAndSave(samples, ModelHash, out var report);

        Assert.IsTrue(saved, report.FailureReason);
        Assert.IsTrue(report.Success);
        Assert.IsTrue(report.NoChangeNeeded);
        Assert.IsFalse(service.HasActiveCalibration);
        Assert.IsTrue(report.RmsBeforeDeg <= 3.0, $"before={report.RmsBeforeDeg:F2}");
    }

    [TestMethod]
    public void TryFitAndSave_RejectsTooFewSamples()
    {
        var samples = CreateSamples(100);
        var service = new GazeCalibrationService(new InMemorySettingsService());

        var saved = service.TryFitAndSave(samples, ModelHash, out var report);

        Assert.IsFalse(saved);
        Assert.IsFalse(report.Success);
        Assert.IsNotNull(report.FailureReason);
        Assert.IsFalse(service.HasActiveCalibration);
    }

    [TestMethod]
    public void TryFitAndSave_RejectsSamplesWithoutAngularSpan()
    {
        // Plenty of samples, model varies, but every label is the same: the
        // affine is not identifiable and must be rejected.
        var random = new Random(3);
        var samples = new List<GazeCalibrationSample>();
        for (var i = 0; i < Count; i++)
        {
            samples.Add(new GazeCalibrationSample(
                new[]
                {
                    (float)(0.1 + random.NextDouble() * 0.8), (float)(0.1 + random.NextDouble() * 0.8),
                    0.05f,
                    (float)(0.1 + random.NextDouble() * 0.8), (float)(0.1 + random.NextDouble() * 0.8),
                    0.05f
                },
                new[] { 0f, 0f, 0f, 0f },
                (ulong)(i * 16)));
        }

        var service = new GazeCalibrationService(new InMemorySettingsService());
        var saved = service.TryFitAndSave(samples, ModelHash, out var report);

        Assert.IsFalse(saved);
        Assert.IsFalse(report.Success);
        StringAssert.Contains(report.FailureReason, "span");
        Assert.IsFalse(service.HasActiveCalibration);
    }

    [TestMethod]
    public void TryFitAndSave_RejectsClosedEyes()
    {
        // All samples have their lids fully closed; even with a wide span there
        // must be no usable calibration data.
        var samples = CreateSamples(Count);
        foreach (var sample in samples)
        {
            sample.ModelExpressions[2] = 1.0f;
            sample.ModelExpressions[5] = 1.0f;
        }

        var service = new GazeCalibrationService(new InMemorySettingsService());
        var saved = service.TryFitAndSave(samples, ModelHash, out var report);

        Assert.IsFalse(saved);
        StringAssert.Contains(report.FailureReason, "samples");
    }

    [TestMethod]
    public void Load_IgnoresStateForDifferentModelHash()
    {
        var settings = new InMemorySettingsService();
        var fitter = new GazeCalibrationService(settings);
        Assert.IsTrue(fitter.TryFitAndSave(CreateSamples(Count), ModelHash, out _));

        var restored = new GazeCalibrationService(settings);
        Assert.IsFalse(restored.Load("MODEL-HASH-B"));
        Assert.IsFalse(restored.HasActiveCalibration);

        var untouched = new[] { 0.7f, 0.2f, 0.05f, 0.3f, 0.8f, 0.05f };
        var copy = (float[])untouched.Clone();
        restored.Apply(ref untouched);
        CollectionAssert.AreEqual(copy, untouched, "apply must be a no-op without a matching state");

        Assert.IsTrue(restored.Load(ModelHash));
        Assert.IsTrue(restored.HasActiveCalibration);
        restored.Apply(ref untouched);
        Assert.AreNotEqual(copy[0], untouched[0], 1e-4f);
    }

    [TestMethod]
    public void Reset_ClearsActiveAndPersistedState()
    {
        var settings = new InMemorySettingsService();
        var service = new GazeCalibrationService(settings);
        Assert.IsTrue(service.TryFitAndSave(CreateSamples(Count), ModelHash, out _));

        service.Reset();

        Assert.IsFalse(service.HasActiveCalibration);
        Assert.IsNull(service.LastReport);

        var restored = new GazeCalibrationService(settings);
        Assert.IsFalse(restored.Load(ModelHash));
    }

    [TestMethod]
    public void Apply_ClampsToNormalizedRange()
    {
        var service = new GazeCalibrationService(new InMemorySettingsService());
        Assert.IsTrue(service.TryFitAndSave(CreateSamples(Count), ModelHash, out _));

        var expressions = new[] { 10f, 10f, 0.05f, 10f, 10f, 0.05f };
        service.Apply(ref expressions);

        foreach (var index in new[] { 0, 1, 3, 4 })
            Assert.IsTrue(expressions[index] >= 0f && expressions[index] <= 1f,
                $"index {index} was {expressions[index]}");
        Assert.AreEqual(1f, expressions[0], 1e-6f);
        Assert.AreEqual(1f, expressions[1], 1e-6f);
        Assert.AreEqual(1f, expressions[3], 1e-6f);
        Assert.AreEqual(1f, expressions[4], 1e-6f);
        Assert.AreEqual(0.05f, expressions[2]);
        Assert.AreEqual(0.05f, expressions[5]);
    }

    [TestMethod]
    public void TryFitAndSave_RequiresModelHash()
    {
        var service = new GazeCalibrationService(new InMemorySettingsService());
        Assert.IsFalse(service.TryFitAndSave(CreateSamples(Count), "", out var report));
        Assert.IsFalse(report.Success);
        StringAssert.Contains(report.FailureReason, "hash");
    }

    internal const int Count = 300;

    /// <summary>
    /// Builds timestamp-ordered samples from a known per-eye affine. Labels are
    /// converted to degrees the same way CaptureFrameHeader stores them.
    /// </summary>
    internal static List<GazeCalibrationSample> CreateSamples(int count, double noiseDeg = 0.4,
        float[]? leftAffine = null, float[]? rightAffine = null)
    {
        leftAffine ??= LeftAffine;
        rightAffine ??= RightAffine;

        var random = new Random(1234);
        var samples = new List<GazeCalibrationSample>(count);
        var guard = 0;
        while (samples.Count < count && guard++ < count * 20)
        {
            var lx = 0.1 + random.NextDouble() * 0.8;
            var ly = 0.1 + random.NextDouble() * 0.8;
            var rx = 0.1 + random.NextDouble() * 0.8;
            var ry = 0.1 + random.NextDouble() * 0.8;

            var lp = Apply(leftAffine, (float)lx, (float)ly);
            var lyaw = Apply(leftAffine, (float)lx, (float)ly, row: 1);
            var rp = Apply(rightAffine, (float)rx, (float)ry);
            var ryaw = Apply(rightAffine, (float)rx, (float)ry, row: 1);

            if (lp is < 0.02f or > 0.98f || lyaw is < 0.02f or > 0.98f ||
                rp is < 0.02f or > 0.98f || ryaw is < 0.02f or > 0.98f)
                continue;

            samples.Add(new GazeCalibrationSample(
                new[] { (float)lx, (float)ly, 0.05f, (float)rx, (float)ry, 0.05f },
                new[]
                {
                    ToDegrees(lp) + Noise(random, noiseDeg),
                    ToDegrees(lyaw) + Noise(random, noiseDeg),
                    ToDegrees(rp) + Noise(random, noiseDeg),
                    ToDegrees(ryaw) + Noise(random, noiseDeg)
                },
                (ulong)(samples.Count * 16)));
        }

        return samples;
    }

    internal static float Apply(float[] matrix, float x, float y, int row = 0)
    {
        var offset = row * 3;
        return Math.Clamp(matrix[offset] * x + matrix[offset + 1] * y + matrix[offset + 2], 0f, 1f);
    }

    private static float ToDegrees(float normalized) => (normalized * 90f) - 45f;

    private static float Noise(Random random, double sigmaDeg)
    {
        if (sigmaDeg <= 0)
            return 0f;

        // Cheap approximately-normal noise from three uniforms.
        var value = (random.NextDouble() + random.NextDouble() + random.NextDouble() - 1.5) * 2.0;
        return (float)(value * sigmaDeg);
    }
}

internal sealed class InMemorySettingsService : ILocalSettingsService
{
    private readonly Dictionary<string, object?> _values = new();

    public T ReadSetting<T>(string key, T? defaultValue = default, bool forceLocal = false)
    {
        if (_values.TryGetValue(key, out var value) && value is T typed)
            return typed;

        return defaultValue!;
    }

    public void SaveSetting<T>(string key, T value, bool forceLocal = false)
    {
        _values[key] = value;
    }

    public void Save(object target)
    {
    }

    public void Load(object target)
    {
    }

    public void ForceSave()
    {
    }
}
