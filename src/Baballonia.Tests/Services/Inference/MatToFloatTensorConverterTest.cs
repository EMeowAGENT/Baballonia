using Baballonia.Services.Inference;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenCvSharp;
using System;
using System.Runtime.InteropServices;

namespace Baballonia.Tests.Services.Inference;

[TestClass]
public class MatToFloatTensorConverterTest
{
    private const float Tolerance = 1e-6f;

    [TestMethod]
    public void Convert_SingleChannel8U_MatchesReference()
    {
        using var input = CreateByteMat(5, 4, 1);
        AssertMatchesReference(input, 1, 5, 4);
    }

    [TestMethod]
    public void Convert_SingleChannelFloat_MatchesReference()
    {
        using var input = CreateFloatMat(5, 4, 1);
        AssertMatchesReference(input, 1, 5, 4);
    }

    [TestMethod]
    public void Convert_ThreeChannel8U_MatchesReference()
    {
        using var input = CreateByteMat(6, 5, 3);
        AssertMatchesReference(input, 3, 6, 5);
    }

    [TestMethod]
    public void Convert_EightChannel8U_MatchesReference()
    {
        using var input = CreateByteMat(16, 16, 8);
        AssertMatchesReference(input, 8, 16, 16);
    }

    [TestMethod]
    public void Convert_EightChannel8U_ParallelPath_MatchesReference()
    {
        // 100 * 100 * 8 = 80000 floats, above the converter's parallel threshold.
        using var input = CreateByteMat(100, 100, 8);
        AssertMatchesReference(input, 8, 100, 100);
    }

    [TestMethod]
    public void Convert_ResizesSingleChannel_MatchesReference()
    {
        using var input = CreateByteMat(10, 8, 1);
        AssertMatchesReference(input, 1, 5, 4);
    }

    [TestMethod]
    public void Convert_ResizesThreeChannel_MatchesReference()
    {
        using var input = CreateByteMat(10, 8, 3);
        AssertMatchesReference(input, 3, 5, 4);
    }

    [TestMethod]
    public void Convert_FloatInput_IsNotMutated()
    {
        using var input = CreateFloatMat(8, 6, 1);
        var original = ReadFloats(input);

        var tensor = new DenseTensor<float>([1, 1, 4, 3]);
        var converter = new MatToFloatTensorConverter();
        converter.Convert(input, tensor);

        Assert.AreEqual(8, input.Rows);
        Assert.AreEqual(6, input.Cols);
        CollectionAssert.AreEqual(original, ReadFloats(input));
    }

    private static void AssertMatchesReference(Mat input, int channels, int height, int width)
    {
        var expected = BuildReference(input, channels, height, width);
        var tensor = new DenseTensor<float>([1, channels, height, width]);

        var converter = new MatToFloatTensorConverter();
        converter.Convert(input, tensor);

        var actual = tensor.Buffer.Span;
        Assert.AreEqual(expected.Length, actual.Length);
        for (var i = 0; i < expected.Length; i++)
            Assert.AreEqual(expected[i], actual[i], Tolerance, $"Mismatch at flat index {i}");
    }

    /// <summary>
    /// Naive HWC -> NCHW reference mirroring the original converter, including
    /// its ConvertTo(1/255) and Resize behavior.
    /// </summary>
    private static float[] BuildReference(Mat input, int targetChannels, int height, int width)
    {
        Mat? owned = null;
        try
        {
            var working = input;
            if (input.Type() != MatType.CV_32FC(input.Channels()))
            {
                owned = new Mat();
                input.ConvertTo(owned, MatType.CV_32FC(input.Channels()), 1f / 255f);
                working = owned;
            }

            if (working.Width != width || working.Height != height)
            {
                var resized = new Mat();
                Cv2.Resize(working, resized, new Size(width, height));
                owned?.Dispose();
                owned = resized;
                working = resized;
            }

            var channels = working.Channels();
            var pixels = height * width;
            var interleaved = new float[pixels * channels];
            Marshal.Copy(working.Data, interleaved, 0, interleaved.Length);

            var expected = new float[targetChannels * pixels];
            var copyChannels = Math.Min(channels, targetChannels);
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var pixel = y * width + x;
                    for (var c = 0; c < copyChannels; c++)
                        expected[c * pixels + pixel] = interleaved[pixel * channels + c];
                }
            }

            return expected;
        }
        finally
        {
            owned?.Dispose();
        }
    }

    private static Mat CreateByteMat(int rows, int cols, int channels)
    {
        var mat = new Mat(rows, cols, MatType.CV_8UC(channels));
        var data = new byte[rows * cols * channels];
        for (var i = 0; i < data.Length; i++)
            data[i] = (byte)((i * 37 + 11) & 0xFF);
        Marshal.Copy(data, 0, mat.Data, data.Length);
        return mat;
    }

    private static Mat CreateFloatMat(int rows, int cols, int channels)
    {
        var mat = new Mat(rows, cols, MatType.CV_32FC(channels));
        var data = new float[rows * cols * channels];
        for (var i = 0; i < data.Length; i++)
            data[i] = (i % 29) * 0.125f;
        Marshal.Copy(data, 0, mat.Data, data.Length);
        return mat;
    }

    private static float[] ReadFloats(Mat mat)
    {
        var data = new float[mat.Rows * mat.Cols * mat.Channels()];
        Marshal.Copy(mat.Data, data, 0, data.Length);
        return data;
    }
}
