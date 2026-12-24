$ErrorActionPreference="Stop"
$ProgressPreference="SilentlyContinue"
$root=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
Set-Location $root
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$env:DOTNET_CLI_TELEMETRY_OPTOUT="1"
$env:DOTNET_NOLOGO="1"
$build=Join-Path $root 'Windows\ScreenWeave.Desktop.csproj'
dotnet publish $build -c Release --self-contained false -o (Join-Path $root 'out-win') --nologo -v q -p:RestoreIgnoreFailedSources=true -p:DebugSymbols=false -p:DebugType=None "-p:PathMap=$root=/build/app"
if ($LASTEXITCODE) { throw 'Windows build failed' }
$exe=Join-Path $root 'out-win\ScreenWeave.Desktop.exe'
$log=Join-Path $root 'windows-self-test.json'
if(Test-Path $log){Remove-Item -LiteralPath $log -Force}
$p=Start-Process -FilePath $exe -ArgumentList @('--self-test',('"' + $log + '"')) -Wait -PassThru
if(Test-Path $log){Get-Content $log -Encoding UTF8}
if($p.ExitCode -ne 0 -or !(Test-Path $log)){throw 'Windows native self-test failed'}
$bundle=Join-Path $root 'ScreenWeave-Windows-x64.zip'
$csc=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$winmd="$env:windir\System32\WinMetadata"
$runtime="$env:windir\Microsoft.NET\Framework64\v4.0.30319\System.Runtime.WindowsRuntime.dll"
$runtime2=(Get-ChildItem "$env:windir\Microsoft.NET\assembly\GAC_MSIL\System.Runtime" -Filter System.Runtime.dll -Recurse|Select-Object -First 1).FullName
$refs=@("$winmd\Windows.Devices.winmd","$winmd\Windows.Storage.winmd","$winmd\Windows.Foundation.winmd",$runtime,$runtime2)
& $csc /nologo /platform:x64 /codepage:65001 /target:winexe /optimize+ /win32icon:Windows\app.ico /out:out-win\ScreenWeave.Bluetooth.exe ("/reference:"+ ($refs -join ',')) Windows\Installer\Beacon.cs
if($LASTEXITCODE){throw 'Bluetooth companion build failed'}
Copy-Item 'docs\THIRD-PARTY-LICENSES.txt' 'out-win\THIRD-PARTY-LICENSES.txt' -Force
$publish=@('THIRD-PARTY-LICENSES.txt','ScreenWeave.Bluetooth.exe','ScreenWeave.Desktop.deps.json','ScreenWeave.Desktop.dll','ScreenWeave.Desktop.exe','ScreenWeave.Desktop.runtimeconfig.json','screenweave.dll') | ForEach-Object {Join-Path $root ('out-win\' + $_)}
Compress-Archive -LiteralPath $publish -DestinationPath $bundle -Force

$csc=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $csc /nologo /platform:x64 /codepage:65001 /target:winexe /optimize+ /win32icon:Windows\app.ico /out:ScreenWeave-Setup.exe /resource:ScreenWeave-Windows-x64.zip,bundle.zip /reference:System.IO.Compression.dll,System.IO.Compression.FileSystem.dll,System.Windows.Forms.dll,Microsoft.CSharp.dll Windows\Installer\Setup.cs Windows\ShellLinks.cs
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
