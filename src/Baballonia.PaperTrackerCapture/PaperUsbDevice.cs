namespace Baballonia.PaperTrackerCapture;

public sealed record PaperUsbDevice(string PortName, int Slot)
{
    public string Role => Slot switch { 0 => "face", 1 => "left", _ => "right" };
    public string DisplayName => Slot switch
    {
        0 => "PaperTracker Face (USB)",
        1 => "PaperTracker Left Eye (USB)",
        _ => "PaperTracker Right Eye (USB)",
    };

    /// <summary>Read sysfs only: enumeration never opens or probes a serial port.</summary>
    public static IReadOnlyList<PaperUsbDevice> Discover(
        string sysClassTty = "/sys/class/tty", string devRoot = "/dev")
    {
        var devices = new List<PaperUsbDevice>();
        if (!Directory.Exists(sysClassTty))
            return devices;

        foreach (var entry in Directory.EnumerateDirectories(sysClassTty, "ttyACM*").Order())
        {
            try
            {
                // Resolve the class symlink BEFORE the relative "device" link.
                // Resolving /sys/class/tty/ttyACM*/device directly would apply its
                // ../../../ target to /sys/class/tty rather than the physical tty.
                var tty = new DirectoryInfo(entry);
                tty = tty.ResolveLinkTarget(true) as DirectoryInfo ?? tty;
                var parent = new DirectoryInfo(Path.Combine(tty.FullName, "device"))
                    .ResolveLinkTarget(true) as DirectoryInfo;
                while (parent is not null)
                {
                    string vendorFile = Path.Combine(parent.FullName, "idVendor");
                    if (File.Exists(vendorFile))
                    {
                        string vendor = File.ReadAllText(vendorFile).Trim();
                        string product = File.ReadAllText(Path.Combine(parent.FullName, "idProduct")).Trim();
                        int slot = product.ToLowerInvariant() switch
                        {
                            "0001" => 0,
                            "0002" => 1,
                            "0003" => 2,
                            _ => -1,
                        };
                        if (vendor.Equals("0425", StringComparison.OrdinalIgnoreCase) && slot >= 0)
                            devices.Add(new PaperUsbDevice(Path.Combine(devRoot, Path.GetFileName(entry)), slot));
                        break;
                    }

                    parent = parent.Parent;
                }
            }
            catch (IOException)
            {
                // Devices can disappear between reading the directory and its attributes.
            }
            catch (UnauthorizedAccessException)
            {
                // Leave other readable devices available.
            }
        }

        return devices;
    }
}
