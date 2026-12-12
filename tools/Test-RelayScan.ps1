#requires -Version 7.0
param()
$ErrorActionPreference='Stop'
$taskRoot=Split-Path -Parent $PSScriptRoot
$taskProtocol=[IO.File]::ReadAllText((Join-Path $taskRoot 'src/BiliXbox/Services/RelayProtocol.cs'))
# Subnet sweep plan and hello-reply parsing used by RelayLink's LAN scan.
$taskTests=@'
namespace BiliXbox.Services
{
    public static class RelayScanTests
    {
        private static int _checks;
        private static void Equal(object expected, object actual, string what)
        {
            if (!object.Equals(expected, actual)) throw new System.Exception("FAIL: " + what + " => " + actual + ", expected " + expected);
            ++_checks;
        }
        private static void True(bool value, string what)
        {
            if (!value) throw new System.Exception("FAIL: " + what);
            ++_checks;
        }
        public static string Run()
        {
            // /24: 253 hosts, own address skipped, network and broadcast excluded.
            var hosts = RelayProtocol.ScanHosts("192.168.1.7", 24);
            Equal(253, hosts.Count, "/24 host count");
            Equal("192.168.1.1", hosts[0], "/24 first");
            Equal("192.168.1.254", hosts[hosts.Count - 1], "/24 last");
            True(!hosts.Contains("192.168.1.7") && !hosts.Contains("192.168.1.0") && !hosts.Contains("192.168.1.255"), "/24 skips self, network, broadcast");
            True(hosts.Contains("192.168.1.8"), "/24 includes the relay");

            // /22: whole subnet (1021 others), own /24 first.
            hosts = RelayProtocol.ScanHosts("10.0.5.20", 22);
            Equal(1021, hosts.Count, "/22 host count");
            Equal("10.0.5.0", hosts[0], "/22 starts in own /24");
            Equal("10.0.5.255", hosts[254], "/22 own /24 ends at .255 inside the /22");
            Equal("10.0.4.1", hosts[255], "/22 then the rest from the start");
            True(!hosts.Contains("10.0.4.0") && !hosts.Contains("10.0.7.255") && !hosts.Contains("10.0.5.20"), "/22 skips network, broadcast, self");
            True(hosts.Contains("10.0.7.254"), "/22 includes last host");

            // Shorter than /22: only the own /24.
            hosts = RelayProtocol.ScanHosts("10.1.2.3", 8);
            Equal(253, hosts.Count, "/8 cut to own /24");
            True(hosts.Contains("10.1.2.1") && hosts.Contains("10.1.2.254") && !hosts.Contains("10.1.2.3") && !hosts.Contains("10.1.3.1"), "/8 own /24 only");
            hosts = RelayProtocol.ScanHosts("172.20.9.9", 16);
            True(hosts.Count == 253 && hosts.TrueForAll(h => h.StartsWith("172.20.9.")), "/16 own /24 only");

            // Small subnets.
            hosts = RelayProtocol.ScanHosts("192.168.0.130", 25);
            Equal(125, hosts.Count, "/25 host count");
            Equal("192.168.0.129", hosts[0], "/25 first");
            Equal("192.168.0.254", hosts[hosts.Count - 1], "/25 last");
            hosts = RelayProtocol.ScanHosts("192.168.0.2", 30);
            Equal(1, hosts.Count, "/30 one other host");
            Equal("192.168.0.1", hosts[0], "/30 other host");
            Equal(0, RelayProtocol.ScanHosts("192.168.0.2", 31).Count, "/31 nothing");
            Equal(0, RelayProtocol.ScanHosts("192.168.0.2", 32).Count, "/32 nothing");

            // Never sweep public, loopback or malformed addresses.
            foreach (string bad in new[] { null, "", "8.8.8.8", "127.0.0.1", "169.254.3.4", "192.168.1", "192.168.1.300", "fe80::1" })
                Equal(0, RelayProtocol.ScanHosts(bad, 24).Count, "no sweep for " + bad);
            Equal(0, RelayProtocol.ScanHosts("192.168.1.7", -1).Count, "bad prefix");
            Equal(0, RelayProtocol.ScanHosts("192.168.1.7", 33).Count, "bad prefix 33");
            True(RelayProtocol.ScanHosts("10.0.0.1", 22).Count <= RelayProtocol.ScanMaxHosts, "host cap");

            // IPv4 round trip.
            uint v;
            True(RelayProtocol.TryParseIPv4("192.168.1.8", out v) && v == 0xC0A80108u, "parse");
            Equal("192.168.1.8", RelayProtocol.FormatIPv4(0xC0A80108u), "format");
            True(!RelayProtocol.TryParseIPv4("192.168.01.8", out v), "leading zero rejected");

            // Reply to hello: relay waiting to pair, paired relay, idle relay, other.
            Equal(RelayProtocol.ScanReply.Pairing, RelayProtocol.ClassifyHelloReply("pair_begin"), "pair_begin");
            Equal(RelayProtocol.ScanReply.Challenge, RelayProtocol.ClassifyHelloReply("challenge"), "challenge");
            Equal(RelayProtocol.ScanReply.Idle, RelayProtocol.ClassifyHelloReply("unpaired"), "unpaired");
            foreach (string other in new[] { null, "", "pong", "authed", "PAIR_BEGIN" })
                Equal(RelayProtocol.ScanReply.None, RelayProtocol.ClassifyHelloReply(other), "other reply " + other);

            // A sweep of the largest plan fits the 10 s budget at the configured parallelism.
            double seconds = System.Math.Ceiling(253.0 / RelayProtocol.ScanConcurrency) * RelayProtocol.ScanConnectTimeoutMs / 1000.0;
            True(seconds <= 10, "/24 worst case " + seconds + " s");
            return "PASS: " + _checks + " relay scan checks (subnet plan, IPv4 parsing, hello replies, time budget).";
        }
    }
}
'@
$taskSource=$taskProtocol + $taskTests
Add-Type -TypeDefinition $taskSource -CompilerOptions '/langversion:7.3'
[BiliXbox.Services.RelayScanTests]::Run()
