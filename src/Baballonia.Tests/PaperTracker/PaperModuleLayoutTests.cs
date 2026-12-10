using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Baballonia.Desktop;
using Baballonia.SDK;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PaperTracker.Protocol;
using PaperCapture = Baballonia.PaperTrackerCapture.PaperTrackerCapture;

namespace Baballonia.Tests.PaperTracker;

[TestClass]
public class PaperModuleLayoutTests
{
    private sealed class ModuleLayoutContext(string root) : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name)
        {
            string path = Path.Combine(root, name.Name + ".dll");
            if (File.Exists(path))
                return LoadFromAssemblyPath(path);

            // The ordinary test host has the plugin in its root directory. Do not
            // let fallback to that copy mask a dependency missing in the app layout.
            if (name.Name == "Baballonia.PaperTrackerCapture")
                throw new FileNotFoundException("Capture plugins exist only in Modules/.", path);

            return null;
        }
    }

    [TestMethod]
    public void Enumeration_DoesNotRequireCapturePluginInApplicationRoot()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("PaperTracker sysfs enumeration is Linux-specific.");
            return;
        }

        string root = Path.Combine(Path.GetTempPath(), "opencode", $"paper-modules-{Guid.NewGuid():N}");
        string modules = Path.Combine(root, "Modules");
        Directory.CreateDirectory(modules);
        var context = new ModuleLayoutContext(root);
        try
        {
            string desktop = typeof(DesktopDeviceEnumerator).Assembly.Location;
            string protocol = typeof(PaperUsbParser).Assembly.Location;
            string capture = typeof(PaperCapture).Assembly.Location;
            File.Copy(desktop, Path.Combine(root, Path.GetFileName(desktop)));
            File.Copy(protocol, Path.Combine(root, Path.GetFileName(protocol)));
            string pluginPath = Path.Combine(modules, Path.GetFileName(capture));
            File.Copy(capture, pluginPath);
            Assert.IsFalse(File.Exists(Path.Combine(root, Path.GetFileName(capture))));

            var assembly = context.LoadFromAssemblyPath(Path.Combine(root, Path.GetFileName(desktop)));
            var type = assembly.GetType(typeof(DesktopDeviceEnumerator).FullName!, throwOnError: true)!;
            var logger = typeof(NullLogger<>).MakeGenericType(type)
                .GetField("Instance")!.GetValue(null);
            var enumerator = Activator.CreateInstance(type, logger)!;

            // Enumerate BEFORE loading the plugin, just as the UI can at startup.
            var cameras = (Dictionary<string, string>)type.GetMethod("UpdateCameras")!
                .Invoke(enumerator, null)!;
            Assert.IsFalse(cameras.Values.Contains("error"),
                string.Join(Environment.NewLine, cameras.Keys));
            Assert.AreEqual("paperudp://0.0.0.0:45454/face", cameras["PaperTracker Face (UDP)"]);
            Assert.AreEqual("paperudp://0.0.0.0:45454/left", cameras["PaperTracker Left Eye (UDP)"]);
            Assert.AreEqual("paperudp://0.0.0.0:45454/right", cameras["PaperTracker Right Eye (UDP)"]);

            // The plugin must still expose both backends from Modules/. Construct
            // captures without starting them: this test never opens USB or UDP.
            var plugin = context.LoadFromAssemblyPath(pluginPath);
            var factories = plugin.GetExportedTypes()
                .Where(candidate => !candidate.IsAbstract && typeof(ICaptureFactory).IsAssignableFrom(candidate))
                .Select(candidate => (ICaptureFactory)Activator.CreateInstance(candidate, NullLoggerFactory.Instance)!)
                .ToArray();
            Assert.AreEqual(2, factories.Length);
            using var usb = factories.Single(factory => factory.GetProviderName() == "PaperTracker USB")
                .Create("paperusb:///face");
            using var udp = factories.Single(factory => factory.GetProviderName() == "PaperTracker UDP")
                .Create("paperudp://0.0.0.0:45454/face");
        }
        finally
        {
            context.Unload();
            Directory.Delete(root, true);
        }
    }
}
