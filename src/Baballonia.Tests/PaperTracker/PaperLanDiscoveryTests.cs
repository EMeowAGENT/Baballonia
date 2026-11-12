using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PaperTracker.Protocol;

namespace Baballonia.Tests.PaperTracker;

[TestClass]
public class PaperLanDiscoveryTests
{
    private static readonly IPEndPoint Headset = new(IPAddress.Parse("192.168.1.50"), 52000);

    private static readonly PaperNetworkInterface Lan = new(
        "wlan0", 3, IPAddress.Parse("192.168.1.10"), IPAddress.Parse("255.255.255.0"), 24,
        IPAddress.Parse("192.168.1.255"));

    private static readonly PaperNetworkInterface Vpn = new(
        "tun0", 5, IPAddress.Parse("10.8.0.2"), IPAddress.Parse("255.255.255.0"), 24,
        IPAddress.Parse("10.8.0.255"));

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private static byte[] Hint(string sourceId = "headset-1", string address = "192.168.1.50") =>
        Encoding.UTF8.GetBytes(
            "{\"service\":\"papertracker\",\"action\":\"lan_network_hint\",\"version\":2," +
            $"\"source_id\":\"{sourceId}\",\"address\":\"{address}\"," +
            "\"prefix_length\":24,\"netmask\":\"255.255.255.0\",\"gateway\":\"192.168.1.1\"," +
            "\"timestamp_ms\":1}");

    [TestMethod]
    public void TryParse_AcceptsHint()
    {
        Assert.IsTrue(PaperLanHint.TryParse(Hint(), out var hint));

        Assert.IsNotNull(hint);
        Assert.AreEqual("headset-1", hint.SourceId);
        Assert.AreEqual("papertracker", hint.Service);
        Assert.AreEqual(IPAddress.Parse("192.168.1.50"), hint.Address);
        Assert.AreEqual(24, hint.PrefixLength);
        Assert.AreEqual("255.255.255.0", hint.Netmask);
        Assert.AreEqual(2, hint.Version);
    }

    [TestMethod]
    public void TryParse_ConvertsNumericSourceIdToText()
    {
        // The reference implementation coerces JSON numbers to text; the headset
        // itself sends a string, so this is only tolerance for odd payloads.
        Assert.IsTrue(PaperLanHint.TryParse(
            Encoding.UTF8.GetBytes("{\"action\":\"lan_network_hint\",\"source_id\":42}"),
            out var hint));
        Assert.AreEqual("42", hint!.SourceId);
    }

    [TestMethod]
    public void TryParse_RejectsNonHints()
    {
        byte[][] payloads =
        [
            Encoding.UTF8.GetBytes("{}"),
            Encoding.UTF8.GetBytes("{\"action\":\"lan_announce\",\"source_id\":\"x\"}"),
            // The headset drops announces whose target does not match, so a hint
            // without a source id is not worth answering.
            Encoding.UTF8.GetBytes("{\"action\":\"lan_network_hint\"}"),
            Encoding.UTF8.GetBytes("not json"),
            Encoding.UTF8.GetBytes("[1,2,3]"),
            Encoding.UTF8.GetBytes("{ broken"),
            Array.Empty<byte>(),
        ];

        foreach (var payload in payloads)
        {
            Assert.IsFalse(PaperLanHint.TryParse(payload, out var hint),
                Encoding.UTF8.GetString(payload));
            Assert.IsNull(hint);
        }
    }

    [TestMethod]
    public void Build_EchoesSourceAndPutsMatchingInterfaceFirst()
    {
        Assert.IsTrue(PaperLanHint.TryParse(Hint(), out var hint));
        var reply = PaperLanAnnounce.Build(hint!, [Vpn, Lan], Headset.Address,
            "pc-host", "7.4.0", "2.0.0");

        using var document = JsonDocument.Parse(reply);
        var root = document.RootElement;
        Assert.AreEqual("lan_announce", root.GetProperty("action").GetString());
        Assert.AreEqual("headset-1", root.GetProperty("target_source_id").GetString());
        Assert.AreEqual("pc-host", root.GetProperty("hostname").GetString());
        Assert.AreEqual("7.4.0", root.GetProperty("client_version").GetString());
        Assert.AreEqual("2.0.0", root.GetProperty("min_android_version").GetString());
        Assert.AreEqual("192.168.1.10", root.GetProperty("address").GetString());

        var interfaces = root.GetProperty("interfaces").EnumerateArray().ToArray();
        Assert.AreEqual(2, interfaces.Length);
        Assert.AreEqual("192.168.1.10", interfaces[0].GetProperty("address").GetString());
        Assert.AreEqual("255.255.255.0", interfaces[0].GetProperty("netmask").GetString());
        Assert.AreEqual(24, interfaces[0].GetProperty("prefix_length").GetInt32());
        Assert.AreEqual("10.8.0.2", interfaces[1].GetProperty("address").GetString());
    }

    [TestMethod]
    public void Build_EmptyInterfaceListStartsWithAnEmptyAddress()
    {
        Assert.IsTrue(PaperLanHint.TryParse(Hint(), out var hint));
        var reply = PaperLanAnnounce.Build(hint!, [], Headset.Address, "pc-host", "7.4.0", "2.0.0");

        using var document = JsonDocument.Parse(reply);
        var root = document.RootElement;
        Assert.AreEqual(string.Empty, root.GetProperty("address").GetString());
        Assert.AreEqual(0, root.GetProperty("interfaces").GetArrayLength());
    }

    [TestMethod]
    public void Feed_RateLimitsPerSource()
    {
        var time = new ManualTimeProvider();
        var discoverer = new PaperDiscoverer(NullLogger.Instance, time: time,
            interfaces: () => [Lan, Vpn], replyInterval: TimeSpan.FromMilliseconds(500));
        var hint = Hint();

        Assert.IsNotNull(discoverer.Feed(hint, Headset, Lan.Index));
        Assert.IsNull(discoverer.Feed(hint, Headset, Lan.Index));

        time.Advance(TimeSpan.FromMilliseconds(499));
        Assert.IsNull(discoverer.Feed(hint, Headset, Lan.Index));

        time.Advance(TimeSpan.FromMilliseconds(2));
        Assert.IsNotNull(discoverer.Feed(hint, Headset, Lan.Index));

        // A second headset has its own rate limit.
        Assert.IsNotNull(discoverer.Feed(Hint("headset-2"), Headset, Lan.Index));

        Assert.AreEqual(5, discoverer.Hints);
        Assert.AreEqual(3, discoverer.Announces);
    }

    [TestMethod]
    public void Feed_IgnoresOtherPayloads()
    {
        var discoverer = new PaperDiscoverer(NullLogger.Instance, interfaces: () => [Lan]);

        Assert.IsNull(discoverer.Feed(Encoding.UTF8.GetBytes("{\"action\":\"something_else\"}"),
            Headset, Lan.Index));
        Assert.IsNull(discoverer.Feed("PTRACKER_PROBE_V1"u8, Headset, Lan.Index));
        Assert.IsNull(discoverer.Feed("{}"u8, Headset, Lan.Index));

        Assert.AreEqual(0, discoverer.Hints);
        Assert.AreEqual(0, discoverer.Announces);
        Assert.AreEqual(0, discoverer.FreshHints().Count);
    }

    [TestMethod]
    public void FreshHints_ExpireAfterLifetime()
    {
        var time = new ManualTimeProvider();
        var discoverer = new PaperDiscoverer(NullLogger.Instance, time: time,
            interfaces: () => [Lan], hintLifetime: TimeSpan.FromSeconds(5));

        Assert.IsNotNull(discoverer.Feed(Hint(), Headset, Lan.Index));
        Assert.AreEqual(1, discoverer.FreshHints().Count);

        time.Advance(TimeSpan.FromSeconds(6));
        Assert.AreEqual(0, discoverer.FreshHints().Count);

        // The expired hint must not keep the source rate-limited.
        Assert.IsNotNull(discoverer.Feed(Hint(), Headset, Lan.Index));
    }

    [TestMethod]
    public void Interfaces_AreCachedUntilCacheLifetime()
    {
        var time = new ManualTimeProvider();
        var collections = 0;
        var discoverer = new PaperDiscoverer(NullLogger.Instance, time: time,
            interfaces: () =>
            {
                collections++;
                return [Lan];
            });

        Assert.AreEqual(1, discoverer.Interfaces.Count);
        Assert.AreEqual(1, discoverer.Interfaces.Count);
        Assert.AreEqual(1, collections);

        time.Advance(TimeSpan.FromSeconds(31));
        Assert.AreEqual(1, discoverer.Interfaces.Count);
        Assert.AreEqual(2, collections);
    }

    [TestMethod]
    public void Contains_UsesNetmask()
    {
        Assert.IsTrue(Lan.Contains(IPAddress.Parse("192.168.1.99")));
        Assert.IsTrue(Lan.Contains(IPAddress.Parse("192.168.1.10")));
        Assert.IsFalse(Lan.Contains(IPAddress.Parse("192.168.2.10")));
        Assert.IsFalse(Lan.Contains(IPAddress.Parse("10.8.0.1")));
        Assert.IsFalse(Lan.Contains(IPAddress.IPv6Loopback));
    }

    [TestMethod]
    public void MaskHelpers_DerivePrefixAndBroadcast()
    {
        Assert.AreEqual(8, PaperNetworkInterfaces.PrefixLength(IPAddress.Parse("255.0.0.0")));
        Assert.AreEqual(24, PaperNetworkInterfaces.PrefixLength(IPAddress.Parse("255.255.255.0")));

        Assert.AreEqual("192.168.1.255",
            PaperNetworkInterfaces.BroadcastAddress(
                IPAddress.Parse("192.168.1.10"), IPAddress.Parse("255.255.255.0"))?.ToString());
        Assert.IsNull(PaperNetworkInterfaces.BroadcastAddress(
            IPAddress.Parse("192.168.1.10"), IPAddress.Parse("255.255.255.255")));
    }

    [TestMethod]
    public void Session_AnswersLanHint()
    {
        var port = ReserveUdpPort();
        var session = PaperUdpSession.Acquire("127.0.0.1", port, NullLogger.Instance);
        try
        {
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            client.ReceiveTimeout = 500;

            var hint = Hint();
            var buffer = new byte[4096];
            for (var attempt = 0; attempt < 5; attempt++)
            {
                client.SendTo(hint, new IPEndPoint(IPAddress.Loopback, port));
                try
                {
                    var length = client.Receive(buffer);
                    using var reply = JsonDocument.Parse(buffer.AsMemory(0, length));
                    Assert.AreEqual("lan_announce", reply.RootElement.GetProperty("action").GetString());
                    Assert.AreEqual("headset-1",
                        reply.RootElement.GetProperty("target_source_id").GetString());
                    return;
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
                {
                    Thread.Sleep(100);
                }
            }

            Assert.Fail("No lan_announce reply received");
        }
        finally
        {
            session.Release();
        }
    }

    private static int ReserveUdpPort()
    {
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.LocalEndPoint!).Port;
    }
}
