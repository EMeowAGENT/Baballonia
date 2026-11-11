using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using System;
using System.Threading.Tasks;

namespace Baballonia.Services.Inference;

/// <summary>
/// Converts an OpenCV <see cref="Mat"/> (HWC, 8-bit or 32-bit float) into an
/// NCHW <see cref="DenseTensor{T}"/> without touching the caller's Mat.
/// </summary>
public class MatToFloatTensorConverter : IImageConverter
{
    private const float ByteToFloatScale = 1f / 255f;

    // Below this many floats the Parallel.For overhead outweighs the gain.
    private const int ParallelThreshold = 64 * 1024;

    public unsafe void Convert(Mat input, DenseTensor<float> outTensor)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(outTensor);

        var dimensions = outTensor.Dimensions;
        if (dimensions.Length != 4)
            throw new ArgumentException("Expected a 4D NCHW tensor.", nameof(outTensor));

        var targetChannels = dimensions[1];
        var targetHeight = dimensions[2];
        var targetWidth = dimensions[3];

        Mat? owned = null;
        try
        {
            var working = input;

            // Normalize to 32F. ConvertTo always writes into a fresh Mat, so
            // the caller's input is never mutated.
            if (input.Type() != MatType.CV_32FC(input.Channels()))
            {
                owned = new Mat();
                input.ConvertTo(owned, MatType.CV_32FC(input.Channels()), ByteToFloatScale);
                working = owned;
            }

            if (working.Width != targetWidth || working.Height != targetHeight)
            {
                var resized = new Mat();
                Cv2.Resize(working, resized, new Size(targetWidth, targetHeight));
                owned?.Dispose();
                owned = resized;
                working = resized;
            }

            if (!working.IsContinuous())
            {
                var continuous = working.Clone();
                owned?.Dispose();
                owned = continuous;
                working = continuous;
            }

            var channels = working.Channels();
            var copyChannels = Math.Min(channels, targetChannels);
            var pixels = working.Rows * working.Cols;
            if (pixels <= 0 || copyChannels <= 0)
                return;

            var destination = outTensor.Buffer;
            var sourcePointer = (IntPtr)working.Data;

            if (channels == 1 && targetChannels == 1)
            {
                // With a single channel HWC and NCHW are identical, so a flat
                // block copy is sufficient.
                var source = new ReadOnlySpan<float>((void*)sourcePointer, pixels);
                source.CopyTo(destination.Span[..pixels]);
                return;
            }

            if (pixels * copyChannels >= ParallelThreshold && Environment.ProcessorCount > 1)
            {
                Parallel.For(0, copyChannels, channel =>
                {
                    var source = (float*)sourcePointer;
                    var plane = destination.Span.Slice(channel * pixels, pixels);
                    var offset = channel;
                    for (var i = 0; i < pixels; i++, offset += channels)
                        plane[i] = source[offset];
                });
                return;
            }

            var sourceSpan = new ReadOnlySpan<float>((void*)sourcePointer, pixels * channels);
            for (var channel = 0; channel < copyChannels; channel++)
            {
                var plane = destination.Span.Slice(channel * pixels, pixels);
                var offset = channel;
                for (var i = 0; i < pixels; i++, offset += channels)
                    plane[i] = sourceSpan[offset];
            }
        }
        finally
        {
            owned?.Dispose();
        }
    }
}
