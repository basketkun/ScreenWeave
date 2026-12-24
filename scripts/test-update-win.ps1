$ErrorActionPreference='Stop'
$root=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$test=Join-Path $root 'tests\update-win\UpdateSmoke.cs'
$source=Join-Path $root 'Windows\UpdateSmoke.cs'
$desktop=Join-Path $root 'Windows\ScreenWeave.Desktop.csproj'
$base=Join-Path $env:LOCALAPPDATA 'Programs'
$build=Get-Random -Minimum 10000 -Maximum 62000
$dirs=@()
$exe=@()
$old=$null
$marker=$null
$ownedSource=$false
try {
    if(Test-Path -LiteralPath $source){throw 'Test entry file already in use'}
    [IO.File]::Copy($test,$source,$false)
    $ownedSource=$true
    foreach($rev in 1,2){
        $version="0.0.$build.$rev"
        $d=Join-Path $base "ScreenWeave-Test-$version"
        if(Test-Path -LiteralPath $d){throw 'Unexpected test directory'}
        $dirs+=$d
        dotnet publish $desktop -c Release --self-contained false -o $d --nologo -v q -p:StartupObject=ScreenWeave.UpdateSmoke "-p:FileVersion=$version" -p:RestoreIgnoreFailedSources=true
        if($LASTEXITCODE){throw 'Could not build update fixture'}
        # Only the file list is checked in this fixture. No Bluetooth is used.
        Set-Content (Join-Path $d 'ScreenWeave.Bluetooth.exe') -Value 'test' -Encoding ascii
        $exe+=Join-Path $d 'ScreenWeave.Desktop.exe'
    }
    $old=Start-Process -FilePath $exe[0] -ArgumentList '--legacy' -PassThru
    $marker=Join-Path ([IO.Path]::GetTempPath()) ("sw-update-check-"+$old.Id)
    for($i=0;$i -lt 80 -and !(Test-Path "$marker.started") -and !$old.HasExited;$i++){Start-Sleep -Milliseconds 80}
    if(!(Test-Path "$marker.started")){throw 'Legacy receiver did not start'}
    foreach($mode in @('busy','idle')){
        $p=Start-Process -FilePath $exe[1] -ArgumentList @('--migrate',[string]$old.Id,"0.0.$build.1",$mode) -PassThru -Wait
        if($mode -eq 'busy' -and ($old.HasExited -or $p.ExitCode -ne 3)){throw 'Busy legacy instance should stay running'}
        if($mode -eq 'idle' -and ($p.ExitCode -ne 0 -or !$old.WaitForExit(8000) -or $old.ExitCode -ne 0)){throw 'Legacy migration did not finish'}
    }
    [IO.File]::Delete("$marker.started")
    'PASS first migration, busy refusal, graceful quit and exclusive ownership'
    $old=Start-Process -FilePath $exe[0] -ArgumentList '--fixture' -PassThru
    $marker=Join-Path ([IO.Path]::GetTempPath()) ("sw-update-check-"+$old.Id)
    for($i=0;$i -lt 80 -and !(Test-Path "$marker.started") -and !$old.HasExited;$i++){Start-Sleep -Milliseconds 80}
    if(!(Test-Path "$marker.started")){throw "Update receiver failed $($old.ExitCode)"}
    function Invoke-TrialRequest([string]$App,[int]$Expected){
        $proc=Start-Process -FilePath $App -ArgumentList @('--request-update',[string]$old.Id) -PassThru -Wait
        if($proc.ExitCode -ne $Expected){throw "Expected $Expected, received $($proc.ExitCode)"}
    }
    Invoke-TrialRequest $exe[0] 2
    Invoke-TrialRequest $exe[1] 3
    if($old.HasExited){throw 'Busy receiver exited'}
    Set-Content "$marker.idle" -Value 'idle'
    Invoke-TrialRequest $exe[1] 0
    if(!$old.WaitForExit(10000)){throw 'Previous build did not exit cleanly'}
    for($i=0;$i -lt 80 -and !(Test-Path "$marker.ready");$i++){Start-Sleep -Milliseconds 100}
    if(!(Test-Path "$marker.ready") -or (Get-Content "$marker.ready") -ne 'PASS'){throw 'Takeover failed'}
    'PASS same-version rejection, busy deferral, local request, graceful exit, and candidate takeover'
} finally {
    if($old -and !$old.HasExited){$null=$old.WaitForExit(37000)}
    if($marker){foreach($suffix in @('.ready','.started','.idle')){[IO.File]::Delete($marker+$suffix)}}
    if($ownedSource -and (Test-Path $source) -and ((Get-FileHash $source).Hash -eq (Get-FileHash $test).Hash)){[IO.File]::Delete($source)}
    foreach($d in $dirs){
        if((Test-Path $d) -and (Split-Path $d -Parent) -eq $base -and (Split-Path $d -Leaf) -match "^ScreenWeave-Test-0\.0\.$build\.[12]$"){
            for($retry=0;$retry -lt 20;$retry++){
                try{[IO.Directory]::Delete($d,$true);break}catch{Start-Sleep -Milliseconds 150}
            }
            if(Test-Path $d){throw 'Test package still in use'}
        }
    }
}
