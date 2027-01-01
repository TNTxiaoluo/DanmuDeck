#requires -Version 7.0
# Offline checks of the production 画面旋转 geometry. Rendering itself needs a device.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$source = "using System;`nusing System.Numerics;`n"
foreach ($file in @('src/BiliXbox/Models/VideoRotation.cs', 'tools/tests/VideoRotation.Tests.cs')) {
    $source += [regex]::Replace([IO.File]::ReadAllText((Join-Path $root $file)), '(?m)^using [^;]+;\r?\n', '')
}
Add-Type -TypeDefinition $source -CompilerOptions '/langversion:7.3'
[BiliXbox.VideoRotationTests.Tests]::Run()
