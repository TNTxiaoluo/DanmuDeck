using Newtonsoft.Json.Linq;

namespace BiliXbox.Services
{
    // retail-sim.json, kept free of WinRT so tools/Test-RetailSandbox.ps1 can
    // check it on the desktop. See RetailSimulation.
    internal sealed class RetailSimulationOptions
    {
        internal bool Enabled { get; private set; }
        internal bool Xbox { get; private set; } = true;
        internal bool Multicast { get; private set; }
        internal bool Listeners { get; private set; }
        // Start the pairing scan at launch, as if the settings page were open,
        // so tools/Retail-Sandbox.ps1 Run needs no UI step on the console.
        internal bool ScanOnStart { get; private set; }

        // Missing keys take the retail defaults. A broken file throws before
        // Enabled is set, so a typo never changes a normal test build.
        internal static RetailSimulationOptions Parse(string json)
        {
            var o = JObject.Parse(json);
            return new RetailSimulationOptions
            {
                Xbox = !string.Equals(o.Value<string>("platform") ?? "xbox", "windows", System.StringComparison.OrdinalIgnoreCase),
                Multicast = o.Value<bool?>("multicast") ?? false,
                Listeners = o.Value<bool?>("listeners") ?? false,
                ScanOnStart = o.Value<bool?>("scanOnStart") ?? false,
                Enabled = o.Value<bool?>("enabled") ?? true
            };
        }
    }
}