# Source-tree maintenance for older, managed Windows builds. The installer
# uses this same code. No change is made by Check or Verify.
[CmdletBinding()]
param([ValidateSet('Check','Install','Remove','Verify')][string]$Mode='Check')
$ErrorActionPreference='Stop'
$compiler=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$src=Join-Path (Split-Path -Parent $PSScriptRoot) 'Windows'
$stage=Join-Path ([IO.Path]::GetTempPath()) ('ScreenWeave-Login-'+[guid]::NewGuid().ToString('N'))
$null=[IO.Directory]::CreateDirectory($stage)
try{
    $launcher=Join-Path $stage 'ScreenWeave.Login.exe'
    $manager=Join-Path $stage 'LoginTool.exe'
    $argsBase=@('/nologo','/warnaserror','/platform:x64','/codepage:65001','/optimize+','/reference:Microsoft.CSharp.dll',
        "$src\Installer\LoginStart.cs","$src\ShellLinks.cs")
    & $compiler /target:winexe "/out:$launcher" @argsBase
    if($LASTEXITCODE){throw 'Could not compile the login launcher.'}
    $test=Start-Process -FilePath $launcher -ArgumentList '--self-test' -Wait -PassThru
    if($test.ExitCode){throw 'Invalid startup shortcut handling.'}
    & $compiler /target:exe '/define:LOGIN_MANAGER,LOGIN_TOOL' "/out:$manager" "/resource:$launcher,login.exe" @argsBase "$src\Installer\LoginTask.cs"
    if($LASTEXITCODE){throw 'Could not compile the login manager.'}
    & $manager $Mode
    if($LASTEXITCODE){throw "Login startup $Mode failed."}
}finally{
    if(Test-Path -LiteralPath $stage){[IO.Directory]::Delete($stage,$true)}
}
