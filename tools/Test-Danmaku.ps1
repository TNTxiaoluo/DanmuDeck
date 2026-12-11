#requires -Version 7.0
<#
.SYNOPSIS
Runs production DanmakuOverlay logic against small UI stubs, without the Windows SDK.
.DESCRIPTION
Compiles the actual control and API models with Add-Type. The tests cover timeline
selection, paused coordinates, lane collisions, bounded input, and cleanup. The
stubs do not validate UWP APIs, XAML, rendering frames, or Xbox behavior.
Use a fresh PowerShell process for each run because Add-Type types cannot unload.
.EXAMPLE
pwsh -NoProfile -File .\tools\Test-Danmaku.ps1
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-True {
    param([bool] $Condition, [string] $Message)
    if (-not $Condition) { throw $Message }
}

function New-ItemData {
    param([double] $Time, [string] $Text, [int] $Mode = 1)
    $item = [BiliXbox.Models.DanmakuItem]::new()
    $item.Time = $Time
    $item.Text = $Text
    $item.Mode = $Mode
    return $item
}

function New-Surface {
    $surface = [BiliXbox.Controls.DanmakuOverlay]::new()
    $surface.SetViewport(1280, 720)
    $surface.RaiseLoaded()
    return $surface
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$controlPath = Join-Path $repoRoot 'src\BiliXbox\Controls\DanmakuOverlay.cs'
$modelsPath = Join-Path $repoRoot 'src\BiliXbox\Models\ApiModels.cs'
$stubsPath = Join-Path $PSScriptRoot 'tests\DanmakuOverlay.Stubs.cs'
if ('BiliXbox.Controls.DanmakuOverlay' -as [type]) {
    throw 'DanmakuOverlay is already loaded. Run this script in a fresh pwsh process.'
}
$paths = @($controlPath, $modelsPath, $stubsPath,
    (Join-Path $repoRoot 'src\BiliXbox\Models\DanmakuSettings.cs'),
    (Join-Path $repoRoot 'src\BiliXbox\Models\DanmakuBlockRule.cs'),
    (Join-Path $repoRoot 'src\BiliXbox\Controls\DanmakuFilter.cs'))
Add-Type -Path $paths -CompilerOptions '/langversion:7.3'

$surface = New-Surface
try {
    $original = New-ItemData 0 ('initial ' + [char]::ConvertFromUtf32(0x1F3AE))
    $future = New-ItemData 100 'destination'
    $invalid = New-ItemData ([double]::NaN) 'invalid'
    $blank = New-ItemData 0 '   '
    $surface.Load([BiliXbox.Models.DanmakuItem[]]@($future, $invalid, $blank, $original))
    $surface.Update([TimeSpan]::Zero, $false)
    Assert-True ($surface.Children.Count -eq 1) 'Initial/unsorted timeline or invalid input filtering failed.'
    Assert-True ($surface.Children[0].Text -eq $original.Text) 'Unicode message changed.'
    Assert-True (-not $surface.IsHitTestVisible) 'Overlay can intercept player input.'

    $surface.Update([TimeSpan]::FromSeconds(0.5), $false)
    $pausedLeft = $surface.Children[0].Left
    $surface.Update([TimeSpan]::FromSeconds(0.5), $false)
    Assert-True ($surface.Children[0].Left -eq $pausedLeft) 'A paused message moved.'

    $surface.Update([TimeSpan]::FromSeconds(100), $false)
    Assert-True ($surface.Children.Count -eq 1 -and $surface.Children[0].Text -eq 'destination') 'Forward seek replayed old messages or missed the destination.'
    $surface.Update([TimeSpan]::Zero, $false)
    Assert-True ($surface.Children.Count -eq 1 -and $surface.Children[0].Text -eq $original.Text) 'Reverse seek did not reset the timeline cursor.'
    $surface.Update([TimeSpan]::FromSeconds(2), $false)
    $surface.Add((New-ItemData 2 'posted'))
    $surface.Update([TimeSpan]::FromSeconds(2), $false)
    Assert-True ($surface.Children.Count -eq 1 -and $surface.Children[0].Text -eq 'posted') 'Add failed or a posted message was displayed twice.'
    $surface.Reset()
    Assert-True ($surface.Children.Count -eq 0) 'Reset left visible messages behind.'
    Write-Host 'PASS: sorting, invalid input, Unicode, paused coordinates, seeks, Add, and Reset.'
}
finally { $surface.Dispose() }

$surface = New-Surface
try {
    $items = [System.Collections.Generic.List[BiliXbox.Models.DanmakuItem]]::new()
    for ($i = 0; $i -lt 500; $i++) { $items.Add((New-ItemData 0 ('first-' + $i))) }
    $surface.Load($items)
    $surface.Update([TimeSpan]::Zero, $false)
    $initialCount = $surface.Children.Count
    Assert-True ($initialCount -gt 0 -and $initialCount -le 12) 'Dense scrolling input exceeded the per-frame admission budget.'
    $occupiedRows = @($surface.Children | ForEach-Object { $_.Top } | Sort-Object -Unique)
    Assert-True ($occupiedRows.Count -eq $initialCount) 'Simultaneous messages collided in one scrolling lane.'

    # More than twelve rows are now allowed: fill the initially unused rows
    # before testing a blocked entrance, rather than mistaking valid admission
    # into a free row for overlap with an occupied one.
    for ($i = $initialCount; $i -lt 64; $i++) {
        $beforeFill = $surface.Children.Count
        $surface.Add((New-ItemData 0 ('fill-unused-' + $i)))
        if ($surface.Children.Count -eq $beforeFill) { break }
    }
    Assert-True ($surface.Children.Count -gt $initialCount) 'The complete scrolling area was still limited to twelve rows.'

    $surface.Add((New-ItemData 0.1 'too-close'))
    $surface.Add((New-ItemData 2 'following'))
    for ($step = 1; $step -le 20; $step++) {
        $surface.Update([TimeSpan]::FromSeconds($step / 10.0), $false)
    }
    Assert-True (@($surface.Children | Where-Object { $_.Text -eq 'too-close' }).Count -eq 0) 'An unsafe entrance gap allowed a collision.'
    Assert-True (@($surface.Children | Where-Object { $_.Text -eq 'following' }).Count -eq 1) 'A later message could not reuse a safely cleared entrance.'
    foreach ($row in @($surface.Children | Group-Object Top)) {
        $messages = @($row.Group | Sort-Object Left)
        for ($i = 1; $i -lt $messages.Count; $i++) {
            $priorRight = $messages[$i - 1].Left + $messages[$i - 1].DesiredSize.Width
            Assert-True ($priorRight -le $messages[$i].Left) 'Scrolling messages overlap in one lane.'
        }
    }
    Write-Host 'PASS: 500-message flood, lane limits, safe entrance gaps, and later lane reuse.'
}
finally { $surface.Dispose() }

$surface = New-Surface
try {
    $surface.Load([BiliXbox.Models.DanmakuItem[]]@(
        (New-ItemData 0 'top' 5), (New-ItemData 0 'bottom' 4), (New-ItemData 0 'scroll' 1)))
    $surface.Update([TimeSpan]::Zero, $false)
    Assert-True ($surface.Children.Count -eq 3) 'A basic danmaku mode did not render.'
    $top = @($surface.Children | Where-Object { $_.Text -eq 'top' })[0]
    $bottom = @($surface.Children | Where-Object { $_.Text -eq 'bottom' })[0]
    $scroll = @($surface.Children | Where-Object { $_.Text -eq 'scroll' })[0]
    Assert-True ($top.Top -eq $scroll.Top -and $bottom.Top -gt $top.Top) 'Fixed messages still reserved rows from the scrolling area.'
    Assert-True ([Windows.UI.Xaml.Controls.Canvas]::GetZIndex($top) -gt [Windows.UI.Xaml.Controls.Canvas]::GetZIndex($scroll) -and
        [Windows.UI.Xaml.Controls.Canvas]::GetZIndex($bottom) -gt [Windows.UI.Xaml.Controls.Canvas]::GetZIndex($scroll)) 'Fixed messages did not render above the scrolling layer.'
    for ($step = 1; $step -le 10; $step++) {
        $surface.Update([TimeSpan]::FromSeconds($step / 2.0), $false)
    }
    Assert-True ($surface.Children.Count -eq 1 -and $surface.Children[0].Text -eq 'scroll') 'Expired fixed messages were retained or scrolling messages expired early.'

    $surface.Reset()
    $emoji = [char]::ConvertFromUtf32(0x1F3AE)
    $longText = '  ' + ($emoji * 300) + "`n"
    $surface.Load([BiliXbox.Models.DanmakuItem[]]@((New-ItemData 0 $longText)))
    $surface.Update([TimeSpan]::Zero, $false)
    $bounded = $surface.Children[0].Text
    Assert-True ($bounded.Length -le 256) 'Message text exceeded its UTF-16 bound.'
    Assert-True (-not [char]::IsHighSurrogate($bounded[$bounded.Length - 1])) 'Text truncation split a Unicode surrogate pair.'

    $surface.Visibility = [Windows.UI.Xaml.Visibility]::Collapsed
    $surface.Update([TimeSpan]::FromSeconds(0.5), $false)
    Assert-True ($surface.Children.Count -eq 0) 'Hidden overlay retained visible messages.'
    $surface.Visibility = [Windows.UI.Xaml.Visibility]::Visible
    $surface.Update([TimeSpan]::FromSeconds(0.5), $true)
    Assert-True ([Windows.UI.Xaml.Media.CompositionTarget]::SubscriberCount -eq 1) 'Playing overlay did not attach to rendering frames.'
    $surface.Update([TimeSpan]::FromSeconds(0.5), $false)
    Assert-True ([Windows.UI.Xaml.Media.CompositionTarget]::SubscriberCount -eq 0) 'Paused overlay retained its frame handler.'
    $surface.Update([TimeSpan]::FromSeconds(0.5), $true)
    $surface.RaiseUnloaded()
    Assert-True ([Windows.UI.Xaml.Media.CompositionTarget]::SubscriberCount -eq 0 -and $surface.Children.Count -eq 0) 'Unloaded overlay did not stop/clear its frame handler and visuals.'
    $surface.Dispose()
    $surface.RaiseLoaded()
    [Windows.UI.Xaml.Media.CompositionTarget]::Pulse()
    Assert-True ([Windows.UI.Xaml.Media.CompositionTarget]::SubscriberCount -eq 0 -and $surface.Children.Count -eq 0) 'Dispose left an active rendering or Loaded handler.'
    Write-Host 'PASS: three modes, expiry, bounded Unicode, visibility, frame lifecycle, unload, and disposal.'
}
finally { $surface.Dispose() }

$surface = New-Surface
try {
    $surface.Load([BiliXbox.Models.DanmakuItem[]]@((New-ItemData 0 'smooth')))
    $surface.Update([TimeSpan]::Zero, $true)
    $message = $surface.Children[0]
    Start-Sleep -Milliseconds 60
    [Windows.UI.Xaml.Media.CompositionTarget]::Pulse()
    $beforeSample = $message.Left
    Assert-True ($beforeSample -lt 1280) 'Rendering frames did not advance a playing message.'
    $surface.Update([TimeSpan]::Zero, $true)
    Assert-True ($message.Left -le $beforeSample) 'A repeated media-position sample pulled a message backwards.'
    Start-Sleep -Milliseconds 30
    [Windows.UI.Xaml.Media.CompositionTarget]::Pulse()
    Assert-True ($message.Left -lt $beforeSample) 'A repeated media sample stopped interpolation prematurely.'
    Assert-True ($message.LeftLayoutWrites -eq 1) 'Animation changed Canvas layout instead of the render transform.'
    Start-Sleep -Milliseconds 300
    [Windows.UI.Xaml.Media.CompositionTarget]::Pulse()
    $stalledLeft = $message.Left
    Start-Sleep -Milliseconds 30
    [Windows.UI.Xaml.Media.CompositionTarget]::Pulse()
    Assert-True ($message.Left -eq $stalledLeft) 'Comments ran ahead indefinitely after media samples stalled.'
    $surface.Update([TimeSpan]::FromSeconds(0.1), $false)
    $bufferedLeft = $message.Left
    Start-Sleep -Milliseconds 30
    [Windows.UI.Xaml.Media.CompositionTarget]::Pulse()
    $surface.Update([TimeSpan]::FromSeconds(0.1), $false)
    Assert-True ($message.Left -eq $bufferedLeft) 'A buffering/paused frame moved.'
    Assert-True ([Windows.UI.Xaml.Media.CompositionTarget]::SubscriberCount -eq 0) 'Buffering retained a rendering handler.'
    $surface.Update([TimeSpan]::FromSeconds(0.1), $true)
    Start-Sleep -Milliseconds 30
    [Windows.UI.Xaml.Media.CompositionTarget]::Pulse()
    Assert-True ($message.Left -lt $bufferedLeft) 'Playback did not resume after buffering.'
    Write-Host 'PASS: repeated positions never reverse motion, frames avoid layout, stalled samples freeze, and buffering resumes.'
}
finally { $surface.Dispose() }

$fontSizes = @()
$normalSpeed = New-Surface
$temporarySpeed = New-Surface
try {
    $fixture = [BiliXbox.Models.DanmakuItem[]]@((New-ItemData 0 'scrolling'), (New-ItemData 0 'fixed' 5), (New-ItemData 20 'seek destination'))
    $normalSpeed.Load($fixture)
    $temporarySpeed.Load($fixture)
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    $normalSpeed.Update([TimeSpan]::Zero, $true, 1)
    $temporarySpeed.Update([TimeSpan]::Zero, $true, 2)
    $scrolling = $temporarySpeed.Children | Where-Object Text -eq 'scrolling'
    $fixed = $temporarySpeed.Children | Where-Object Text -eq 'fixed'
    Start-Sleep -Milliseconds 600
    [Windows.UI.Xaml.Media.CompositionTarget]::Pulse()
    $normalDistance = 1280 - ($normalSpeed.Children | Where-Object Text -eq 'scrolling').Left
    $fastDistance = 1280 - $scrolling.Left
    Assert-True ($normalDistance -gt 0 -and [Math]::Abs($fastDistance / $normalDistance - 2) -lt 0.05) '2x playback did not double scrolling motion.'
    $position = [TimeSpan]::FromSeconds($elapsed.Elapsed.TotalSeconds * 2)
    $temporarySpeed.Update($position, $true, 2)
    Assert-True ($temporarySpeed.Children.Contains($scrolling) -and $temporarySpeed.Children.Contains($fixed)) 'A delayed sample at 2x falsely reset active comments.'
    $temporarySpeed.Update($position, $true, 1.25)
    Assert-True ($temporarySpeed.Children.Contains($scrolling) -and $temporarySpeed.Children.Contains($fixed)) 'Releasing RT discarded on-screen comments.'
    $temporarySpeed.Update([TimeSpan]::FromSeconds(20), $true, 1.25)
    Assert-True ($temporarySpeed.Children.Count -eq 1 -and $temporarySpeed.Children[0].Text -eq 'seek destination') 'A real seek at variable speed did not move to the destination.'
    Write-Host 'PASS: 2x motion, delayed samples at 2x, restoring a selected rate, and genuine seeks.'
} finally {
    $temporarySpeed.Dispose()
    $normalSpeed.Dispose()
}

foreach ($sourceSize in @(18,25,36)) {
    $surface = New-Surface
    try {
        $item = New-ItemData 0 'font choice'; $item.FontSize = $sourceSize
        $surface.Load([BiliXbox.Models.DanmakuItem[]]@($item)); $surface.Update([TimeSpan]::Zero, $false)
        Assert-True ($surface.Children.Count -eq 1) 'Font option lost the visible danmaku.'
        $fontSizes += $surface.Children[0].FontSize
    } finally { $surface.Dispose() }
}
Assert-True ($fontSizes[0] -lt $fontSizes[1] -and $fontSizes[1] -lt $fontSizes[2]) 'Small/default/large sources must render with their respective relative sizes.'
Write-Host 'PASS: actual small/default/large source sizes reach the rendered text.'
[BiliXbox.Controls.FakeDanmakuSprites]::Install()
$surface = New-Surface
try {
    $fixture = [BiliXbox.Models.DanmakuItem[]]@((New-ItemData 0 'scroll'), (New-ItemData 0 'top' 5), (New-ItemData 0 'bottom' 4), (New-ItemData 20 'later'))
    $surface.Load($fixture)
    $surface.Update([TimeSpan]::Zero, $true, 2)
    $sprites = [BiliXbox.Controls.FakeDanmakuSprites]::Current
    Assert-True ($null -ne $sprites -and $surface.Children.Count -eq 0 -and $sprites.Live.Count -eq 3) 'Plain messages did not use the compositor layer.'
    $scroll = @($sprites.Live | Where-Object Text -eq 'scroll')[0]
    $top = @($sprites.Live | Where-Object Text -eq 'top')[0]
    $bottom = @($sprites.Live | Where-Object Text -eq 'bottom')[0]
    Assert-True ($scroll.Moving -and -not $scroll.Fixed -and $top.Fixed -and $bottom.Fixed -and -not $top.Moving) 'Only scrolling messages should move; fixed ones belong to the upper layer.'
    Assert-True ($top.Y -lt $bottom.Y) 'Top and bottom messages were not placed in their own rows.'
    $speed = [Math]::Max(100.0, 1280.0 / 8.5)
    $expected = ($scroll.X - $scroll.MoveTo) / $speed / 2
    Assert-True ([Math]::Abs($scroll.MoveSeconds - $expected) -lt 0.001) 'Compositor motion did not follow the 2x media clock.'
    $moves = $sprites.Moves
    for ($i = 0; $i -lt 3; $i++) { Start-Sleep -Milliseconds 60; [Windows.UI.Xaml.Media.CompositionTarget]::Pulse() }
    Assert-True ($sprites.Moves -eq $moves -and $sprites.Stops -eq 0) 'Frames restarted or moved compositor animations from the UI thread.'
    $surface.Update([TimeSpan]::FromSeconds(0.2), $false)
    Assert-True (-not $scroll.Moving -and $scroll.X -lt 1280 -and $sprites.Stops -ge 1) 'Pause did not stop the compositor motion at the media position.'
    $pausedX = $scroll.X
    $surface.Update([TimeSpan]::FromSeconds(0.2), $true, 1)
    Assert-True ($scroll.Moving -and [Math]::Abs($scroll.X - $pausedX) -lt 0.5) 'Resume did not restart motion from the paused position.'
    $surface.ApplySettings($surface.Settings.With($null, 0.5))
    Assert-True ($sprites.LastOpacity -eq 0.5 -and $sprites.Live.Count -eq 3) 'Opacity did not apply to the whole compositor layer.'
    $surface.Update([TimeSpan]::FromSeconds(20), $true)
    Assert-True ($sprites.Live.Count -eq 1 -and $sprites.Live[0].Text -eq 'later' -and $sprites.Clears -ge 1) 'A seek did not release old sprites.'
    $surface.Update([TimeSpan]::FromSeconds(40), $true)
    [Windows.UI.Xaml.Media.CompositionTarget]::Pulse()
    $surface.Update([TimeSpan]::FromSeconds(40.1), $true)
    Start-Sleep -Milliseconds 60; [Windows.UI.Xaml.Media.CompositionTarget]::Pulse()
    Assert-True ($sprites.Live.Count -eq 0) 'Expired compositor messages were not removed.'
    $surface.Dispose()
    Assert-True ($sprites.Disposed) 'Dispose did not release the compositor layer.'
    Write-Host 'PASS: compositor sprites for plain text, fixed layer, media-clock motion, pause/resume, opacity, seek, expiry and disposal.'
}
finally { $surface.Dispose(); [BiliXbox.Controls.FakeDanmakuSprites]::Uninstall() }

Write-Host 'All danmaku logic tests passed using UI stubs. This is not a UWP build or Xbox rendering test.'
