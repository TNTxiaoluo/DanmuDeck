# Builds the relay APK with the local Android SDK. Usage: pwsh relay/android/build.ps1 [gradle tasks]
param([string[]]$Tasks = @('assembleRelease', 'testReleaseUnitTest'))
$ErrorActionPreference = 'Stop'
if (-not $env:JAVA_HOME) { $env:JAVA_HOME = 'D:\AndroidStudio\jbr' }
if (-not $env:GRADLE_USER_HOME) { $env:GRADLE_USER_HOME = 'D:\Android\gradle-home' }
# JDK 21 on Windows needs an AF_UNIX temp path without spaces for its selector pipe.
New-Item -ItemType Directory -Force 'D:\Android\tmp' | Out-Null
$env:JAVA_TOOL_OPTIONS = '-Djdk.net.unixdomain.tmpdir=D:\Android\tmp'
Push-Location $PSScriptRoot
try { & .\gradlew.bat --console=plain @Tasks; if ($LASTEXITCODE) { exit $LASTEXITCODE } }
finally { Pop-Location }
