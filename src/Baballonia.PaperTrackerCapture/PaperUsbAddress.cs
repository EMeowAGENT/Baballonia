using System.Globalization;
using PaperTracker.Protocol;

namespace Baballonia.PaperTrackerCapture;

public sealed record PaperUsbAddress(string? PortName, int Slot, int Light)
{
    public static PaperUsbAddress Parse(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            !uri.Scheme.Equals("paperusb", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException($"Not a local paperusb address: {address}", nameof(address));

        string path = Uri.UnescapeDataString(uri.AbsolutePath);
        int slot = path.ToLowerInvariant() switch
        {
            "/face" => 0,
            "/left" => 1,
            "/right" => 2,
            _ => -1,
        };
        string? port = null;
        if (slot < 0)
        {
            if (!path.StartsWith("/dev/tty", StringComparison.Ordinal) ||
                path.Contains("..", StringComparison.Ordinal) || path.Any(char.IsControl))
                throw new ArgumentException($"Unknown PaperTracker USB role or port: {path}", nameof(address));
            port = path;
            slot = 0; // Only used for metrics; the explicit port selects the hardware.
        }

        // Use the same requested brightness for face and both eyes by default.
        // Firmware may ignore this field (observed on H3-T1).
        int light = 50;
        bool hasLight = false;
        foreach (string parameter in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = parameter.Split('=', 2);
            if (hasLight || pair.Length != 2 || pair[0] != "light" ||
                !int.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out light) ||
                light is < 0 or > 100)
                throw new ArgumentException($"Invalid PaperTracker USB option: {parameter}", nameof(address));
            hasLight = true;
        }

        return new PaperUsbAddress(port, slot, light);
    }

    public string ResolvePort()
    {
        if (PortName is not null)
            return PortName;

        var matches = PaperUsbDevice.Discover().Where(device => device.Slot == Slot).ToArray();
        return matches.Length switch
        {
            1 => matches[0].PortName,
            0 => throw new IOException("PaperTracker USB device is not connected."),
            _ => throw new IOException("Multiple PaperTracker devices have this role; select an explicit serial port."),
        };
    }
}
