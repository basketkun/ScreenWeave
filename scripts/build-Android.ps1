$ErrorActionPreference="Stop"
$ProgressPreference="SilentlyContinue"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$root=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
Set-Location (Join-Path $root 'Android')
if(!(Test-Path '..\docs\THIRD-PARTY-LICENSES.txt')){throw 'Missing third-party notices'}
if(!(Test-Path "$env:ANDROID_HOME\platforms")){throw 'Android SDK 37 required'}
$gradle=Join-Path $PWD 'gradlew.bat'
if(!(Test-Path $gradle)){$gradle='gradle.bat'}
$bt=Join-Path $env:ANDROID_HOME 'build-tools\36.0.0'
foreach($variant in 'arm64','TV'){
    $tv=($variant -eq 'TV').ToString().ToLowerInvariant()
    $opts=@('--console=plain','--max-workers=4',"-PscreenweaveTV=$tv",':app:testDebugUnitTest',':app:lintRelease',':app:assembleRelease')
    & $gradle @opts
    if ($LASTEXITCODE) { throw "APK build failed for $variant" }
    $apk=Join-Path $root "ScreenWeave-Android-$variant.apk"
    Copy-Item 'app\build\outputs\apk\release\app-release.apk' $apk -Force
    & "$bt\apksigner.bat" verify --verbose --print-certs $apk
    if($LASTEXITCODE){throw 'APK signature verification failed'}
    & "$bt\zipalign.exe" -c -P 16 4 $apk
    if($LASTEXITCODE){throw 'APK 16 KiB alignment check failed'}
    $badging=(& "$bt\aapt.exe" dump badging $apk) -join "`n"
    if($LASTEXITCODE -or $badging -notmatch "package: name='local.screenweave'"){throw 'APK identity mismatch'}
    # aapt's summary omits activity aliases. Inspect the compiled alias directly.
    $manifest=(& "$bt\aapt.exe" dump xmltree $apk AndroidManifest.xml) -join "`n"
    $alias='(?s)E: activity-alias .*?android:name[^\n]*"local\.screenweave\.Television".*?android:enabled[^\n]*\)0xffffffff.*?android\.intent\.category\.LEANBACK_LAUNCHER'
    if($LASTEXITCODE){throw 'Could not read APK manifest'}
    if($variant -eq 'TV'){
        if($badging -notmatch "sdkVersion:'24'" -or $manifest -notmatch $alias -or
            $badging -match "uses-feature: name='android.hardware.touchscreen'"){throw 'TV SDK, launcher or touchscreen requirement mismatch'}
    }elseif($badging -notmatch "sdkVersion:'28'" -or $manifest -match $alias){
        throw 'Mobile SDK or launcher mismatch'
    }
    Write-Output "PASS $variant APK verification"
}
