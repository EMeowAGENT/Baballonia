using Baballonia.SDK;
using Microsoft.Extensions.Logging;

namespace Baballonia.PaperTrackerCapture;

public sealed class PaperUsbCaptureFactory(ILoggerFactory loggerFactory) : ICaptureFactory
{
    public Capture Create(string address) =>
        new PaperTrackerCapture(address, loggerFactory.CreateLogger<PaperTrackerCapture>());

    public bool CanConnect(string address) =>
        address.StartsWith("paperusb://", StringComparison.OrdinalIgnoreCase);

    public string GetProviderName() => "PaperTracker USB";
}
