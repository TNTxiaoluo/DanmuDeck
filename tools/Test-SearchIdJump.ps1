#requires -Version 7.0
param()
$ErrorActionPreference='Stop'
$taskRoot=Split-Path -Parent $PSScriptRoot
$taskParser=[IO.File]::ReadAllText((Join-Path $taskRoot 'src/BiliXbox/Services/SearchIdParser.cs'))
$taskTests=@'
namespace BiliXbox.Services
{
    public static class SearchIdJumpTests
    {
        private static int _checks;
        private static void Jump(string query, bool videoMode, string kind, string expected)
        {
            string k, bvid; long id;
            if (!SearchIdParser.TryParse(query, videoMode, out k, out bvid, out id)) throw new Exception("FAIL: no jump for '" + query + "'");
            string value = k == "bv" ? bvid : id.ToString();
            if (k != kind || value != expected) throw new Exception("FAIL: '" + query + "' => " + k + " " + value + ", expected " + kind + " " + expected);
            ++_checks;
        }
        private static void Keyword(string query, bool videoMode = true)
        {
            string k, bvid; long id;
            if (SearchIdParser.TryParse(query, videoMode, out k, out bvid, out id)) throw new Exception("FAIL: '" + query + "' jumped to " + k + " " + (bvid ?? id.ToString()));
            ++_checks;
        }
        public static string Run()
        {
            // a) the whole query is one id
            Jump("BV1xx411c7mD", false, "bv", "BV1xx411c7mD");
            Jump("  bv1xx411c7mD ", true, "bv", "BV1xx411c7mD");
            Jump("av170001", false, "av", "170001");
            Jump("AV170001", true, "av", "170001");
            Jump("ep800211", false, "ep", "800211");
            Jump("SS12548", false, "ss", "12548");
            Jump("md28229233", false, "md", "28229233");
            Jump("av100", false, "av", "100");
            // short whole ids are tried too (the app falls back to a keyword search if they do not resolve)
            Jump("av24", true, "av", "24"); Jump("AV1", true, "av", "1"); Jump("av12", false, "av", "12");
            Jump("md5", true, "md", "5"); Jump("ss2", false, "ss", "2"); Jump("ep12", false, "ep", "12");
            Keyword("av0123"); Keyword("av"); Keyword("av 24");
            // ids inside ordinary text are keywords
            Keyword("AV1 编码测试"); Keyword("某番 ep12"); Keyword("某番 ep800211"); Keyword("md5 校验");
            Keyword("av170001 合集"); Keyword("ss12548第二季", false);
            // b) bilibili.com / b23.tv links, any digit count
            Jump("https://www.bilibili.com/video/BV1xx411c7mD?p=2", false, "bv", "BV1xx411c7mD");
            Jump("看这个 www.bilibili.com/video/av12/ 好看", false, "av", "12");
            Jump("https://www.bilibili.com/bangumi/play/ep5", false, "ep", "5");
            Jump("https://www.bilibili.com/bangumi/play/ss12?from=search", false, "ss", "12");
            Jump("https://m.bilibili.com/bangumi/media/md28/", false, "md", "28");
            Jump("b23.tv/ep800211", false, "ep", "800211");
            Keyword("https://www.bilibili.com/read/cv123");
            Keyword("https://b23.tv/AbC12xY");
            Keyword("https://example.com/video/av170001");
            // c) a full BV id anywhere opens only in video search
            Jump("求出处 BV1xx411c7mD 谢谢", true, "bv", "BV1xx411c7mD");
            Keyword("求出处 BV1xx411c7mD 谢谢", false);
            Keyword("BV1xx411c7mDX");
            Keyword(""); Keyword("   "); Keyword("原神");
            return "PASS: " + _checks + " search id jump checks (whole id, links, BV in video search, keywords).";
        }
    }
}
'@
$taskSource="using System;`n" + [regex]::Replace($taskParser,'(?m)^using System;\r?\n','') + $taskTests
Add-Type -TypeDefinition $taskSource -CompilerOptions '/langversion:7.3'
[BiliXbox.Services.SearchIdJumpTests]::Run()
