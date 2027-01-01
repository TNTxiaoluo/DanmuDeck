#requires -Version 7.0
# Offline checks of the production 画面旋转 / 画面比例 / 镜像翻转 geometry, the
# option rows and the 定时关闭 countdown. Rendering itself needs a device.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$source = "using System;`nusing System.Collections.Generic;`nusing System.Globalization;`nusing System.Numerics;`nusing Windows.UI.Xaml.Controls;`nusing BiliXbox.Controls;`n"
foreach ($file in @('src/BiliXbox/Models/VideoRotation.cs', 'src/BiliXbox/Models/SleepTimerState.cs', 'src/BiliXbox/Controls/OptionRow.cs', 'tools/tests/VideoRotation.Tests.cs')) {
    $source += [regex]::Replace([IO.File]::ReadAllText((Join-Path $root $file)), '(?m)^using [^;]+;\r?\n', '')
}
Add-Type -TypeDefinition $source -CompilerOptions '/langversion:7.3'
[BiliXbox.VideoRotationTests.Tests]::Run()
