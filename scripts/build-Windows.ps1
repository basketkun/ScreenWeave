$ErrorActionPreference="Stop"
$ProgressPreference="SilentlyContinue"
$root=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
Set-Location $root
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$env:DOTNET_CLI_TELEMETRY_OPTOUT="1"
$env:DOTNET_NOLOGO="1"
# Exercise the actual event handlers before publishing when Python is available.
# Never launch the Store shortcut. The packaged self-test also runs without Python.
$python=Get-Command python.exe -CommandType Application -All -ErrorAction SilentlyContinue |
    Where-Object { $_.Source -notlike '*\Microsoft\WindowsApps\*' } | Select-Object -First 1
if($python){
    & $python.Source -I -B (Join-Path $root 'tests\activation_win.py')
    if($LASTEXITCODE){throw 'Windows pointer activation regression'}
}
$build=Join-Path $root 'Windows\ScreenWeave.Desktop.csproj'
# Privileged login helper/service: inbox CLR x64 executable (C# 5), embedded
# into the desktop app as a resource and copied beside screenweave.dll by the
# elevated installer. It must exist before publish so the csproj can embed it.
$loginOutDir=Join-Path $root 'Windows\obj\Release\net10.0-windows\win-x64'
$null=[IO.Directory]::CreateDirectory($loginOutDir)
$loginFw=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$loginCsc=Join-Path $loginFw 'csc.exe'
$loginRefs=@('System.dll','System.Core.dll','System.ServiceProcess.dll','System.Web.Extensions.dll','Microsoft.CSharp.dll')|ForEach-Object{Join-Path $loginFw $_}
$loginSources=@('LoginCommon.cs','LoginDisplays.cs','LoginInjector.cs','LoginHost.cs','LoginService.cs','LoginSetup.cs')|ForEach-Object{Join-Path $root ('Windows\Installer\'+$_)}
foreach($part in $loginSources){if(!(Test-Path -LiteralPath $part -PathType Leaf)){throw "Missing login component source: $part"}}
& $loginCsc /nologo /platform:x64 /codepage:65001 /target:winexe /optimize+ /langversion:5 /warn:4 /warnaserror+ /noconfig "/out:$loginOutDir\ScreenWeave.Login.exe" ("/reference:"+($loginRefs -join ',')) @loginSources
if($LASTEXITCODE -or !(Test-Path -LiteralPath "$loginOutDir\ScreenWeave.Login.exe")){throw 'Login component build failed'}
Write-Output 'PASS privileged login component (inbox CLR x64)'
# The release includes .NET. Keep WPF untrimmed and build into a private,
# clean output directory so incrementally built files cannot enter a release.
$work=Join-Path $root ('.build\publish-'+[Guid]::NewGuid().ToString('N'))
$null=[IO.Directory]::CreateDirectory($work)
try {
    $publishDir=Join-Path $work 'publish'
    dotnet publish $build -c Release -r win-x64 --self-contained true -o $publishDir --nologo -v q -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:PublishTrimmed=false -p:DebugSymbols=false -p:DebugType=None "-p:PathMap=$root=/build/app"
    if ($LASTEXITCODE) { throw 'Windows build failed' }
    $dir=Join-Path $root 'out-win'
    $null=[IO.Directory]::CreateDirectory($dir)
    $names=@(Get-ChildItem -LiteralPath $publishDir -Force|ForEach-Object {$_.Name})
    if($names.Count -ne 2 -or $names -cnotcontains 'ScreenWeave.Desktop.exe' -or $names -cnotcontains 'screenweave.dll'){throw 'Unexpected single-file publish output'}
    foreach($file in $names){Copy-Item -LiteralPath (Join-Path $publishDir $file) -Destination $dir -Force}
    $exe=Join-Path $dir 'ScreenWeave.Desktop.exe'
    # Older managed trial receivers authenticate these six payload paths. Keep
    # the three small SDK sidecars as compatibility metadata, never a system runtime.
    $bin=Join-Path $root 'Windows\bin\Release\net10.0-windows\win-x64'
    foreach($part in 'dll','deps.json','runtimeconfig.json'){
        Copy-Item -LiteralPath (Join-Path $bin "ScreenWeave.Desktop.$part") -Destination $dir -Force
    }
    $config=(Get-Content -LiteralPath "$dir\ScreenWeave.Desktop.runtimeconfig.json" -Raw|ConvertFrom-Json).runtimeOptions
    $fx=@($config.includedFrameworks)
    $ver=($fx|Where-Object {$_.name -eq 'Microsoft.WindowsDesktop.App'}).version
    if($config.framework -or $config.frameworks -or $ver -notmatch '^10\.0\.\d+$' -or !($fx|Where-Object {$_.name -eq 'Microsoft.NETCore.App' -and $_.version -eq $ver})){throw 'Expected bundled Windows Desktop runtime'}
    $roots=(Get-Content -LiteralPath "$root\Windows\obj\project.assets.json" -Raw|ConvertFrom-Json).packageFolders.PSObject.Properties.Name
    function Read-RuntimeNotice([string]$Package,[string]$File){
        foreach($folder in $roots){
            $n=Join-Path $folder "$Package\$ver\$File"
            if(Test-Path -LiteralPath $n -PathType Leaf){return [IO.File]::ReadAllText($n)}
        }
        throw "Missing $Package runtime notice $File"
    }
    $licenses=@(
        "Microsoft.NETCore.App $ver / win-x64"
        (Read-RuntimeNotice 'microsoft.netcore.app.runtime.win-x64' 'LICENSE.TXT')
        "Microsoft.WindowsDesktop.App $ver / win-x64"
        (Read-RuntimeNotice 'microsoft.windowsdesktop.app.runtime.win-x64' 'LICENSE')
        (Read-RuntimeNotice 'microsoft.netcore.app.runtime.win-x64' 'THIRD-PARTY-NOTICES.TXT')
    )
    [IO.File]::WriteAllText("$dir\DOTNET-NOTICES.txt",($licenses -join [Environment]::NewLine))
    # Verify a clean publish with neither the SDK sidecars nor a configured runtime.
    # The .NET host's own trace proves the app used its internal hostfxr.
    $log=Join-Path $root 'windows-self-test.json'
    if(Test-Path $log){Remove-Item -LiteralPath $log -Force}
    $trace=Join-Path $work 'host.log'
    $probe=[Diagnostics.ProcessStartInfo]::new((Join-Path $publishDir 'ScreenWeave.Desktop.exe'),('--self-test "' + $log + '"'))
    $probe.UseShellExecute=$false
    $probe.WorkingDirectory=$publishDir
    $probe.EnvironmentVariables['PATH']="$env:WINDIR\System32;$env:WINDIR"
    $probe.EnvironmentVariables['DOTNET_ROOT']=$probe.EnvironmentVariables['DOTNET_ROOT_X64']=Join-Path $work 'no-runtime'
    $probe.EnvironmentVariables['DOTNET_MULTILEVEL_LOOKUP']='0'
    $probe.EnvironmentVariables['DOTNET_DISABLE_GUI_ERRORS']='1'
    $probe.EnvironmentVariables['DOTNET_HOST_TRACE']='1'
    $probe.EnvironmentVariables['DOTNET_HOST_TRACEFILE']=$trace
    $probe.EnvironmentVariables['DOTNET_BUNDLE_EXTRACT_BASE_DIR']=Join-Path $work 'native'
    $p=[Diagnostics.Process]::Start($probe)
    if(!$p.WaitForExit(30000) -or $p.ExitCode -ne 0 -or !(Test-Path $log)){throw 'Windows native self-test failed'}
    $hostLog=[IO.File]::ReadAllText($trace)
    if(!$hostLog.Contains('Using internal fxr') -or !$hostLog.Contains('Detected Single-File app bundle')){throw 'Desktop used an external runtime'}
    Get-Content $log -Encoding UTF8
    Write-Output "PASS bundled .NET Desktop $ver win-x64 without global runtime resolution"
    $bundle=Join-Path $root 'ScreenWeave-Windows-x64.zip'
    $csc=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $winmd="$env:windir\System32\WinMetadata"
    $runtime="$env:windir\Microsoft.NET\Framework64\v4.0.30319\System.Runtime.WindowsRuntime.dll"
    $runtime2=(Get-ChildItem "$env:windir\Microsoft.NET\assembly\GAC_MSIL\System.Runtime" -Filter System.Runtime.dll -Recurse|Select-Object -First 1).FullName
    $refs=@("$winmd\Windows.Devices.winmd","$winmd\Windows.Storage.winmd","$winmd\Windows.Foundation.winmd",$runtime,$runtime2)
    & $csc /nologo /platform:x64 /codepage:65001 /target:winexe /optimize+ /win32icon:Windows\app.ico /out:out-win\ScreenWeave.Bluetooth.exe ("/reference:"+ ($refs -join ',')) Windows\Installer\Beacon.cs
    if($LASTEXITCODE){throw 'Bluetooth companion build failed'}
    Copy-Item 'docs\THIRD-PARTY-LICENSES.txt' 'out-win\THIRD-PARTY-LICENSES.txt' -Force
    $publish=@('DOTNET-NOTICES.txt','THIRD-PARTY-LICENSES.txt','ScreenWeave.Bluetooth.exe','ScreenWeave.Desktop.deps.json','ScreenWeave.Desktop.dll','ScreenWeave.Desktop.exe','ScreenWeave.Desktop.runtimeconfig.json','screenweave.dll') | ForEach-Object {Join-Path $root ('out-win\' + $_)}
    Compress-Archive -LiteralPath $publish -DestinationPath $bundle -Force

    # This test only uses temporary shortcuts. Never register a task on a build agent.
    & $csc /nologo /platform:x64 /codepage:65001 /target:winexe /optimize+ /reference:Microsoft.CSharp.dll "/out:$work\ScreenWeave.Login.exe" Windows\Installer\LoginStart.cs Windows\ShellLinks.cs
    if($LASTEXITCODE){throw 'Login launcher build failed'}
    $loginTest=Start-Process -FilePath "$work\ScreenWeave.Login.exe" -ArgumentList '--self-test' -Wait -PassThru
    if($loginTest.ExitCode){throw 'Login shortcut, disabled startup, upgrade or target check failed'}
    Write-Output 'PASS per-user login startup, disabled overrides and version handoff'
    # Both Remove.exe and ScreenWeave-Setup.exe embed the privileged helper so
    # uninstalling can remove this user's login service (one UAC prompt).
    $loginHelper=Join-Path $loginOutDir 'ScreenWeave.Login.exe'
    if(!(Test-Path -LiteralPath $loginHelper -PathType Leaf)){throw 'Login component missing for uninstaller'}
    $setupArgs=@('/nologo','/platform:x64','/codepage:65001','/target:winexe','/optimize+','/win32icon:Windows\app.ico',
        '/reference:System.IO.Compression.dll,System.IO.Compression.FileSystem.dll,System.Windows.Forms.dll,System.Drawing.dll,Microsoft.CSharp.dll',
        "/resource:$root\Windows\obj\Release\net10.0-windows\win-x64\ScreenWeave.InputHost.exe,ScreenWeave.InputHost.exe",
        "/resource:$loginHelper,ScreenWeave.Login.exe",
        '/define:LOGIN_MANAGER',"/resource:$work\ScreenWeave.Login.exe,login.exe",
        'Windows\Installer\LoginStart.cs','Windows\Installer\LoginTask.cs',
        'Windows\Installer\Setup.cs','Windows\ShellLinks.cs','Windows\InputPackage.cs')
    & $csc /define:REMOVE_ONLY "/out:$work\Remove.exe" @setupArgs
    if($LASTEXITCODE){throw 'Uninstaller build failed'}
    & $csc /out:ScreenWeave-Setup.exe /resource:ScreenWeave-Windows-x64.zip,bundle.zip "/resource:$work\Remove.exe,remove.exe" @setupArgs
    if($LASTEXITCODE){throw 'Installer build failed'}
    $p=Start-Process -FilePath (Join-Path $root 'ScreenWeave-Setup.exe') -ArgumentList '/verify' -Wait -PassThru
    if($p.ExitCode){throw 'Installer payload check failed'}
    & $csc /nologo /platform:x64 /codepage:65001 /target:exe /optimize+ /reference:System.Windows.Forms.dll /out:ExplorerProbe.exe Windows\Installer\ExplorerProbe.cs
    if($LASTEXITCODE){throw 'Explorer test build failed'}
    & (Join-Path $root 'ExplorerProbe.exe')
    if($LASTEXITCODE){throw 'Explorer SendTo test failed'}
    $preview=Join-Path $root 'preview'
    $p=Start-Process -FilePath $exe -ArgumentList @('--preview',('"' + $preview + '"')) -Wait -PassThru
    if($p.ExitCode){Get-Content "$preview-error.txt" -TotalCount 6;throw 'WPF preview failed'}
    Write-Output "PASS portable and setup extraction, WPF rendering"

} finally {
    if(Test-Path -LiteralPath $work){[IO.Directory]::Delete($work,$true)}
}
