#requires -Version 7.0
# Offline checks of the production 画面旋转 geometry. Rendering itself needs a device.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$source = "using System;`nusing System.Numerics;`n"
foreach ($file in @('src/BiliXbox/Models/VideoRotation.cs', 'tools/tests/VideoRotation.Tests.cs')) {
    $source += [regex]::Replace([IO.File]::ReadAllText((Join-Path $root $file)), '(?m)^using [^;]+;\r?\n', '')
}
# Controller movement along the icon row, with focus and controls substituted.
$page = [IO.File]::ReadAllText((Join-Path $root 'src/BiliXbox/MainPage.VideoRotation.cs'))
$methods = foreach ($name in @('MoveVideoRotationFocus', 'IsVideoRotationRowStop')) {
    $method = [regex]::Match($page, '(?s)        private bool ' + $name + '\(.*?\r?\n        \}')
    if (-not $method.Success) { throw "Production method not found: $name" }
    $method.Value
}
$source = "using System.Collections.Generic;`n" + $source.Replace('/* ROW_METHODS */', ($methods -join "`n"))
Add-Type -TypeDefinition $source -CompilerOptions '/langversion:7.3'
[BiliXbox.VideoRotationTests.Tests]::Run()
