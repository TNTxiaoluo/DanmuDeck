#requires -Version 7.0
param()
$ErrorActionPreference = 'Stop'
$taskRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
# retail-sim.json parsing (the app side) and the sandbox script's offline checks.
$taskSource = [IO.File]::ReadAllText((Join-Path $taskRoot 'src\BiliXbox\Services\RetailSimulationOptions.cs')) + @'
namespace BiliXbox.Services
{
    public static class RetailSimulationTests
    {
        private static int _checks;
        private static void True(bool value, string what)
        {
            if (!value) throw new System.Exception("FAIL: " + what);
            ++_checks;
        }
        public static string Run()
        {
            var o = RetailSimulationOptions.Parse("{}");
            True(o.Enabled && o.Xbox && !o.Multicast && !o.Listeners, "empty file means full retail");
            o = RetailSimulationOptions.Parse("{\"enabled\":true,\"platform\":\"xbox\",\"multicast\":false,\"listeners\":false}");
            True(o.Enabled && o.Xbox && !o.Multicast && !o.Listeners, "script output");
            o = RetailSimulationOptions.Parse("{\"multicast\":true,\"listeners\":true}");
            True(o.Multicast && o.Listeners && !o.ScanOnStart, "allow switches");
            True(RetailSimulationOptions.Parse("{\"scanOnStart\":true}").ScanOnStart, "scanOnStart");
            o = RetailSimulationOptions.Parse("{\"platform\":\"Windows\"}");
            True(!o.Xbox, "platform windows keeps the PC path");
            o = RetailSimulationOptions.Parse("{\"enabled\":false}");
            True(!o.Enabled, "enabled false");
            foreach (string bad in new[] { "", "not json", "{\"multicast\":\"maybe\"}", "[1]" })
            {
                bool threw = false;
                try { RetailSimulationOptions.Parse(bad); } catch (System.Exception) { threw = true; }
                True(threw, "broken file rejected: " + bad);
            }
            return "PASS: " + _checks + " retail-sim.json checks.";
        }
    }
}
'@
$taskReferences = @((Get-ChildItem -LiteralPath (Join-Path $PSHOME 'ref') -Filter '*.dll').FullName + [Newtonsoft.Json.JsonConvert].Assembly.Location)
Add-Type -TypeDefinition $taskSource -ReferencedAssemblies $taskReferences -CompilerOptions '/langversion:7.3', '/nowarn:1701'
[BiliXbox.Services.RetailSimulationTests]::Run()
& (Join-Path $PSScriptRoot 'Retail-Sandbox.ps1') SelfTest
