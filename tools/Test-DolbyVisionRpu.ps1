#requires -Version 7.0
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
if ('BiliXbox.DolbyVisionRpuTests.Tests' -as [type]) { throw 'Run in a fresh PowerShell process.' }
$taskHarness = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Test-AccountLibrary.ps1'))
$taskHarness = $taskHarness.Replace('$PSScriptRoot', ("'" + $PSScriptRoot.Replace("'", "''") + "'"))
$taskHarness = $taskHarness.Replace("'src\BiliXbox\Services\DashManifestBuilder.cs'", "'src\BiliXbox\Services\DashManifestBuilder.cs', 'src\BiliXbox\Services\DolbyVisionBaseLayer.cs'")
$taskHarness = $taskHarness.Replace('tests\AccountLibrary.Stubs.cs', 'tests\DolbyVisionRpu.Tests.cs')
$taskHarness = $taskHarness.Replace('[BiliXbox.AccountLibraryTests.Tests]::Run().GetAwaiter().GetResult()', '[BiliXbox.DolbyVisionRpuTests.Tests]::Run()')
$taskHarness = $taskHarness.Substring(0, $taskHarness.IndexOf('if ($PublicSeasonResponsePath)', [StringComparison]::Ordinal))
Invoke-Expression $taskHarness
