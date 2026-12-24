param([switch]$Quick,[switch]$ClipboardProbe)
$ErrorActionPreference='Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT="1"
$root=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
Set-Location $root
Copy-Item 'tests\idle-win\IdleBench.cs' 'Windows\IdleBench.cs' -Force
Copy-Item 'tests\idle-win\ClipProbe.cs' 'Windows\ClipProbe.cs' -Force
$entry = 'ScreenWeave.IdleBench'
$log=Join-Path $root 'windows-idle.log'
if($Quick){$log=Join-Path $root 'windows-idle-smoke.log'}
if($ClipboardProbe){$log=Join-Path $root 'windows-clipboard.log';$entry='ScreenWeave.ClipProbe'}
Set-Content $log -Value '' -Encoding ascii
dotnet publish Windows\ScreenWeave.Desktop.csproj -c Release --self-contained false -o out-qa --nologo -v q -p:StartupObject=$entry -p:RestoreIgnoreFailedSources=true
if ($LASTEXITCODE) { throw 'Benchmark build failed' }
$opts=@(('"'+$log+'"'))
if($Quick){$opts+='--quick'}
$p=Start-Process -FilePath (Join-Path $root 'out-qa\ScreenWeave.Desktop.exe') -ArgumentList $opts -Wait -PassThru
Get-Content $log -Encoding utf8
if ($p.ExitCode) { throw 'Benchmark execution failed' }
