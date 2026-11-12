using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace PaperTracker.Protocol;

/// <summary>
/// A headset's <c>lan_network_hint</c> broadcast. The headset sends one of these
/// roughly once per second while it is waiting for a PC to announce itself.
/// </summary>
public sealed record PaperLanHint(
    string SourceId,
    string? Service,
    IPAddress? Address,
    int? PrefixLength,
    string? Netmask,
    string? Gateway,
    int? Version)
{
    public const string ActionName = "lan_network_hint";

    /// <summary>
    /// Parses a datagram. Non-JSON payloads, other actions and hints without a
    /// usable <c>source_id</c> are rejected: the headset drops announces whose
    /// <c>target_source_id</c> does not match its own id, so replying is pointless.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> data, [NotNullWhen(true)] out PaperLanHint? hint)
    {
        hint = null;
        if (data.Length == 0 || data[0] != (byte)'{')
            return false;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(data.ToArray());
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            if (!root.TryGetProperty("action", out var action) ||
                action.ValueKind != JsonValueKind.String ||
                !string.Equals(action.GetString(), ActionName, StringComparison.Ordinal))
            {
                return false;
            }

            var sourceId = ReadString(root, "source_id");
            if (string.IsNullOrEmpty(sourceId))
                return false;

            hint = new PaperLanHint(
                sourceId,
                ReadString(root, "service"),
                ReadAddress(root, "address"),
                ReadInt32(root, "prefix_length"),
                ReadString(root, "netmask"),
                ReadString(root, "gateway"),
                ReadInt32(root, "version"));
            return true;
        }
    }

    private static string? ReadString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    private static int? ReadInt32(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var parsed)
            ? parsed
            : null;

    private static IPAddress? ReadAddress(JsonElement root, string name) =>
        IPAddress.TryParse(ReadString(root, name), out var address) ? address : null;
}

/// <summary>One local IPv4 interface as reported in a <c>lan_announce</c>.</summary>
public sealed record PaperNetworkInterface(
    string Name,
    int Index,
    IPAddress Address,
    IPAddress Netmask,
    int PrefixLength,
    IPAddress? Broadcast)
{
    public bool Contains(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork ||
            Address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        Span<byte> local = stackalloc byte[4];
        Span<byte> mask = stackalloc byte[4];
        Span<byte> peer = stackalloc byte[4];
        if (!Address.TryWriteBytes(local, out var localLength) || localLength != 4 ||
            !Netmask.TryWriteBytes(mask, out var maskLength) || maskLength != 4 ||
            !address.TryWriteBytes(peer, out var peerLength) || peerLength != 4)
        {
            return false;
        }

        for (var i = 0; i < 4; i++)
        {
            if ((local[i] & mask[i]) != (peer[i] & mask[i]))
                return false;
        }

        return true;
    }
}

/// <summary>
/// Enumerates the IPv4 interfaces a <c>lan_announce</c> can advertise. Loopback
/// and addresses without a netmask are skipped; the headset rejects announces
/// whose primary address is loopback or whose interfaces do not overlap its subnet.
/// </summary>
public static class PaperNetworkInterfaces
{
    public static IReadOnlyList<PaperNetworkInterface> Collect()
    {
        var result = new List<PaperNetworkInterface>();
        foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                networkInterface.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            IPInterfaceProperties properties;
            try
            {
                properties = networkInterface.GetIPProperties();
            }
            catch (NetworkInformationException)
            {
                continue;
            }

            var index = 0;
            try
            {
                index = properties.GetIPv4Properties()?.Index ?? 0;
            }
            catch (NetworkInformationException)
            {
                // Not fatal: without an index the announce falls back to the
                // kernel's source-address selection.
            }

            foreach (var unicast in properties.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork ||
                    IPAddress.IsLoopback(unicast.Address))
                {
                    continue;
                }

                IPAddress? mask;
                try
                {
                    mask = unicast.IPv4Mask;
                }
                catch (NetworkInformationException)
                {
                    continue;
                }

                if (mask is null || mask.AddressFamily != AddressFamily.InterNetwork ||
                    IsZero(mask) || IsZero(unicast.Address))
                {
                    continue;
                }

                var prefixLength = PrefixLength(mask);
                var broadcast = BroadcastAddress(unicast.Address, mask);
                result.Add(new PaperNetworkInterface(
                    networkInterface.Name,
                    index,
                    unicast.Address,
                    mask,
                    prefixLength,
                    broadcast));
            }
        }

        return result;
    }

    internal static int PrefixLength(IPAddress mask)
    {
        Span<byte> bytes = stackalloc byte[4];
        if (!mask.TryWriteBytes(bytes, out var length) || length != 4)
            return 0;

        var prefix = 0;
        foreach (var value in bytes)
        {
            for (var bit = 0; bit < 8; bit++)
            {
                if ((value & (1 << bit)) != 0)
                    prefix++;
            }
        }

        return prefix;
    }

    internal static IPAddress? BroadcastAddress(IPAddress address, IPAddress mask)
    {
        Span<byte> addressBytes = stackalloc byte[4];
        Span<byte> maskBytes = stackalloc byte[4];
        if (!address.TryWriteBytes(addressBytes, out var addressLength) || addressLength != 4 ||
            !mask.TryWriteBytes(maskBytes, out var maskLength) || maskLength != 4)
        {
            return null;
        }

        Span<byte> broadcastBytes = stackalloc byte[4];
        var sameAsAddress = true;
        for (var i = 0; i < 4; i++)
        {
            broadcastBytes[i] = (byte)(addressBytes[i] | ~maskBytes[i]);
            if (broadcastBytes[i] != addressBytes[i])
                sameAsAddress = false;
        }

        // /32 or an aliased address: there is no broadcast endpoint to reuse.
        return sameAsAddress ? null : new IPAddress(broadcastBytes);
    }

    private static bool IsZero(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out var length) || length != 4)
            return true;

        foreach (var value in bytes)
        {
            if (value != 0)
                return false;
        }

        return true;
    }
}

/// <summary>Builds the <c>lan_announce</c> reply.</summary>
public static class PaperLanAnnounce
{
    public const string ActionName = "lan_announce";

    public static byte[] Build(
        PaperLanHint hint,
        IReadOnlyList<PaperNetworkInterface> interfaces,
        IPAddress? peerAddress,
        string hostname,
        string clientVersion,
        string minAndroidVersion)
    {
        var ordered = OrderForPeer(interfaces, peerAddress);

        using var stream = new MemoryStream(256);
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("action", ActionName);
            writer.WriteString("hostname", hostname);
            writer.WriteString("client_version", clientVersion);
            writer.WriteString("min_android_version", minAndroidVersion);
            writer.WriteString("target_source_id", hint.SourceId);
            writer.WriteString("address", ordered.Count > 0 ? ordered[0].Address.ToString() : "");
            writer.WriteStartArray("interfaces");
            foreach (var networkInterface in ordered)
            {
                writer.WriteStartObject();
                writer.WriteString("address", networkInterface.Address.ToString());
                writer.WriteString("netmask", networkInterface.Netmask.ToString());
                writer.WriteNumber("prefix_length", networkInterface.PrefixLength);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    /// <summary>
    /// Interfaces inside the headset's subnet come first: the app checks
    /// <c>no_subnet_match</c> and picks the first usable entry as the server address.
    /// </summary>
    internal static IReadOnlyList<PaperNetworkInterface> OrderForPeer(
        IReadOnlyList<PaperNetworkInterface> interfaces,
        IPAddress? peerAddress)
    {
        if (peerAddress is null || interfaces.Count < 2)
            return interfaces;

        var inside = new List<PaperNetworkInterface>(interfaces.Count);
        var outside = new List<PaperNetworkInterface>(interfaces.Count);
        foreach (var networkInterface in interfaces)
        {
            if (networkInterface.Contains(peerAddress))
                inside.Add(networkInterface);
            else
                outside.Add(networkInterface);
        }

        if (inside.Count == 0 || outside.Count == 0)
            return interfaces;

        inside.AddRange(outside);
        return inside;
    }
}

/// <summary>A hint that is still recent enough to be re-announced.</summary>
public sealed record PaperPendingHint(
    PaperLanHint Hint,
    IPEndPoint Remote,
    int InterfaceIndex,
    DateTimeOffset SeenAt);

/// <summary>
/// Answers the headset's LAN discovery. The headset broadcasts
/// <c>lan_network_hint</c> to 255.255.255.255:45454 until a PC replies with a
/// matching <c>lan_announce</c>; discovery also needs to survive lost UDP
/// packets, so recent hints are kept for <see cref="DefaultHintLifetime"/> and
/// re-announced by the owning session.
/// </summary>
public sealed class PaperDiscoverer
{
    // Advertise the PaperTracker desktop contract the headset app expects.
    public const string DefaultClientVersion = "7.4.0";
    public const string DefaultMinAndroidVersion = "2.0.0";
    public static readonly TimeSpan DefaultReplyInterval = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan DefaultHintLifetime = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan InterfaceCacheLifetime = TimeSpan.FromSeconds(30);
    private const int MaxTrackedHints = 64;

    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly Func<IReadOnlyList<PaperNetworkInterface>> _collectInterfaces;
    private readonly string _hostname;
    private readonly string _clientVersion;
    private readonly string _minAndroidVersion;
    private readonly TimeSpan _replyInterval;
    private readonly TimeSpan _hintLifetime;
    private readonly object _gate = new();
    private readonly Dictionary<string, PaperPendingHint> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastReply = new(StringComparer.Ordinal);
    private IReadOnlyList<PaperNetworkInterface>? _interfaces;
    private DateTimeOffset _interfacesAt;
    private long _hints;
    private long _announces;

    public PaperDiscoverer(
        ILogger logger,
        string? hostname = null,
        string clientVersion = DefaultClientVersion,
        string minAndroidVersion = DefaultMinAndroidVersion,
        TimeProvider? time = null,
        Func<IReadOnlyList<PaperNetworkInterface>>? interfaces = null,
        TimeSpan? replyInterval = null,
        TimeSpan? hintLifetime = null)
    {
        _logger = logger;
        _hostname = string.IsNullOrWhiteSpace(hostname) ? ResolveHostname() : hostname;
        _clientVersion = clientVersion;
        _minAndroidVersion = minAndroidVersion;
        _time = time ?? TimeProvider.System;
        _collectInterfaces = interfaces ?? PaperNetworkInterfaces.Collect;
        _replyInterval = replyInterval ?? DefaultReplyInterval;
        _hintLifetime = hintLifetime ?? DefaultHintLifetime;
    }

    public long Hints => Interlocked.Read(ref _hints);
    public long Announces => Interlocked.Read(ref _announces);

    public IReadOnlyList<PaperNetworkInterface> Interfaces
    {
        get
        {
            lock (_gate)
            {
                var now = _time.GetUtcNow();
                if (_interfaces is null || now - _interfacesAt >= InterfaceCacheLifetime)
                {
                    _interfaces = _collectInterfaces();
                    _interfacesAt = now;
                }

                return _interfaces;
            }
        }
    }

    /// <summary>
    /// Parses a datagram and returns the announce payload when one is due. The
    /// caller is responsible for sending it to <paramref name="remote"/> from the
    /// interface the hint arrived on. Returns <c>null</c> for non-hints, hints
    /// without a source id, and repeat hints inside the rate-limit window.
    /// </summary>
    public byte[]? Feed(ReadOnlySpan<byte> datagram, IPEndPoint remote, int interfaceIndex)
    {
        if (!PaperLanHint.TryParse(datagram, out var hint))
            return null;

        Interlocked.Increment(ref _hints);
        var now = _time.GetUtcNow();
        bool firstHint;

        lock (_gate)
        {
            Prune(now);
            firstHint = !_pending.ContainsKey(hint.SourceId);
            _pending[hint.SourceId] = new PaperPendingHint(hint, remote, interfaceIndex, now);

            if (_lastReply.TryGetValue(hint.SourceId, out var last) && now - last < _replyInterval)
                return null;

            _lastReply[hint.SourceId] = now;
        }

        if (firstHint)
        {
            _logger.LogInformation(
                "PaperTracker LAN discovery: hint from {Peer} source_id={SourceId} address={Address} prefix={Prefix} gateway={Gateway}",
                remote, hint.SourceId, hint.Address, hint.PrefixLength, hint.Gateway);
        }
        else
        {
            _logger.LogDebug("PaperTracker LAN discovery: repeat hint from {Peer} source_id={SourceId}",
                remote, hint.SourceId);
        }

        return Build(hint, remote.Address);
    }

    /// <summary>Builds an announce for an already-parsed hint and counts it.</summary>
    public byte[] Build(PaperLanHint hint, IPAddress? peerAddress)
    {
        var payload = PaperLanAnnounce.Build(
            hint,
            Interfaces,
            peerAddress,
            _hostname,
            _clientVersion,
            _minAndroidVersion);
        Interlocked.Increment(ref _announces);
        return payload;
    }

    /// <summary>Hints that are still eligible for a re-announce.</summary>
    public IReadOnlyList<PaperPendingHint> FreshHints()
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            Prune(now);
            return _pending.Values.ToArray();
        }
    }

    private void Prune(DateTimeOffset now)
    {
        List<string>? expired = null;
        foreach (var (sourceId, pending) in _pending)
        {
            if (now - pending.SeenAt <= _hintLifetime)
                continue;

            (expired ??= []).Add(sourceId);
        }

        if (expired is not null)
        {
            foreach (var sourceId in expired)
            {
                _pending.Remove(sourceId);
                _lastReply.Remove(sourceId);
            }
        }

        if (_pending.Count < MaxTrackedHints)
            return;

        foreach (var sourceId in _pending
                     .OrderBy(pair => pair.Value.SeenAt)
                     .Take(_pending.Count - MaxTrackedHints + 1)
                     .Select(pair => pair.Key)
                     .ToArray())
        {
            _pending.Remove(sourceId);
            _lastReply.Remove(sourceId);
        }
    }

    private static string ResolveHostname()
    {
        try
        {
            return Dns.GetHostName();
        }
        catch (SocketException)
        {
            return "baballonia";
        }
    }
}
