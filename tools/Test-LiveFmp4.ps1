#requires -Version 7.0
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$source = [IO.File]::ReadAllText((Join-Path $root 'src/BiliXbox/Services/LiveHlsPlaylist.cs'))
$source += "`n" + [IO.File]::ReadAllText((Join-Path $root 'src/BiliXbox/Services/LiveFmp4Buffer.cs'))
$source += "`n" + [IO.File]::ReadAllText((Join-Path $root 'src/BiliXbox/Services/LiveFmp4Patcher.cs'))
$source += "`n" + [IO.File]::ReadAllText((Join-Path $root 'src/BiliXbox/Services/LiveAudioLayout.cs'))
$source += "`n" + [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'tests/LiveFmp4.Tests.cs'))
$source += "`n" + [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'tests/LiveFmp4Patcher.Tests.cs'))
$source += "`n" + [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'tests/LiveAudioLayout.Tests.cs'))
Add-Type -TypeDefinition $source -CompilerOptions '/langversion:7.3', '/nowarn:0067'
[BiliXbox.LiveFmp4Tests.Tests]::Run()
[BiliXbox.LiveFmp4Tests.PatcherTests]::Run()
[BiliXbox.LiveFmp4Tests.TimelineTests]::Run()
[BiliXbox.LiveFmp4Tests.AudioLayoutTests]::Run()
[BiliXbox.LiveFmp4Tests.InbandTests]::Run()
