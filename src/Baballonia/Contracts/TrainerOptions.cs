using System;
using System.Collections.Generic;
using System.Linq;

namespace Baballonia.Contracts;

/// <summary>
/// Options passed to the external BabbleTrainer process.
/// </summary>
public sealed class TrainerOptions
{
    /// <summary>Submodels to (re)train this run. Supported: gaze, blink.</summary>
    public IReadOnlyList<string> Parts { get; init; } = ["gaze", "blink"];

    /// <summary>
    /// Target epochs used to derive the step budget. <c>null</c> keeps the
    /// trainer's historical fixed step counts.
    /// </summary>
    public int? Epochs { get; init; }

    /// <summary>Minimum optimizer steps per part.</summary>
    public int MinSteps { get; init; } = 200;

    /// <summary>Continue from the per-part cached weights with a lower LR.</summary>
    public bool WarmStart { get; init; } = true;

    /// <summary>How often the trainer prints a batch progress line.</summary>
    public int ProgressEvery { get; init; } = 25;

    public static readonly string[] SupportedParts = ["gaze", "blink"];

    /// <summary>
    /// Normalize a part list: lower-case, de-duplicate, drop unsupported names.
    /// </summary>
    public static IReadOnlyList<string> NormalizeParts(IEnumerable<string>? parts)
    {
        if (parts == null)
            return [];

        var normalized = new List<string>();
        foreach (var part in parts)
        {
            if (string.IsNullOrWhiteSpace(part))
                continue;

            var value = part.Trim().ToLowerInvariant();
            if (!SupportedParts.Contains(value, StringComparer.Ordinal))
                continue;
            if (!normalized.Contains(value, StringComparer.Ordinal))
                normalized.Add(value);
        }

        return normalized;
    }

    /// <summary>Argument fragment consumed by <c>trainer/main.py</c>.</summary>
    public string ToArguments()
    {
        var parts = NormalizeParts(Parts);
        if (parts.Count == 0)
            throw new ArgumentException("At least one trainer part is required", nameof(Parts));

        var args = $"--parts {string.Join(',', parts)}"
                   + $" --min-steps {Math.Max(1, MinSteps)}"
                   + $" --progress-every {Math.Max(1, ProgressEvery)}";

        if (Epochs is > 0)
            args += $" --epochs {Epochs.Value}";
        if (WarmStart)
            args += " --warm-start";

        return args;
    }
}
