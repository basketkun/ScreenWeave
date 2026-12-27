# Update only the current user's existing trial installation. No elevation,
# service, scheduled job, startup entry, new shortcut or forced process exit.
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$Archive,
    [Parameter(Mandatory=$true)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$Sha256,
    [Parameter(Mandatory=$true)][version]$Version,
    [switch]$VerifyOnly,
    [switch]$NextLaunch
)
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
if($NextLaunch -and ($VerifyOnly -or $Version -lt [version]'0.3.5.28')){throw 'Invalid next launch request'}
if($Version.Revision -lt 0 -or $Version -le [version]'0.3.5.2'){throw 'Unsupported target version'}
$files=@('ScreenWeave.Desktop.exe','ScreenWeave.Desktop.dll','ScreenWeave.Desktop.deps.json',
    'ScreenWeave.Desktop.runtimeconfig.json','screenweave.dll','ScreenWeave.Bluetooth.exe')
# Deployed versions up to .18 verify exactly six executable payload files
# before restarting. Keep the verified notice with the per-user version,
# separate from that executable-only directory.
$noticeNames=@('THIRD-PARTY-LICENSES.txt')
if($Version -ge [version]'0.3.5.19'){$noticeNames+='DOTNET-NOTICES.txt'}
$archiveFiles=@($files)+$noticeNames
$base=Join-Path $env:LOCALAPPDATA 'Programs'
$folder=Join-Path $base "ScreenWeave-Test-$Version"
$target=Join-Path $folder $files[0]
$stageRoot=if($VerifyOnly){[IO.Path]::GetTempPath()}else{$base}
$stage=Join-Path $stageRoot ('.screenweave-'+[Guid]::NewGuid().ToString('N'))
$report=Join-Path $stage 'self-test.json'
function Assert-Plain([string]$Path) {
    if(([IO.File]::GetAttributes($Path) -band [IO.FileAttributes]::ReparsePoint) -ne 0){throw 'Unexpected link at installation path'}
}
function Assert-Package([string]$FolderPath) {
    Assert-Plain $FolderPath
    if([IO.Directory]::GetFileSystemEntries($FolderPath).Length -ne $files.Count){throw 'Unexpected package contents'}
    foreach($file in $files){
        $path=Join-Path $FolderPath $file
        Assert-Plain $path
        if((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $hashes[$file]){throw 'Package contents changed'}
    }
    if((Get-Item -LiteralPath (Join-Path $FolderPath $files[0])).VersionInfo.FileVersion -ne $Version.ToString()){throw 'Unexpected build number'}
}
function Get-LiveTrial {
    $apps=@(Get-Process -Name ScreenWeave.Desktop -ErrorAction SilentlyContinue)
    if($NextLaunch -and $apps.Count -eq 2){
        # A live companion is not another installation. Only stage for the
        # next user launch. Never signal, stop or transfer its authorization.
        $pair=@(Get-CimInstance Win32_Process -Filter "Name='ScreenWeave.Desktop.exe'")
        $child=@($pair|Where-Object {$_.CommandLine -match '\s--paired-desktop-input\s+\d+\s+[0-9a-f]{32}$'})
        if($pair.Count -ne 2 -or $child.Count -ne 1){throw 'Unexpected companion'}
        $parent=@($apps|Where-Object Id -eq $child[0].ParentProcessId)
        if($parent.Count -ne 1 -or $child[0].ProcessId -notin $apps.Id -or $parent[0].SessionId -ne $child[0].SessionId -or
           $child[0].ExecutablePath -ne $parent[0].Path -or $child[0].CommandLine -notmatch ('\s--paired-desktop-input\s+'+$parent[0].Id+'\s+[0-9a-f]{32}$')){throw 'Unrelated companion'}
        $apps=$parent
    }
    if($apps.Count -ne 1 -or $apps[0].SessionId -le 0){throw 'Expected one running desktop instance'}
    $v=[version]$apps[0].FileVersion
    if($v.Revision -lt 0 -or $apps[0].Path -ne (Join-Path $base "ScreenWeave-Test-$v\ScreenWeave.Desktop.exe")){throw 'Unexpected desktop build'}
    Assert-Plain (Split-Path $apps[0].Path -Parent)
    Assert-Plain $apps[0].Path
    return $apps[0]
}
function Test-PendingTrial([version]$Current,[version]$Candidate,[string]$Path,[string]$Arguments) {
    # 0.3.5.2 can't serve update requests. A newer fix may supersede its
    # staged shortcut before the first normal interactive launch.
    if($Current -ne [version]'0.3.5.2' -or $Arguments -cne '--staged-update 0.3.5.2'){return $false}
    if($Path -notmatch '\\ScreenWeave-Test-(\d+\.\d+\.\d+\.\d+)\\ScreenWeave\.Desktop\.exe$'){return $false}
    $pending=[version]$Matches[1]
    if($pending -le $Current -or $pending -gt $Candidate){return $false}
    if($Path -ne (Join-Path $base "ScreenWeave-Test-$pending\ScreenWeave.Desktop.exe")){return $false}
    Assert-Plain (Split-Path $Path -Parent)
    Assert-Plain $Path
    return (Get-Item -LiteralPath $Path).VersionInfo.FileVersion -eq $pending.ToString()
}
Assert-Plain $stageRoot
Add-Type -AssemblyName System.IO.Compression
$hashes=@{}
$owned=$false
try {
    if(Test-Path -LiteralPath $stage){throw 'Temporary path exists'}
    $null=New-Item -ItemType Directory -Path $stage
    $owned=$true
    $inputFile=[IO.File]::OpenRead((Resolve-Path -LiteralPath $Archive).Path)
    try {
        if((Get-FileHash -InputStream $inputFile -Algorithm SHA256).Hash -ne $Sha256){throw 'Package checksum mismatch'}
        $inputFile.Position=0
        $zip=[IO.Compression.ZipArchive]::new($inputFile,[IO.Compression.ZipArchiveMode]::Read,$true)
        try {
            if($zip.Entries.Count -ne $archiveFiles.Count){throw 'Unexpected archive size'}
            foreach($entry in $zip.Entries){
                $name=$entry.FullName
                $limit=if($name -ceq $files[0] -and $Version -ge [version]'0.3.5.19'){128MB}else{64MB}
                if($archiveFiles -cnotcontains $name -or $hashes.ContainsKey($name) -or $entry.Length -gt $limit){throw 'Unexpected archive entry'}
                $out=Join-Path $stage $name
                $data=$entry.Open()
                try {
                    $destination=[IO.File]::Open($out,[IO.FileMode]::CreateNew)
                    try {$data.CopyTo($destination)}finally{$destination.Dispose()}
                }finally{$data.Dispose()}
                $hashes[$name]=(Get-FileHash -LiteralPath $out -Algorithm SHA256).Hash
            }
        }finally{$zip.Dispose()}
    }finally{$inputFile.Dispose()}
    $noticeContents=@{}
    foreach($notice in $noticeNames){
        $noticePath=Join-Path $stage $notice
        $noticeBytes=[IO.File]::ReadAllBytes($noticePath)
        if($noticeBytes.Length -eq 0 -or $noticeBytes.Length -gt 8MB){throw 'Missing or invalid third-party notices'}
        $noticeContents[$notice]=$noticeBytes
        [IO.File]::Delete($noticePath)
    }
    Assert-Package $stage
    $check=Start-Process -FilePath (Join-Path $stage $files[0]) -ArgumentList @('--self-test',('"'+$report+'"')) -PassThru
    if(!$check.WaitForExit(20000) -or $check.ExitCode -ne 0){throw 'Candidate self-test failed'}
    $verified=Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
    if(!$verified.success -or !$verified.updates -or !$verified.inputLoop -or !$verified.mouseProfiles){throw 'Incomplete self-test'}
    if($Version -ge [version]'0.3.5.21' -and (!$verified.loginStartup -or !$verified.independentInput)){throw 'Login shortcut and native dispatch checks are required'}
    if($Version -ge [version]'0.3.5.32' -and !$verified.sessionRecovery){throw 'Windows lock and desktop recovery test required'}
    if($Version -ge [version]'0.3.5.30' -and !$verified.pointerContinuity){throw 'Active pointer continuity test required'}
    if($Version -ge [version]'0.3.5.29' -and (!$verified.autoRestore -or !$verified.inputComponent -or !$verified.backpressure)){throw 'Input component and recovery tests required'}
    if($Version -ge [version]'0.3.5.28' -and !$verified.mixedWindows){throw 'Mixed desktop and activation tests required'}
    if($Version -ge [version]'0.3.5.27' -and !$verified.pointerDispatch){throw 'Windows pointer routing checks required'}
    if($Version -ge [version]'0.3.5.27' -and !$verified.sharedKeyboard){throw 'Command and Windows key checks required'}
    if($Version -ge [version]'0.3.5.25' -and !$verified.pairedLink){throw 'Paired input transport test required'}
    if($Version -ge [version]'0.3.5.24' -and !$verified.adminInput){throw 'Paired desktop input tests are required'}
    if($Version -ge [version]'0.3.5.23' -and !$verified.pointerRecovery){throw 'Foreground recovery tests are required'}
    if($Version -ge [version]'0.3.5.22' -and !$verified.pointerLanding){throw 'Pointer landing tests are required'}
    [IO.File]::Delete($report)
    Assert-Package $stage
    if($VerifyOnly){Write-Output "PASS package and update self-test $Version";return}

    $old=Get-LiveTrial
    $session=$old.SessionId
    $current=[version]$old.FileVersion
    if($current -lt [version]'0.3.5.2' -or $current -gt $Version){throw 'Refusing unsupported migration or downgrade'}
    $name=([string][char]0x5C4F)+[char]0x95F4
    $shortcut=Join-Path ([Environment]::GetFolderPath('Desktop')) ($name+'.lnk')
    Assert-Plain $shortcut
    $shell=New-Object -ComObject WScript.Shell
    $link=$shell.CreateShortcut($shortcut)
    $stagedArgs='--staged-update 0.3.5.2'
    $pending=Test-PendingTrial $current $Version $link.TargetPath $link.Arguments
    $alreadyStaged=($pending -and $link.TargetPath -eq $target)
    if(!$pending -and ($link.TargetPath -ne $old.Path -or $link.Arguments -notin @('',$stagedArgs))){throw 'Existing shortcut differs from current application'}
    $notices=Join-Path $env:LOCALAPPDATA 'ScreenWeave'
    Assert-Plain $notices
    foreach($sub in @('Licenses',$Version.ToString())){
        $notices=Join-Path $notices $sub
        $null=[IO.Directory]::CreateDirectory($notices)
        Assert-Plain $notices
    }
    foreach($notice in $noticeNames){
        $noticeBytes=$noticeContents[$notice]
        $noticePath=Join-Path $notices $notice
        if(!(Test-Path -LiteralPath $noticePath)){
            $stream=[IO.File]::Open($noticePath,[IO.FileMode]::CreateNew)
            try{$stream.Write($noticeBytes,0,$noticeBytes.Length)}finally{$stream.Dispose()}
        }
        Assert-Plain $noticePath
        if((Get-FileHash -LiteralPath $noticePath -Algorithm SHA256).Hash -ne $hashes[$notice]){throw 'Third-party notice verification failed'}
    }
    if(Test-Path -LiteralPath $folder){Assert-Package $folder}
    else{[IO.Directory]::Move($stage,$folder);$owned=$false}
    Assert-Package $folder
    if($current -eq $Version -and !$link.Arguments){Write-Output "Already active $Version";return}
    $legacy=$current -eq [version]'0.3.5.2'
    if($legacy -and $alreadyStaged){Write-Output "Already staged $Version, active $current";return}
    $keep=Join-Path $env:LOCALAPPDATA 'ScreenWeave\ShortcutArchive'
    $null=[IO.Directory]::CreateDirectory($keep)
    Assert-Plain $keep
    $backup=Join-Path $keep ("before-$Version-"+[Guid]::NewGuid().ToString('N')+'.lnk')
    [IO.File]::Copy($shortcut,$backup,$false)
    if((Get-LiveTrial).Id -ne $old.Id){throw 'Running build changed'}
    if($NextLaunch){
        if($legacy -or $current -ge $Version){throw 'Expected a newer managed build'}
        $login=Join-Path ([Environment]::GetFolderPath('Startup')) ($name+'.lnk')
        $paths=@($shortcut)
        if(Test-Path -LiteralPath $login){
            Assert-Plain $login
            $entry=$shell.CreateShortcut($login)
            $description=$name+' '+[char]0x00B7+' '+(-join ([char[]]@(0x767B,0x5F55,0x540E,0x5728,0x6258,0x76D8,0x8FD0,0x884C)))
            if($entry.TargetPath -ne $old.Path -or $entry.Arguments -cne '--background' -or $entry.Description -cne $description){throw 'Login shortcut is not managed by this copy'}
            $paths+=$login
        }
        $backups=@{};$written=@()
        try{
            foreach($p in $paths){
                $b=Join-Path $keep ("before-$Version-"+[Guid]::NewGuid().ToString('N')+'.lnk')
                [IO.File]::Copy($p,$b,$false)
                $backups[$p]=$b
                $currentLink=$shell.CreateShortcut($p)
                $expected=if($p -eq $login){'--background'}else{''}
                if($currentLink.TargetPath -ne $old.Path -or $currentLink.Arguments -cne $expected){throw 'Shortcut changed'}
                $currentLink.TargetPath=$target
                $currentLink.WorkingDirectory=$folder
                $currentLink.IconLocation=$target+',0'
                if((Get-FileHash -LiteralPath $p).Hash -ne (Get-FileHash -LiteralPath $b).Hash){throw 'Shortcut changed'}
                $written+=$p
                $currentLink.Save()
                $readBack=$shell.CreateShortcut($p)
                if($readBack.TargetPath -ne $target -or $readBack.Arguments -cne $expected){throw 'Staged shortcut mismatch'}
            }
        }catch{
            foreach($p in $written){[IO.File]::Copy($backups[$p],$p,$true)}
            throw
        }
        Write-Output "Staged $Version for next launch, active $current unchanged"
        return
    }
    if(!$legacy -and $current -lt $Version){
        $request=Start-Process -FilePath $target -ArgumentList @('--request-update',[string]$old.Id) -PassThru
        if(!$request.WaitForExit(18000)){throw 'Update request timed out'}
        if($request.ExitCode -eq 3){Write-Output "Deferred while busy, active $current";return}
        if($request.ExitCode -eq 2){throw 'Update rejected before connection (unexpected build, path, or version)'}
        if($request.ExitCode -eq 4){throw 'Update request could not be completed by the local receiver'}
        if($request.ExitCode -eq 6){throw 'The desktop process or its owner could not be verified. Current build retained.'}
        if($request.ExitCode -eq 7){throw 'The desktop did not respond. Current build retained.'}
        if($request.ExitCode -ne 0){throw "Update request failed, result code $($request.ExitCode)"}
        if(!$old.WaitForExit(12000)){throw 'Update accepted but previous desktop did not exit'}
        $ready=$false
        for($i=0;$i -lt 50;$i++){
            Start-Sleep -Milliseconds 250
            $live=@(Get-Process -Name ScreenWeave.Desktop -ErrorAction SilentlyContinue)
            if($live.Count -ne 1 -or $live[0].SessionId -ne $session -or $live[0].Path -ne $target){continue}
            $pipe=[IO.Pipes.NamedPipeClientStream]::new('.',('ScreenWeave.LocalUpdate.'+$live[0].Id),[IO.Pipes.PipeDirection]::InOut)
            try{$pipe.Connect(200);$ready=$true;break}catch [TimeoutException]{}finally{$pipe.Dispose()}
        }
        if(!$ready){throw 'Could not verify updated desktop receiver. Original shortcut retained.'}
    }
    if((Get-FileHash -LiteralPath $shortcut).Hash -ne (Get-FileHash -LiteralPath $backup).Hash){throw 'A newer shortcut is present'}
    $options=if($legacy){$stagedArgs}else{''}
    try{
        $link.TargetPath=$target
        $link.WorkingDirectory=$folder
        $link.IconLocation=$target+',0'
        $link.Arguments=$options
        $link.Save()
        $saved=$shell.CreateShortcut($shortcut)
        if($saved.TargetPath -ne $target -or $saved.Arguments -ne $options){throw 'Shortcut validation failed'}
    }catch{[IO.File]::Copy($backup,$shortcut,$true);throw}
    if($legacy){Write-Output "Staged $Version for next normal app launch, active $current"}
    else{Write-Output "Active $Version, same desktop session, receiver verified"}
}finally{
    if($owned -and [IO.Directory]::Exists($stage)){[IO.Directory]::Delete($stage,$true)}
}
