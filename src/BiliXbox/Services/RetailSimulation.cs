using System;
using System.IO;
using Windows.Storage;

namespace BiliXbox.Services
{
    // Test builds only: LocalState\retail-sim.json makes this package behave
    // like the Store build on a retail Xbox, on a PC or a developer-mode
    // console (tools/Retail-Sandbox.ps1 writes it). Store builds ignore it.
    //   { "enabled": true, "platform": "xbox", "multicast": false, "listeners": false }
    //   platform   "xbox": run the Xbox relay path on a PC as well
    //   multicast  false: never receive SSDP (retail drops inbound multicast)
    //   listeners  false: start no local cast receiver (retail drops inbound TCP)
    //   scanOnStart true: start the relay pairing scan at launch (no UI step)
    internal static class RetailSimulation
    {
        internal const string FileName = "retail-sim.json";

        private static readonly Lazy<RetailSimulationOptions> State = new Lazy<RetailSimulationOptions>(Load);

        internal static bool Active => State.Value != null;
        internal static bool ForceXbox => Active && State.Value.Xbox;
        internal static bool BlockMulticast => Active && !State.Value.Multicast;
        internal static bool BlockListeners => Active && !State.Value.Listeners;
        internal static bool ScanOnStart => Active && State.Value.ScanOnStart;

        // null: simulation off.
        private static RetailSimulationOptions Load()
        {
            if (!AppVersionInfo.IsTestBuild) return null;
            try
            {
                string path = Path.Combine(ApplicationData.Current.LocalFolder.Path, FileName);
                if (!File.Exists(path)) return null;
                var options = RetailSimulationOptions.Parse(File.ReadAllText(path));
                PlaybackDiagnosticsLog.Record("retail-sim enabled=" + options.Enabled + " xbox=" + options.Xbox
                    + " multicast=" + options.Multicast + " listeners=" + options.Listeners + " scanOnStart=" + options.ScanOnStart);
                return options.Enabled ? options : null;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                PlaybackDiagnosticsLog.Record("retail-sim-invalid error=" + ex.GetType().Name);
                return null;
            }
        }
    }
}