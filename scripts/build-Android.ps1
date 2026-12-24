$ErrorActionPreference="Stop"
$ProgressPreference="SilentlyContinue"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$root=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
Set-Location (Join-Path $root 'Android')
if(!(Test-Path '..\docs\THIRD-PARTY-LICENSES.txt')){throw 'Missing third-party notices'}
if(!(Test-Path "$env:ANDROID_HOME\platforms")){throw 'Android SDK 37 required'}
$gradle=Join-Path $PWD 'gradlew.bat'
if(!(Test-Path $gradle)){$gradle='gradle.bat'}
$opts=@('--console=plain','--max-workers=4',':app:testDebugUnitTest',':app:assembleRelease')
& $gradle @opts
if ($LASTEXITCODE) { throw 'APK build failed' }
$apk=Join-Path $root 'ScreenWeave-Android-arm64.apk'
Copy-Item 'app\build\outputs\apk\release\app-release.apk' $apk -Force
& "$env:ANDROID_HOME\build-tools\36.0.0\apksigner.bat" verify --verbose $apk
if($LASTEXITCODE){throw 'APK signature verification failed'}
& "$env:ANDROID_HOME\build-tools\36.0.0\zipalign.exe" -c -P 16 4 $apk
if($LASTEXITCODE){throw 'APK 16 KiB alignment check failed'}
Write-Output 'PASS APK verification'
