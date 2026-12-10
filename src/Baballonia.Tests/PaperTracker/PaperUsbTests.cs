using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Baballonia.PaperTrackerCapture;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PaperTracker.Protocol;

namespace Baballonia.Tests.PaperTracker;

[TestClass]
public class PaperUsbTests
{
    private static readonly byte[] Magic = Convert.FromHexString("DEADBEEFCAFEBABE1234567887654321");
    private static readonly byte[] Footer = Convert.FromHexString("FF00FF00AA55AA5511223344EEDDCCBB");
    private static readonly byte[] Jpeg = [0xff, 0xd8, 1, 2, 3, 0xff, 0xd9];
    private const string Metadata = "{\"model\":\"H4-T2\",\"firmware\":\"4.2.0.0.23\",\"light\":0,\"state\":1}";

    private static byte[] Frame()
    {
        byte[] metadata = Encoding.UTF8.GetBytes(Metadata);
        int payloadSize = 12 + metadata.Length + Jpeg.Length;
        var bytes = new byte[50 + payloadSize];
        Magic.CopyTo(bytes, 0);
        // Observed 18-byte outer header. Bytes other than length remain opaque.
        new byte[] { 3, 3, 1, 0, 0, 23 }.CopyTo(bytes, 16);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(22), (uint)payloadSize);
        "FTV2"u8.CopyTo(bytes.AsSpan(34));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(38), (uint)metadata.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(42), (uint)Jpeg.Length);
        metadata.CopyTo(bytes, 46);
        Jpeg.CopyTo(bytes, 46 + metadata.Length);
        Footer.CopyTo(bytes, 34 + payloadSize);
        return bytes;
    }

    [TestMethod]
    public void Parser_AcceptsEveryPossibleReadSplit()
    {
        byte[] frame = Frame();
        for (int split = 0; split <= frame.Length; split++)
        {
            var parser = new PaperUsbParser();
            var frames = new List<PaperUsbFrame>();
            parser.Feed(frame.AsSpan(0, split), frames.Add);
            parser.Feed(frame.AsSpan(split), frames.Add);
            Assert.AreEqual(1, frames.Count, $"split={split}");
            CollectionAssert.AreEqual(Jpeg, frames[0].Jpeg);
            Assert.AreEqual(Metadata, frames[0].Metadata);
            Assert.AreEqual(0, parser.BufferedBytes);
        }
    }

    [TestMethod]
    public void Parser_HandlesSingleByteReadsAndStartupText()
    {
        var parser = new PaperUsbParser();
        var frames = new List<PaperUsbFrame>();
        byte[] stream = [.. Encoding.ASCII.GetBytes("\r\nTINYUSB_CDC_INIT_OK\r\n"), .. Frame(), .. Frame()];
        foreach (byte value in stream)
            parser.Feed(new byte[] { value }, frames.Add);
        Assert.AreEqual(2, frames.Count);
    }

    [TestMethod]
    public void Parser_HandlesManyFramesInOneRead()
    {
        var parser = new PaperUsbParser();
        int received = 0;
        // Larger than the parser buffer, exercising bounded incremental copying.
        var stream = Enumerable.Range(0, 12000).SelectMany(_ => Frame()).ToArray();
        parser.Feed(stream, _ => received++);
        Assert.AreEqual(12000, received);
        Assert.AreEqual(0, parser.BufferedBytes);
    }

    [TestMethod]
    public void Parser_RejectsBadFooterAndResynchronizes()
    {
        byte[] bad = Frame();
        bad[^1] ^= 1;
        AssertRejectsThenRecovers(bad);
    }

    [TestMethod]
    public void Parser_RejectsOversizeAndOverflowLengths()
    {
        byte[] oversized = Frame();
        BinaryPrimitives.WriteUInt32LittleEndian(oversized.AsSpan(22), uint.MaxValue);
        AssertRejectsThenRecovers(oversized);

        byte[] badInnerLength = Frame();
        BinaryPrimitives.WriteUInt32LittleEndian(badInnerLength.AsSpan(38), uint.MaxValue);
        AssertRejectsThenRecovers(badInnerLength);
    }

    [TestMethod]
    public void Parser_RejectsUnknownFormatAndTruncatedJpeg()
    {
        byte[] wrongFormat = Frame();
        wrongFormat[34] = (byte)'X';
        AssertRejectsThenRecovers(wrongFormat);

        byte[] wrongJpeg = Frame();
        wrongJpeg[^18] = 0;
        AssertRejectsThenRecovers(wrongJpeg);

        byte[] wrongJpegLength = Frame();
        BinaryPrimitives.WriteUInt32LittleEndian(wrongJpegLength.AsSpan(42), 4);
        AssertRejectsThenRecovers(wrongJpegLength);
    }

    [TestMethod]
    public void Parser_BoundsNoiseAndResetsAnIncompleteFrame()
    {
        var parser = new PaperUsbParser();
        var frames = new List<PaperUsbFrame>();
        parser.Feed(new byte[2 * PaperUsbParser.MaxPayloadSize], frames.Add);
        Assert.IsTrue(parser.BufferedBytes < Magic.Length);
        parser.Feed(Frame().AsSpan(0, 40), frames.Add);
        parser.Reset();
        parser.Feed(Frame(), frames.Add);
        Assert.AreEqual(1, frames.Count);
    }

    private static void AssertRejectsThenRecovers(byte[] bad)
    {
        var parser = new PaperUsbParser();
        var frames = new List<PaperUsbFrame>();
        parser.Feed([.. bad, .. Frame()], frames.Add);
        Assert.AreEqual(1, frames.Count);
        Assert.IsTrue(parser.RejectedFrames > 0);
        CollectionAssert.AreEqual(Jpeg, frames[0].Jpeg);
    }

    [TestMethod]
    public void Address_AcceptsStableRolesAndExplicitPorts()
    {
        Assert.AreEqual(new PaperUsbAddress(null, 0, 50), PaperUsbAddress.Parse("paperusb:///face"));
        Assert.AreEqual(new PaperUsbAddress(null, 1, 50), PaperUsbAddress.Parse("paperusb:///left"));
        Assert.AreEqual(new PaperUsbAddress(null, 2, 50), PaperUsbAddress.Parse("paperusb:///right"));
        Assert.AreEqual(new PaperUsbAddress(null, 0, 0), PaperUsbAddress.Parse("paperusb:///face?light=0"));
        Assert.AreEqual(new PaperUsbAddress(null, 1, 10), PaperUsbAddress.Parse("paperusb:///left?light=10"));
        Assert.AreEqual(new PaperUsbAddress(null, 2, 100), PaperUsbAddress.Parse("paperusb:///right?light=100"));
        Assert.AreEqual(new PaperUsbAddress("/dev/ttyACM3", 0, 50),
            PaperUsbAddress.Parse("paperusb:///dev/ttyACM3"));
    }

    [TestMethod]
    public void Address_RejectsRemotePortsUnknownRolesAndInvalidOptions()
    {
        string[] invalid =
        [
            "paperudp://0.0.0.0:45454/face", "paperusb://remote/face",
            "paperusb:///unknown", "paperusb:///etc/passwd", "paperusb:///face?light=101",
            "paperusb:///face?light=-1", "paperusb:///face?light=abc",
            "paperusb:///face?reset=1", "paperusb:///face?light=0&light=1",
            "paperusb:///face#fragment",
        ];
        foreach (string address in invalid)
        {
            bool rejected = false;
            try { PaperUsbAddress.Parse(address); }
            catch (ArgumentException) { rejected = true; }
            Assert.IsTrue(rejected, address);
        }
    }

    [TestMethod]
    public void Discovery_IdentifiesRolesWithoutOpeningAnyDevice()
    {
        Assert.AreEqual("PaperTracker.Protocol", typeof(PaperUsbDevice).Assembly.GetName().Name);
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("sysfs discovery is Linux-specific.");
            return;
        }

        string root = Path.Combine(Path.GetTempPath(), "opencode", $"paper-usb-{Guid.NewGuid():N}");
        string sysClass = Path.Combine(root, "class");
        Directory.CreateDirectory(sysClass);
        try
        {
            string[] products = ["0001", "0002", "0003", "ffff", "0001"];
            for (int i = 0; i < products.Length; i++)
            {
                string entry = Path.Combine(sysClass, $"ttyACM{i}");
                string usb = Path.Combine(root, $"usb{i}");
                string physicalTty = Path.Combine(usb, "interface", "tty", $"ttyACM{i}");
                Directory.CreateDirectory(physicalTty);
                File.WriteAllText(Path.Combine(usb, "idVendor"), i == 4 ? "1234\n" : "0425\n");
                File.WriteAllText(Path.Combine(usb, "idProduct"), products[i] + "\n");
                Directory.CreateSymbolicLink(entry, physicalTty);
                Directory.CreateSymbolicLink(Path.Combine(physicalTty, "device"), "../../../interface");
            }

            var devices = PaperUsbDevice.Discover(sysClass, "/nonexistent-dev");
            Assert.AreEqual(3, devices.Count);
            CollectionAssert.AreEqual(new[] { 0, 1, 2 }, devices.Select(device => device.Slot).ToArray());
            CollectionAssert.AreEqual(new[] { "face", "left", "right" },
                devices.Select(device => device.Role).ToArray());
            Assert.AreEqual("/nonexistent-dev/ttyACM0", devices[0].PortName);
            Assert.AreEqual(0, PaperUsbDevice.Discover(Path.Combine(root, "missing")).Count);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
