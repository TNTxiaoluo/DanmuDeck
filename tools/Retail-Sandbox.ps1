#requires -Version 7.0
<#
DanmuDeck Retail Sandbox: run the 弹幕舱 test package on this PC the way the
Store build runs on a retail Xbox, so relay, cast and screenshot features can
be checked without a Store submission.

  Enable [-AllowMulticast] [-AllowListeners] [-ScanOnStart]
                                               retail-sim.json + inbound firewall block (admin)
  Disable                                      remove both
  Status                                       what is active, memory, recent relay log
  Launch                                       cold start the app
  Suspend | Resume | Terminate                 app lifecycle (IPackageDebugSettings)
  Home [-HomeSeconds 40]                       suspend, terminate after N s, cold start
  NetDrop [-Seconds 20]                        block the app's outbound traffic for N s (admin)
  Memory [-Seconds 60] [-MemoryLimitMB 1024]   sample private memory, warn above the limit
  Run                                          scenario with a Markdown report in artifacts\retail-sandbox
  SelfTest                                     offline checks of this script

Firewall steps need an elevated PowerShell; without it the script prints the
command to run there and continues with the rest.
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('Enable', 'Disable', 'Status', 'Launch', 'Suspend', 'Resume', 'Terminate', 'Home', 'NetDrop', 'Memory', 'Run', 'SelfTest')]
    [string]$Action = 'Status',
    [string]$PackageName = 'BiliXbox.Community',
    [switch]$AllowMulticast,
    [switch]$AllowListeners,
    [switch]$ScanOnStart,
    [int]$Seconds = 20,
    [int]$HomeSeconds = 40,
    [int]$MemoryLimitMB = 1024,
    [string]$ReportDirectory
)
$ErrorActionPreference = 'Stop'
$RuleGroup = 'DanmuDeck Retail Sandbox'
$Root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (-not $ReportDirectory) { $ReportDirectory = Join-Path $Root 'artifacts\retail-sandbox' }

if (-not ('DanmuDeck.Sandbox.Native' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
namespace DanmuDeck.Sandbox
{
    [ComImport, Guid("F27C3930-8029-4AD1-94E3-3DBA417810C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPackageDebugSettings
    {
        int EnableDebugging([MarshalAs(UnmanagedType.LPWStr)] string packageFullName, [MarshalAs(UnmanagedType.LPWStr)] string debuggerCommandLine, IntPtr environment);
        int DisableDebugging([MarshalAs(UnmanagedType.LPWStr)] string packageFullName);
        int Suspend([MarshalAs(UnmanagedType.LPWStr)] string packageFullName);
        int Resume([MarshalAs(UnmanagedType.LPWStr)] string packageFullName);
        int TerminateAllProcesses([MarshalAs(UnmanagedType.LPWStr)] string packageFullName);
    }
    [ComImport, Guid("B1AEC16F-2383-4852-B0E9-8F0B1DC66B4D")]
    class PackageDebugSettings { }

    public static class Native
    {
        [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
        static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr sid);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool ConvertSidToStringSid(IntPtr sid, out string text);
        [DllImport("advapi32.dll")]
        static extern IntPtr FreeSid(IntPtr sid);

        // The AppContainer SID that firewall rules for a packaged app use.
        public static string PackageSid(string familyName)
        {
            IntPtr sid;
            int hr = DeriveAppContainerSidFromAppContainerName(familyName.ToLowerInvariant(), out sid);
            if (hr != 0) Marshal.ThrowExceptionForHR(hr);
            try
            {
                string text;
                if (!ConvertSidToStringSid(sid, out text)) throw new System.ComponentModel.Win32Exception();
                return text;
            }
            finally { FreeSid(sid); }
        }

        static IPackageDebugSettings Settings() { return (IPackageDebugSettings)new PackageDebugSettings(); }
        static void Check(int hr) { if (hr != 0) Marshal.ThrowExceptionForHR(hr); }
        public static void Suspend(string fullName) { Check(Settings().Suspend(fullName)); }
        public static void Resume(string fullName) { Check(Settings().Resume(fullName)); }
        public static void Terminate(string fullName) { Check(Settings().TerminateAllProcesses(fullName)); }
    }
}
'@
}

function Test-Admin {
    ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-SandboxPackage {
    $package = Get-AppxPackage -Name $PackageName | Sort-Object { [version]$_.Version } | Select-Object -Last 1
    if (-not $package) { throw "$PackageName is not installed on this PC. Install the test package (tools/Build-XboxTest.ps1 output) first." }
    $appId = ((Get-AppxPackageManifest -Package $package.PackageFullName).Package.Applications.Application | Select-Object -First 1).Id
    [pscustomobject]@{
        FullName = $package.PackageFullName
        Family   = $package.PackageFamilyName
        Version  = $package.Version
        Install  = $package.InstallLocation
        Aumid    = $package.PackageFamilyName + '!' + $appId
        Sid      = [DanmuDeck.Sandbox.Native]::PackageSid($package.PackageFamilyName)
        State    = Join-Path $env:LOCALAPPDATA ('Packages\' + $package.PackageFamilyName + '\LocalState')
    }
}

function New-SimulationJson([bool]$multicast, [bool]$listeners, [bool]$scanOnStart = $false) {
    [ordered]@{ enabled = $true; platform = 'xbox'; multicast = $multicast; listeners = $listeners; scanOnStart = $scanOnStart } | ConvertTo-Json -Compress
}

function Get-AppProcesses($pkg) {
    Get-Process -ErrorAction SilentlyContinue | Where-Object {
        try { $_.Path -and $_.Path.StartsWith($pkg.Install, [StringComparison]::OrdinalIgnoreCase) } catch { $false }
    }
}

function Get-RuleSpecs($pkg) {
    @(
        @{ Name = 'DanmuDeckRetailSandbox-Inbound'; DisplayName = 'DanmuDeck Retail Sandbox: block inbound'; Direction = 'Inbound' }
    )
}

function Invoke-Elevated([string]$what, [string]$command) {
    Write-Warning "$what needs an elevated PowerShell. Run there:`n  $command"
}

function Enable-Sandbox($pkg) {
    New-Item -ItemType Directory -Force -Path $pkg.State | Out-Null
    $json = New-SimulationJson $AllowMulticast.IsPresent $AllowListeners.IsPresent $ScanOnStart.IsPresent
    [IO.File]::WriteAllText((Join-Path $pkg.State 'retail-sim.json'), $json)
    Write-Host "retail-sim.json written: $json"
    if (Test-Admin) {
        foreach ($rule in Get-RuleSpecs $pkg) {
            Get-NetFirewallRule -Name $rule.Name -ErrorAction SilentlyContinue | Remove-NetFirewallRule
            New-NetFirewallRule -Name $rule.Name -DisplayName $rule.DisplayName -Group $RuleGroup -Direction $rule.Direction `
                -Action Block -Package $pkg.Sid -Protocol Any -Profile Any | Out-Null
            Write-Host "firewall: $($rule.DisplayName) (package $($pkg.Sid))"
        }
    }
    else {
        Invoke-Elevated 'Blocking inbound TCP/UDP for the app' "& '$PSCommandPath' Enable -PackageName $PackageName"
    }
    Write-Host 'Restart the app (Terminate, then Launch) for the simulation to take effect.'
}

function Disable-Sandbox($pkg) {
    $file = Join-Path $pkg.State 'retail-sim.json'
    if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file; Write-Host 'retail-sim.json removed' }
    $rules = Get-NetFirewallRule -Group $RuleGroup -ErrorAction SilentlyContinue
    if ($rules) {
        if (Test-Admin) { $rules | Remove-NetFirewallRule; Write-Host "firewall rules removed: $($rules.Count)" }
        else { Invoke-Elevated 'Removing the sandbox firewall rules' "Remove-NetFirewallRule -Group '$RuleGroup'" }
    }
}

function Start-App($pkg) {
    Start-Process ('shell:AppsFolder\' + $pkg.Aumid)
    Write-Host "launched $($pkg.Aumid)"
}

function Get-RelayLog($pkg, [int]$tail = 30) {
    $log = Join-Path $pkg.State 'playback-diagnostics.log'
    if (-not (Test-Path -LiteralPath $log)) { return @() }
    @(Get-Content -LiteralPath $log -Tail 4000 -Encoding utf8 | Where-Object { $_ -match 'retail-sim|relay-|cast-local' } | Select-Object -Last $tail)
}

function Show-Status($pkg) {
    $file = Join-Path $pkg.State 'retail-sim.json'
    Write-Host "package   $($pkg.FullName)"
    Write-Host "sid       $($pkg.Sid)"
    Write-Host ("sim json  " + $(if (Test-Path -LiteralPath $file) { Get-Content -LiteralPath $file -Raw } else { '(none: normal test build)' }))
    $rules = @(Get-NetFirewallRule -Group $RuleGroup -ErrorAction SilentlyContinue)
    Write-Host ("firewall  " + $(if ($rules.Count) { ($rules | ForEach-Object { $_.DisplayName + ' [' + $_.Enabled + ']' }) -join '; ' } else { '(no sandbox rules)' }))
    $procs = @(Get-AppProcesses $pkg)
    Write-Host ("process   " + $(if ($procs.Count) { ($procs | ForEach-Object { "$($_.ProcessName) pid=$($_.Id) private=$([math]::Round($_.PrivateMemorySize64 / 1MB)) MB" }) -join '; ' } else { 'not running' }))
    Write-Host 'relay log (latest):'
    Get-RelayLog $pkg 15 | ForEach-Object { Write-Host "  $_" }
}

function Invoke-NetDrop($pkg, [int]$seconds) {
    if (-not (Test-Admin)) { Invoke-Elevated 'NetDrop' "& '$PSCommandPath' NetDrop -Seconds $seconds -PackageName $PackageName"; return $false }
    $name = 'DanmuDeckRetailSandbox-NetDrop'
    Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    New-NetFirewallRule -Name $name -DisplayName 'DanmuDeck Retail Sandbox: network down' -Group $RuleGroup -Direction Outbound `
        -Action Block -Package $pkg.Sid -Protocol Any -Profile Any | Out-Null
    Write-Host "network down for $seconds s"
    try { Start-Sleep -Seconds $seconds }
    finally { Remove-NetFirewallRule -Name $name; Write-Host 'network restored' }
    $true
}

function Watch-Memory($pkg, [int]$seconds, [int]$limitMB) {
    $peak = 0
    for ($i = 0; $i -lt $seconds; $i++) {
        $mb = [math]::Round((@(Get-AppProcesses $pkg) | Measure-Object PrivateMemorySize64 -Sum).Sum / 1MB)
        if ($mb -gt $peak) { $peak = $mb }
        if ($mb -gt $limitMB) { Write-Warning "private memory $mb MB is above the $limitMB MB limit" }
        Start-Sleep -Seconds 1
    }
    Write-Host "peak private memory $peak MB (limit $limitMB MB)"
    $peak
}

function Wait-Log($pkg, [string]$pattern, [int]$seconds, [datetime]$since) {
    $deadline = (Get-Date).AddSeconds($seconds)
    $log = Join-Path $pkg.State 'playback-diagnostics.log'
    while ((Get-Date) -lt $deadline) {
        if (Test-Path -LiteralPath $log) {
            $hit = Get-Content -LiteralPath $log -Tail 400 -Encoding utf8 | Where-Object { $_ -match $pattern } | Select-Object -Last 1
            if ($hit -and (Get-Item -LiteralPath $log).LastWriteTime -ge $since) { return $hit }
        }
        Start-Sleep -Milliseconds 500
    }
    $null
}

function Invoke-Scenario($pkg) {
    New-Item -ItemType Directory -Force -Path $ReportDirectory | Out-Null
    $results = [Collections.Generic.List[object]]::new()
    function Add-Result($step, $outcome, $detail) { $results.Add([pscustomobject]@{ Step = $step; Outcome = $outcome; Detail = $detail }); Write-Host "[$outcome] $step $detail" }

    $json = Join-Path $pkg.State 'retail-sim.json'
    # The scenario needs no UI step: the app scans for the relay at launch.
    $script:ScanOnStart = [switch]$true
    Enable-Sandbox $pkg
    $rules = @(Get-NetFirewallRule -Group $RuleGroup -ErrorAction SilentlyContinue)
    Add-Result 'inbound firewall block' $(if ($rules.Count) { 'PASS' } else { 'SKIP' }) $(if ($rules.Count) { 'rules present' } else { 'not admin: only the in-app switch is active' })

    try { [DanmuDeck.Sandbox.Native]::Terminate($pkg.FullName) } catch { }
    $t0 = Get-Date
    Start-App $pkg
    $hit = Wait-Log $pkg 'retail-sim enabled=True' 20 $t0
    Add-Result 'cold start in retail mode' $(if ($hit) { 'PASS' } else { 'FAIL' }) $hit
    $hit = Wait-Log $pkg 'relay-listening ssdp=False' 20 $t0
    Add-Result 'multicast receive disabled' $(if ($hit) { 'PASS' } else { 'FAIL' }) $hit

    Write-Host ''
    $hit = Wait-Log $pkg 'relay-scan-sweep' 30 $t0
    Add-Result 'LAN sweep (outbound TCP 9959)' $(if ($hit) { 'PASS' } else { 'FAIL' }) $hit
    Write-Host 'Manual step: on the relay tap 添加设备 → Xbox (the app keeps scanning for 60 s).'
    Write-Host 'Waiting up to 90 s for a pairing code or an existing pairing to come online...'
    $hit = Wait-Log $pkg 'relay-pairing-code-shown|relay-online' 90 $t0
    Add-Result 'scan finds relay' $(if ($hit) { 'PASS' } else { 'FAIL' }) $hit
    if ($hit -match 'pairing-code') {
        Write-Host 'Manual step: type the code shown in the app into the relay.'
        # A fresh pairing logs relay-paired; relay-online is the re-authentication.
        $hit = Wait-Log $pkg 'relay-paired|relay-online' 90 $t0
        Add-Result 'pairing' $(if ($hit) { 'PASS' } else { 'FAIL' }) $hit
    }

    $peak = Watch-Memory $pkg 10 $MemoryLimitMB
    Add-Result 'memory' $(if ($peak -le $MemoryLimitMB) { 'PASS' } else { 'WARN' }) "peak $peak MB, limit $MemoryLimitMB MB"

    [DanmuDeck.Sandbox.Native]::Suspend($pkg.FullName)
    Write-Host "suspended; terminating in $HomeSeconds s (Xbox Home)"
    Start-Sleep -Seconds $HomeSeconds
    [DanmuDeck.Sandbox.Native]::Terminate($pkg.FullName)
    $t1 = Get-Date
    Start-App $pkg
    $hit = Wait-Log $pkg 'relay-online' 60 $t1
    Add-Result "reconnect after Home ($HomeSeconds s) + cold start" $(if ($hit) { 'PASS' } else { 'FAIL' }) $hit

    $t2 = Get-Date
    if (Invoke-NetDrop $pkg $Seconds) {
        $hit = Wait-Log $pkg 'relay-online' 90 $t2
        Add-Result "reconnect after $Seconds s network drop" $(if ($hit) { 'PASS' } else { 'FAIL' }) $hit
    }
    else { Add-Result 'network drop' 'SKIP' 'needs admin' }

    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $report = Join-Path $ReportDirectory "report-$stamp.md"
    $lines = @("# Retail sandbox report $stamp", '', "Package $($pkg.FullName)", '', '| Step | Result | Detail |', '| --- | --- | --- |')
    $lines += $results | ForEach-Object { "| $($_.Step) | $($_.Outcome) | $(([string]$_.Detail).Replace('|', '/')) |" }
    $lines += @('', '## Relay log', '', '```') + (Get-RelayLog $pkg 60) + @('```')
    [IO.File]::WriteAllLines($report, $lines)
    Write-Host "report: $report"
}

function Invoke-SelfTest {
    $script:checks = 0
    function Assert($ok, $what) { if (-not $ok) { throw "FAIL: $what" }; $script:checks++ }
    $sid = [DanmuDeck.Sandbox.Native]::PackageSid('BiliXbox.Community_nk6k9xtbr8062')
    Assert ($sid -match '^S-1-15-2(-\d+){7}$') "AppContainer SID shape: $sid"
    Assert ($sid -eq [DanmuDeck.Sandbox.Native]::PackageSid('BILIXBOX.COMMUNITY_NK6K9XTBR8062')) 'SID ignores case'
    $j = New-SimulationJson $false $false | ConvertFrom-Json
    Assert ($j.enabled -and $j.platform -eq 'xbox' -and -not $j.multicast -and -not $j.listeners -and -not $j.scanOnStart) 'retail defaults'
    Assert ((New-SimulationJson $false $false $true | ConvertFrom-Json).scanOnStart) 'scanOnStart switch'
    $j = New-SimulationJson $true $true | ConvertFrom-Json
    Assert ($j.multicast -and $j.listeners) 'allow switches'
    $specs = @(Get-RuleSpecs $null)
    Assert ($specs.Count -eq 1 -and $specs[0].Direction -eq 'Inbound') 'Enable blocks inbound only; outbound stays open'
    "PASS: $script:checks retail sandbox script checks."
}

if ($Action -eq 'SelfTest') { Invoke-SelfTest; return }
$pkg = Get-SandboxPackage
switch ($Action) {
    'Enable' { Enable-Sandbox $pkg }
    'Disable' { Disable-Sandbox $pkg }
    'Status' { Show-Status $pkg }
    'Launch' { Start-App $pkg }
    'Suspend' { [DanmuDeck.Sandbox.Native]::Suspend($pkg.FullName); Write-Host 'suspended' }
    'Resume' { [DanmuDeck.Sandbox.Native]::Resume($pkg.FullName); Write-Host 'resumed' }
    'Terminate' { [DanmuDeck.Sandbox.Native]::Terminate($pkg.FullName); Write-Host 'terminated' }
    'Home' {
        [DanmuDeck.Sandbox.Native]::Suspend($pkg.FullName)
        Write-Host "suspended; terminating in $HomeSeconds s"
        Start-Sleep -Seconds $HomeSeconds
        [DanmuDeck.Sandbox.Native]::Terminate($pkg.FullName)
        Start-App $pkg
    }
    'NetDrop' { [void](Invoke-NetDrop $pkg $Seconds) }
    'Memory' { [void](Watch-Memory $pkg $Seconds $MemoryLimitMB) }
    'Run' { Invoke-Scenario $pkg }
}
