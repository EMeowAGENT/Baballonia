using System.Diagnostics;
using System.IO.Ports;
using Microsoft.Extensions.Logging;
using PaperTracker.Protocol;

namespace Baballonia.PaperTrackerCapture;

/// <summary>
/// Owns one CDC serial port. Reads and wake retries are bounded; decoding stays
/// on the capture's existing newest-frame worker. No reset/firmware commands.
/// </summary>
internal sealed class PaperUsbSession : IDisposable
{
    private readonly PaperUsbAddress _address;
    private readonly ILogger _logger;
    private readonly Action<PaperFrame> _onFrame;
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _thread;
    private int _disposed;

    public PaperUsbSession(PaperUsbAddress address, ILogger logger, Action<PaperFrame> onFrame)
    {
        _address = address;
        _logger = logger;
        _onFrame = onFrame;
        SerialPort? port = null;
        try
        {
            // Fail immediately for a missing/busy/inaccessible initial device.
            port = Open();
            _thread = new Thread(() => Run(port)) { IsBackground = true, Name = "PaperTrackerUSB" };
            _thread.Start();
        }
        catch
        {
            port?.Dispose();
            _cts.Dispose();
            throw;
        }
    }

    private SerialPort Open()
    {
        var port = new SerialPort(_address.ResolvePort(), 921600)
        {
            ReadTimeout = 200,
            WriteTimeout = 500,
            DtrEnable = false,
            RtsEnable = false,
        };
        try
        {
            port.Open();
            _logger.LogInformation("PaperTracker USB opened {Port}, requested light={Light}",
                port.PortName, _address.Light);
            return port;
        }
        catch
        {
            port.Dispose();
            throw;
        }
    }

    private void Run(SerialPort? port)
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    port ??= Open();
                    Receive(port);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    if (!_cts.IsCancellationRequested)
                        _logger.LogWarning(ex, "PaperTracker USB disconnected or stalled; retrying");
                }
                finally
                {
                    port?.Dispose();
                    port = null;
                }

                if (_cts.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(1)))
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PaperTracker USB receive worker stopped");
        }
        finally
        {
            port?.Dispose();
            _cts.Dispose();
        }
    }

    private void Receive(SerialPort port)
    {
        var parser = new PaperUsbParser();
        var buffer = new byte[32 * 1024];
        var clock = Stopwatch.StartNew();
        var lastFrame = TimeSpan.Zero;
        var nextWake = TimeSpan.FromMilliseconds(500);
        string? lastMetadata = null;
        ushort sequence = 0;
        Action<PaperUsbFrame> deliver = frame =>
        {
            lastFrame = clock.Elapsed;
            if (frame.Metadata != lastMetadata)
            {
                lastMetadata = frame.Metadata;
                _logger.LogInformation("PaperTracker USB {Port}: {Metadata}", port.PortName, frame.Metadata);
            }
            _onFrame(new PaperFrame(frame.Jpeg, sequence++, DateTimeOffset.UtcNow));
        };

        while (!_cts.IsCancellationRequested)
        {
            // Opening can emit TINYUSB_CDC_INIT_OK before commands are accepted.
            // Repeat the confirmed wake periodically, including after startup.
            if (clock.Elapsed >= nextWake)
            {
                try
                {
                    port.Write($"WAKE,L={_address.Light},F=40\r\n");
                }
                catch (TimeoutException)
                {
                    _logger.LogDebug("PaperTracker USB wake timed out on {Port}", port.PortName);
                }
                nextWake = clock.Elapsed + TimeSpan.FromSeconds(1);
            }

            try
            {
                int count = port.Read(buffer, 0, buffer.Length);
                if (count > 0)
                    parser.Feed(buffer.AsSpan(0, count), deliver);
            }
            catch (TimeoutException)
            {
                // Bounded reads allow stopping even when the camera sends nothing.
                // Drop incomplete/corrupt frames after a quiet interval.
                parser.Reset();
            }

            if (clock.Elapsed - lastFrame > TimeSpan.FromSeconds(10))
                throw new IOException($"No valid PaperTracker USB frames from {port.PortName} for 10 seconds.");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { /* Worker has already exited. */ }
        if (Thread.CurrentThread != _thread && !_thread.Join(TimeSpan.FromSeconds(2)))
            _logger.LogWarning("PaperTracker USB reader did not stop within two seconds");
    }
}
