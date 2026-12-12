#requires -Version 7.0
param()
$ErrorActionPreference='Stop'
$taskRoot=Split-Path -Parent $PSScriptRoot
$taskProtocol=[IO.File]::ReadAllText((Join-Path $taskRoot 'src/BiliXbox/Services/RelayProtocol.cs'))
# Same vectors as relay/android/app/src/test/.../ProtocolTest.kt, so both ends agree.
$taskTests=@'
namespace BiliXbox.Services
{
    public static class RelayProtocolTests
    {
        private static int _checks;
        private static void Equal(string expected, string actual, string what)
        {
            if (expected != actual) throw new System.Exception("FAIL: " + what + " => " + actual + ", expected " + expected);
            ++_checks;
        }
        private static void True(bool value, string what)
        {
            if (!value) throw new System.Exception("FAIL: " + what);
            ++_checks;
        }
        public static string Run()
        {
            const string code = "123456", nonceR = "00112233445566778899aabbccddeeff", nonceD = "ffeeddccbbaa99887766554433221100";
            Equal("2d7f0414b5107a9980fdc157b9c65095f4d1bd32e4f066e62b7a512157ab1fbb", RelayProtocol.PairProof(code, nonceR, nonceD), "pair proof");
            var key = RelayProtocol.PairKey(code, nonceR, nonceD);
            Equal("54821b4db3a6d0547a3dcfa6f970717ab273d5d4ec6c03b6ba8e5bba6b6244fd", RelayProtocol.Hex(key), "pair key");
            Equal("c693208962bea85feaa2895c304ac20828799eaf673d2bc0ae57a4cd671aba50", RelayProtocol.RelayMac(key, nonceD, nonceR), "relay mac");
            Equal("90bd5971d94e19691540f23d913cf59d45221021cc7a712c823ff26d7f552ab7", RelayProtocol.DeviceMac(key, nonceR, nonceD), "device mac");
            True(RelayProtocol.Same("ab", "ab") && !RelayProtocol.Same("ab", "ac") && !RelayProtocol.Same("ab", null), "constant-time compare");
            True(RelayProtocol.Nonce().Length == 32 && RelayProtocol.Nonce() != RelayProtocol.Nonce(), "nonce");
            for (int i = 0; i < 200; ++i)
            {
                string pin = RelayProtocol.PairingCode();
                True(pin.Length == 6 && System.Text.RegularExpressions.Regex.IsMatch(pin, "^[0-9]{6}$"), "pairing code " + pin);
            }

            string notify = "NOTIFY * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nNT: urn:danmudeck:relay:1\r\nNTS: ssdp:alive\r\nX-DD-ID: abc123\r\n"
                + "X-DD-NAME: Pixel 8\r\nX-DD-PORT: 9959\r\nX-DD-TARGET: windows\r\nX-DD-PAIRING: 1\r\n\r\n";
            var a = RelayProtocol.ParseNotify(notify, "192.168.1.20");
            True(a != null && a.Id == "abc123" && a.Name == "Pixel 8" && a.Port == 9959 && a.Target == "windows" && a.Pairing && a.Address == "192.168.1.20", "parse notify");
            True(RelayProtocol.WantsPairing(a, "windows") && !RelayProtocol.WantsPairing(a, "xbox"), "pairing goes only to the chosen platform");
            var idle = RelayProtocol.ParseNotify(notify.Replace("X-DD-PAIRING: 1", "X-DD-PAIRING: 0").Replace("windows", "any"), "192.168.1.20");
            True(idle != null && !idle.Pairing && !RelayProtocol.WantsPairing(idle, "windows") && !RelayProtocol.WantsPairing(idle, "xbox"), "idle relay asks nobody to pair");
            True(RelayProtocol.ParseNotify(notify.Replace("urn:danmudeck:relay:1", "upnp:rootdevice"), "x") == null, "other SSDP types ignored");
            True(RelayProtocol.ParseNotify(notify.Replace("ssdp:alive", "ssdp:byebye"), "x") == null, "byebye ignored");
            True(RelayProtocol.ParseNotify(notify.Replace("X-DD-PORT: 9959", "X-DD-PORT: 99999"), "x") == null, "bad port rejected");
            True(RelayProtocol.ParseNotify(notify.Replace("X-DD-ID: abc123\r\n", ""), "x") == null, "missing id rejected");
            True(RelayProtocol.ParseNotify("M-SEARCH * HTTP/1.1\r\nST: ssdp:all\r\n\r\n", "x") == null, "M-SEARCH ignored");
            foreach (string ip in new[] { "192.168.1.8", "10.0.0.1", "172.16.0.1", "172.31.255.254" })
                True(RelayProtocol.IsLanAddress(ip), "manual LAN address " + ip);
            foreach (string ip in new[] { null, "", "192.168.1", "10.1", "10.0.0.01", "172.15.0.1", "172.32.0.1",
                "127.0.0.1", "0.0.0.0", "224.0.0.1", "8.8.8.8", "192.168.256.1", "192.168.1.-1", "192.168.1.8:9959",
                "192.168.1.8/dd", "192.168.1.8@localhost", "ws://10.0.0.1", "localhost", "::1", "10.0.0.1\0" })
                True(!RelayProtocol.IsLanAddress(ip), "reject manual address " + ip);
            True(RelayProtocol.RelayPort == 9959, "manual connects to the Relay v1 port");
            True(RelayProtocol.IsPairingIdentity("", "78f51b4dc3af418aab0cb4c61cbf9626"), "direct pair_begin supplies identity");
            True(RelayProtocol.IsPairingIdentity("abc123", "abc123"), "discovered identity matches");
            True(!RelayProtocol.IsPairingIdentity("abc123", "xyz"), "reject different identity");
            foreach (string id in new[] { null, "", " ", "name\r\n", new string('a', 65) })
                True(!RelayProtocol.IsPairingIdentity("", id), "invalid pair_begin identity");
            return "PASS: " + _checks + " relay protocol checks (HMAC, codes, discovery, manual IPv4, pairing identity).";
        }
    }
}
'@
$taskSource=$taskProtocol + $taskTests
Add-Type -TypeDefinition $taskSource -CompilerOptions '/langversion:7.3'
[BiliXbox.Services.RelayProtocolTests]::Run()
