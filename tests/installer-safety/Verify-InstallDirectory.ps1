param([Parameter(Mandatory=$true)][string]$ResultDirectory,[string]$InstallerSourcePath,[switch]$ProbeOnly)
$ErrorActionPreference='Stop'
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$result=[IO.Path]::GetFullPath($ResultDirectory)
if(Test-Path -LiteralPath $result){throw 'Use a fresh fixture evidence directory'}
New-Item -ItemType Directory -Path $result|Out-Null
$iscc=Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'
if(!(Test-Path -LiteralPath $iscc)){$iscc=Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'}
if(!(Test-Path -LiteralPath $iscc)){throw 'Inno Setup6 is required for this Windows runtime fixture'}
$sourcePath=if($InstallerSourcePath){$InstallerSourcePath}else{Join-Path $repo 'installer\SiloInstaller.iss'}
$source=[IO.File]::ReadAllText($sourcePath)
$productionIdentity=[regex]::Match($source,'AppId=\{(\{[A-F0-9-]+\})').Groups[1].Value
$productionKey=[regex]::Match($source,'#define SiloUninstallKey "([^"]+)"').Groups[1].Value
if($productionKey){
 $updater=[IO.File]::ReadAllText((Join-Path $repo 'src\SiloPlayer\Services\WindowsAppUpdateInstaller.cs'))
 if(!$productionIdentity -or !$productionKey.EndsWith($productionIdentity+'_is1',[StringComparison]::OrdinalIgnoreCase) -or !$updater.Contains($productionIdentity+'_is1')){
  throw 'Production installer, guard and updater registration identities disagree'
 }
}
$begin=$source.IndexOf('[Code]')+6
$end=$source.IndexOf('procedure InstallWindowsAppRuntime;',$begin)
if($begin -lt 6 -or $end -lt $begin){throw 'Installer guard boundary missing'}
$guard=$source.Substring($begin,$end-$begin).Replace('function PrepareToInstall(','function GuardPrepareToInstall(')
$preflightStart=$source.IndexOf('function InitializeUninstall: Boolean;')
$preflightEnd=$source.IndexOf('function UninstallNeedRestart: Boolean;')
if($preflightStart -lt 0 -or $preflightEnd -le $preflightStart){throw 'Uninstall preflight boundary missing'}
$preflight=$source.Substring($preflightStart,$preflightEnd-$preflightStart)
$probePreflight=$preflight.Replace('function InitializeUninstall:','function GuardInitializeUninstall:')
$fixturePrepare=@'
function PrepareFixturePayload(var NeedsRestart: Boolean): String;
var Dir: String;
begin
  Dir := RemoveBackslashUnlessRoot(ExpandFileName(ExpandConstant('{app}')));
  Result := InstallLocationError(Dir, NeedsRestart);
  if Result = '' then Result := PrepareInstallPayload(Dir);
end;
'@
$key='Software\SiloInstallerSafetyTests\'+[Guid]::NewGuid().ToString('N')
$keyLiteral=$key.Replace('"','""')
$quoted=$result.Replace("'","''")
$scratch=Join-Path ([IO.Path]::GetTempPath()) ('silo-permissions-'+[Guid]::NewGuid().ToString('N'))
$scratchQuoted=$scratch.Replace("'","''")
$missingName='silo-permissions-'+[Guid]::NewGuid().ToString('N')
New-Item -ItemType Directory -Path $scratch|Out-Null
try {
$fixture=@"
#define MyAppExeName "SiloPlayer.exe"
#define MyAppName "Silo Desktop Player"
#define SiloUninstallKey "$keyLiteral"
[Setup]
AppId=SiloInstallerSafetyRuntimeProbe
AppName=Silo Installer Safety Runtime Probe
AppVersion=1.0
DefaultDirName=$result\target
OutputDir=$result
OutputBaseFilename=GuardProbe
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
Uninstallable=no
CreateUninstallRegKey=no
CreateAppDir=yes
DisableProgramGroupPage=yes
CloseApplications=no
RestartApplications=no
[Code]
$guard
$fixturePrepare
$probePreflight
function ProbeTickCount: Cardinal;
  external 'GetTickCount@kernel32.dll stdcall';

procedure SaveProtectionResult(const Name, Actual, Expected: String);
begin
  SaveStringToFile('$quoted\protection.txt', Name + ': ' + Actual + ' expected=' + Expected + #13#10, True);
  if Actual <> Expected then RaiseException(Name + ': expected ' + Expected + ', got ' + Actual);
end;

function ProbeHasPrivilegedOwner(const Path: String): Boolean;
var Owner, Acl, Descriptor: TWinPointer;
begin
  // SE_FILE_OBJECT and OWNER_SECURITY_INFORMATION.
  if GuardSecurityInfo(Path, 1, 1, Owner, 0, Acl, 0, Descriptor) <> 0 then
    RaiseException('Could not read the owner of ' + Path);
  try
    Result := PrivilegedInstallSid(Owner, False);
  finally
    GuardLocalFree(Descriptor);
  end;
end;

procedure ProbeDefaultOwner;
var Token, AdminSid: TWinPointer; User, Original: TInstallTokenSid; Required: Cardinal;
    Target, Sample, Verdict, Expected: String;
begin
  if GuardOpenProcessToken(GuardCurrentProcess, `$0088, Token) = 0 then
    RaiseException('Could not open the fixture token');
  try
    // TokenUser = 1. SYSTEM does not have an unprivileged user SID to simulate.
    if (GuardGetTokenInformation(Token, 1, User, SizeOf(User), Required) = 0) or
       (GuardGetTokenInformation(Token, TokenOwnerInformation, Original, SizeOf(Original), Required) = 0) then
      RaiseException('Could not read the fixture token');
    if PrivilegedInstallSid(User.Sid, False) then Exit;
    if GuardStringToSid('S-1-5-32-544', AdminSid) = 0 then RaiseException('Could not read the Administrators SID');
    try
      // The lowest-privilege probe may be launched with or without an elevated token.
      Expected := 'refused';
      if GuardSetTokenInformation(Token, TokenOwnerInformation, AdminSid, SizeOf(AdminSid)) <> 0 then
        Expected := 'privileged';
      if GuardSetTokenInformation(Token, TokenOwnerInformation, User.Sid, SizeOf(User.Sid)) = 0 then
        RaiseException('Could not set a user-owned default for the fixture token');
      Verdict := 'refused';
      if EnsurePrivilegedInstallOwner then
      begin
        Target := '$scratchQuoted\owner-probe';
        Sample := AddBackslash(Target) + 'payload.txt';
        if not CreateDir(Target) then RaiseException('Could not create the ownership fixture directory');
        try
          if not SaveStringToFile(Sample, 'fixture payload', False) then RaiseException('Could not create the ownership fixture file');
          if ProbeHasPrivilegedOwner(Target) and ProbeHasPrivilegedOwner(Sample) then Verdict := 'privileged'
          else Verdict := 'user-owned';
        finally
          DeleteFile(Sample);
          RemoveDir(Target);
        end;
      end;
    finally
      GuardLocalFree(AdminSid);
      if GuardSetTokenInformation(Token, TokenOwnerInformation, Original.Sid, SizeOf(Original.Sid)) = 0 then
        RaiseException('Could not restore the fixture token owner');
    end;
  finally
    GuardCloseHandle(Token);
  end;
  SaveProtectionResult('user-owned defaults for new install objects', Verdict, Expected);
end;

procedure ProbeProtection;
var ReferenceDir, Verdict: String; Exists, NeedsRepair: Boolean; Start: Cardinal; Index: Integer;
begin
  ProbeDefaultOwner;
  ReferenceDir := ExpandConstant('{commonpf64}\Common Files');
  if ProtectedInstallPath(ReferenceDir, False, Exists) and Exists and
     ProtectedInstallAcl(ReferenceDir, False, True) then Verdict := 'protected'
  else Verdict := 'not protected';
  SaveProtectionResult('Program Files directory', Verdict, 'protected');
  Start := ProbeTickCount;
  for Index := 1 to 1500 do
    if not ProtectedInstallAcl(ReferenceDir, False, True) then RaiseException('Program Files permissions changed');
  SaveStringToFile('$quoted\protection.txt', '1500 Program Files permission reads: ' +
    IntToStr(ProbeTickCount - Start) + ' ms (same directory, warm cache)' + #13#10, True);

  if ProtectedInstallDirectory('$scratchQuoted', True) then Verdict := 'protected'
  else Verdict := 'not protected';
  SaveProtectionResult('scratch folder', Verdict, 'not protected');
  if (InstallDestinationError(AddBackslash(ReferenceDir) + '$missingName', Exists, NeedsRepair) = '') and
     not Exists and not NeedsRepair then Verdict := 'can inherit protection'
  else Verdict := 'refused';
  SaveProtectionResult('missing folder under Program Files', Verdict, 'can inherit protection');
  if InstallDestinationError('$scratchQuoted\missing', Exists, NeedsRepair) = InstallParentError then
    Verdict := 'refused'
  else Verdict := 'allowed';
  SaveProtectionResult('missing folder under user-owned parent', Verdict, 'refused');
  if EmptyInstallDirectory('$scratchQuoted') then Verdict := 'empty'
  else Verdict := 'not empty';
  SaveProtectionResult('empty scratch folder', Verdict, 'empty');
  if not SaveStringToFile('$scratchQuoted\sample.txt', 'fixture data', False) then
    RaiseException('Could not create scratch file');
  if EmptyInstallDirectory('$scratchQuoted') then Verdict := 'empty'
  else Verdict := 'not empty';
  SaveProtectionResult('scratch folder with a file', Verdict, 'not empty');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var GuardResult, TestDir, InstallDir: String;
    Attributes, FileError, PathError: Cardinal;
begin
  if not FileExists('$quoted\protection.txt') then ProbeProtection;
  TestDir := '$quoted\pending';
  if not PendingOperationsTouchDirectory(TestDir, '\??\' + Uppercase(TestDir) + '\versions\SiloPlayer.exe' + #0 + #0) then
    RaiseException('A queued delete inside the install directory was not detected');
  if not PendingOperationsTouchDirectory(TestDir, '\??\' + TestDir + '-old\file' + #0 + '!\??\' + TestDir + #0) then
    RaiseException('A queued rename to the install directory was not detected');
  if PendingOperationsTouchDirectory(TestDir, '\??\' + TestDir + '-old\versions\SiloPlayer.exe' + #0 + #0) then
    RaiseException('A queued delete in a neighbouring directory was mistaken for a Silo file');
  Attributes := GuardFileAttributes('$quoted\native-missing.txt');
  FileError := DLLGetLastError;
  if Attributes <> `$FFFFFFFF then RaiseException('Missing fixture file unexpectedly exists');
  Attributes := GuardFileAttributes('$quoted\native-missing-parent\file.txt');
  PathError := DLLGetLastError;
  if Attributes <> `$FFFFFFFF then RaiseException('Missing fixture parent unexpectedly exists');
  SaveStringToFile('$quoted\native-errors.txt', IntToStr(FileError) + ',' + IntToStr(PathError), False);
  InstallDir := RemoveBackslashUnlessRoot(ExpandFileName(ExpandConstant('{app}')));
  if CompareText(ExtractFileName(InstallDir), 'registered') = 0 then
  begin
    // An upgrade shows no folder page: the registered installation is told to uninstall, not to choose a folder.
    GuardResult := GuardPrepareToInstall(NeedsRestart);
    if GuardResult = InstallNotEmptyError then GuardResult := 'refused, told to uninstall first'
    else if GuardResult = InstallParentError then GuardResult := 'refused, told to choose another folder'
    else GuardResult := 'allowed';
    SaveProtectionResult('silent upgrade of a registered installation under unprotected ancestor', GuardResult, 'refused, told to uninstall first');
    if GuardInitializeUninstall and not RunOwnedUninstall then GuardResult := 'allowed, launcher skipped'
    else GuardResult := 'failed';
    SaveProtectionResult('unprotected uninstall preflight', GuardResult, 'allowed, launcher skipped');
  end;
  if CompareText(ExtractFileName(InstallDir), 'copied-executable') = 0 then
  begin
    GuardResult := GuardPrepareToInstall(NeedsRestart);
    if GuardResult = InstallParentError then GuardResult := 'refused, told to choose another folder'
    else if GuardResult = InstallNotEmptyError then GuardResult := 'refused, told to uninstall first'
    else GuardResult := 'allowed';
    SaveProtectionResult('silent prepare of an unregistered folder under unprotected ancestor', GuardResult, 'refused, told to choose another folder');
  end;
  GuardResult := PrepareFixturePayload(NeedsRestart);
  if GuardResult = '' then SaveStringToFile('$quoted\verdict.txt', 'allowed', False)
  else SaveStringToFile('$quoted\verdict.txt', 'refused', False);
  Result := 'Isolated validation is complete. This fixture never installs files.';
end;
"@
[IO.File]::WriteAllText("$result\GuardProbe.iss",$fixture)
& $iscc "$result\GuardProbe.iss" *> "$result\compile.log"
if($LASTEXITCODE -ne 0){Get-Content "$result\compile.log" -Tail 15;throw 'Guard fixture compile failed'}
$cases=@(
 @{name='new';expected='allowed'},
 @{name='empty';expected='allowed'},
 @{name='foreign';expected='refused'},
 @{name='generic-uninstall';expected='refused'},
 @{name='copied-executable';expected='refused'},
 @{name='wrong-registration';expected='refused'},
 @{name='registered-link';expected='refused'},
 @{name='registered';expected='allowed'},
 # What an uninstall left in the owner's folder (2026-11-26): only the updater's private layout.
 @{name='silo-leftover';expected='allowed'},
 @{name='silo-leftover-foreign';expected='refused'},
 @{name='silo-leftover-linked';expected='refused'},
 # An upgrade's overwritten uninstall log never lists folders that already existed: only empty ones remain.
 @{name='empty-folders';expected='allowed'},
 @{name='versions-without-marker';expected='refused'}
)
$receipts=@();$links=@()
try {
 foreach($case in $cases){
  $target=Join-Path $result $case.name
  if(!$target.StartsWith($result+'\',[StringComparison]::OrdinalIgnoreCase)){throw 'Fixture target escaped its dedicated root'}
  if($case.name -ne 'new'){New-Item -ItemType Directory -Path $target|Out-Null}
  if($case.name -notin @('new','empty','silo-leftover','silo-leftover-linked','empty-folders','versions-without-marker')){[IO.File]::WriteAllText("$target\unrelated.txt",'preserve this synthetic file')}
  if($case.name -eq 'empty-folders'){New-Item -ItemType Directory -Path "$target\Assets","$target\versions\1.2.1660.0"|Out-Null}
  if($case.name -eq 'versions-without-marker'){
   New-Item -ItemType Directory -Path "$target\versions\1.2.1759.0"|Out-Null
   [IO.File]::WriteAllText("$target\versions\1.2.1759.0\unrelated.txt",'preserve this synthetic file')
  }
  if($case.name -like 'silo-leftover*'){
   $authority=Join-Path $target ('.silo-update\authority\'+[Guid]::NewGuid().ToString('N'))
   New-Item -ItemType Directory -Path $authority|Out-Null
   [IO.File]::WriteAllText((Join-Path $authority (('A'*64)+'.manifest.json')),'{}')
   New-Item -ItemType Directory -Path (Join-Path $target ('.silo-update\staging\'+[Guid]::NewGuid().ToString('N')+'\bootstrap'))|Out-Null
   New-Item -ItemType Directory -Path "$target\versions\1.2.1759.0" -Force|Out-Null
   [IO.File]::WriteAllText("$target\versions\1.2.1759.0\SiloPlayer.dll",'synthetic leftover; never executed')
   New-Item -ItemType Directory -Path "$target\Assets"|Out-Null
  }
  if($case.name -eq 'silo-leftover-linked'){
   $outside=Join-Path $result 'leftover-link-target'
   New-Item -ItemType Directory -Path $outside -Force|Out-Null
   [IO.File]::WriteAllText("$outside\unrelated.txt",'preserve this synthetic file')
   $link="$target\versions\linked";$links+=@($link)
   New-Item -ItemType Junction -Path $link -Value $outside|Out-Null
  }
  if($case.name -eq 'generic-uninstall'){[IO.File]::WriteAllText("$target\unins000.dat",'another application')}
  if($case.name -in @('copied-executable','wrong-registration','registered-link','registered')){[IO.File]::WriteAllText("$target\SiloPlayer.exe",'synthetic; never executed')}
  if($case.name -in @('wrong-registration','registered-link','registered')){
   $registry=[Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::CurrentUser,[Microsoft.Win32.RegistryView]::Registry64)
   $location=if($case.name -eq 'wrong-registration'){Join-Path $result 'other-location'}else{$target}
   try {$entry=$registry.CreateSubKey($key);try{$entry.SetValue('InstallLocation',$location)}finally{$entry.Dispose()}}finally{$registry.Dispose()}
  }
  if($case.name -eq 'registered-link'){
   $link=Join-Path $target 'linked-data';$links+=@($link)
   New-Item -ItemType Junction -Path $link -Value (Join-Path $result 'foreign')|Out-Null
  }
  $verdict="$result\verdict.txt"
  if(Test-Path -LiteralPath $verdict){Remove-Item -LiteralPath $verdict}
  $process=Start-Process -FilePath "$result\GuardProbe.exe" -WindowStyle Hidden -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/SP-','/NORESTART',('/DIR="'+$target+'"'),('/LOG="'+$result+'\'+$case.name+'.log"')) -PassThru
  if(!$process.WaitForExit(30000)){throw 'Isolated guard probe did not finish'}
  if(!(Test-Path -LiteralPath $verdict)){
   if(Test-Path -LiteralPath "$result\protection.txt"){Get-Content -LiteralPath "$result\protection.txt"}
   throw "No native guard verdict for $($case.name); exit=$($process.ExitCode)"
  }
  $actual=[IO.File]::ReadAllText($verdict)
  if($case.name -eq 'registered'){
   $preflightLog=[IO.File]::ReadAllText("$result\registered.log")
   if(!$preflightLog.Contains('The installation folder is not protected; continuing uninstall without launcher cleanup.') -or
      $preflightLog.Contains('Silo uninstall preflight could not start')){
    throw 'The dry uninstall preflight did not skip the launcher'
   }
  }
  if([IO.File]::ReadAllText("$result\native-errors.txt") -ne '2,3'){throw 'Inno did not capture ERROR_FILE_NOT_FOUND/ERROR_PATH_NOT_FOUND immediately after the native calls'}
  $preserved=if($case.name -eq 'silo-leftover'){
   # Allowed only after Setup removed the proven leftovers; nothing else is required to go.
   !(Test-Path -LiteralPath "$target\.silo-update") -and !(Test-Path -LiteralPath "$target\versions")
  }elseif($case.name -eq 'silo-leftover-linked'){
   ([IO.File]::ReadAllText("$result\leftover-link-target\unrelated.txt") -eq 'preserve this synthetic file') -and (Test-Path -LiteralPath "$target\.silo-update")
  }elseif($case.name -eq 'empty-folders'){
   Test-Path -LiteralPath "$target\Assets"
  }elseif($case.name -eq 'versions-without-marker'){
   [IO.File]::ReadAllText("$target\versions\1.2.1759.0\unrelated.txt") -eq 'preserve this synthetic file'
  }else{
   $case.name -in @('new','empty') -or ([IO.File]::ReadAllText("$target\unrelated.txt") -eq 'preserve this synthetic file')
  }
  $receipts += [pscustomobject]@{name=$case.name;expected=$case.expected;actual=$actual;preserved=$preserved;passed=($actual -eq $case.expected -and $preserved);exitCode=$process.ExitCode}
 }
}finally{
 foreach($link in $links){if((Test-Path -LiteralPath $link) -and ((Get-Item -LiteralPath $link -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)){[IO.Directory]::Delete($link)}}
 $registry=[Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::CurrentUser,[Microsoft.Win32.RegistryView]::Registry64)
 try{$registry.DeleteSubKeyTree($key,$false)}finally{$registry.Dispose()}
}
$receipts|ConvertTo-Json -Depth 5|Set-Content "$result\receipt.json"
Get-Content -LiteralPath "$result\protection.txt"
$receipts|ForEach-Object{Write-Output (($_.name)+': '+($_.actual)+' expected='+($_.expected))}
if(@($receipts|Where-Object{!$_.passed}).Count){throw 'Installer directory guard regression'}
if($ProbeOnly){return}

# Exercise install/upgrade/uninstall order with an unrelated fixture AppId,
# dummy files and lowest privileges. No app, SDK, firewall, protocol or shortcut
# actions from the production installer are included.
$fullId='SiloInstallerSafety-'+[Guid]::NewGuid().ToString('N')
$fullKey='Software\Microsoft\Windows\CurrentVersion\Uninstall\'+$fullId+'_is1'
$fullTarget=Join-Path $result 'full-install'
[IO.File]::WriteAllText("$result\dummy-payload.bin",'synthetic payload; never executed')
$fullGuard=$guard+$fixturePrepare+@'

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  // Exercise the payload lifecycle with dummy files under lowest privileges.
  // The no-install probe above exercises the machine destination checks.
  Result := PrepareFixturePayload(NeedsRestart);
end;
'@
$installDelete=[regex]::Match($source,'(?ms)^\[InstallDelete\]\s*\r?\n(.*?)(?=^\[|\z)').Value
$uninstallLogMode=[regex]::Match($source,'(?m)^UninstallLogMode=.*$').Value
$fullTemplate=@"
#define MyAppExeName "SiloPlayer.exe"
#define MyAppName "Silo Desktop Player"
#define SiloUninstallKey "$fullKey"
[Setup]
AppId=$fullId
AppName=Silo Isolated Safety Fixture
AppVersion=1.0
DefaultDirName=$fullTarget
OutputDir=$result
OutputBaseFilename=FullFixturePLACEHOLDER
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CreateAppDir=yes
DisableProgramGroupPage=yes
CloseApplications=no
RestartApplications=no
UNINSTALL_LOG_MODE_PLACEHOLDER
INSTALL_DELETE_PLACEHOLDER
[Files]
Source: "$result\dummy-payload.bin"; DestDir: "{app}"; DestName: "SiloPlayer.exe"
VERSION_PLACEHOLDER
UNINSTALL_PLACEHOLDER
[Code]
$fullGuard
"@
foreach($variant in @('Legacy','Current')){
 $delete=if($variant -eq 'Legacy'){"[UninstallDelete]`nType: filesandordirs; Name: `"{app}`""}else{''}
 $installDeleteSection=if($variant -eq 'Legacy'){"[InstallDelete]`nType: filesandordirs; Name: `"{app}\*`""}else{$installDelete}
 $versionFile=if($variant -eq 'Current'){"Source: `"$result\dummy-payload.bin`"; DestDir: `"{app}\versions\1.2.999.0`"; DestName: `"SiloPlayer.exe`""}else{''}
 $logMode=if($variant -eq 'Current'){$uninstallLogMode}else{''}
 $script=$fullTemplate.Replace('FullFixturePLACEHOLDER','FullFixture'+$variant).Replace('UNINSTALL_PLACEHOLDER',$delete).Replace('INSTALL_DELETE_PLACEHOLDER',$installDeleteSection).Replace('VERSION_PLACEHOLDER',$versionFile).Replace('UNINSTALL_LOG_MODE_PLACEHOLDER',$logMode)
 if($variant -eq 'Current'){$script+="`n$preflight"}
 [IO.File]::WriteAllText("$result\FullFixture$variant.iss",$script)
 & $iscc "$result\FullFixture$variant.iss" *> "$result\full-$variant-compile.log"
 if($LASTEXITCODE -ne 0){throw "Isolated $variant fixture did not compile"}
}
foreach($variant in @('Legacy','Current')){
 if($variant -eq 'Current'){
  [IO.File]::WriteAllText("$fullTarget\unknown-old-runtime.dll",'unknown legacy file; preserve')
  [IO.File]::WriteAllText("$fullTarget\keep-through-upgrade.txt",'preserve unknown addition through migration')
 }
 $process=Start-Process -FilePath "$result\FullFixture$variant.exe" -WindowStyle Hidden -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/SP-','/NORESTART',('/DIR="'+$fullTarget+'"'),('/LOG="'+$result+'\full-'+$variant+'.log"')) -PassThru
 if(!$process.WaitForExit(30000) -or $process.ExitCode -ne 0){throw "Isolated $variant installation failed"}
 if(!(Test-Path -LiteralPath "$fullTarget\SiloPlayer.exe")){throw 'Isolated fixture payload missing'}
}
if(!(Test-Path -LiteralPath "$fullTarget\unknown-old-runtime.dll") -or !(Test-Path -LiteralPath "$fullTarget\keep-through-upgrade.txt")){
 throw 'Side-by-side migration erased files that are not in its owned inventory'
}
if(!(Test-Path -LiteralPath "$fullTarget\versions\1.2.999.0\SiloPlayer.exe")){throw 'Versioned dummy client was not installed'}
function Invoke-FixtureUninstall([string]$LogName) {
 $process=Start-Process -FilePath "$fullTarget\unins000.exe" -WindowStyle Hidden -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',('/LOG="'+$result+'\'+$LogName+'"')) -PassThru
 if(!$process.WaitForExit(30000) -or $process.ExitCode -ne 0){throw 'Isolated uninstall failed'}
 # Inno's installed stub may return while its temporary child still owns the
 # uninstall log. Wait for actual successful completion and the closed handle;
 # otherwise the xUnit caller races that child while removing its evidence root.
 $logFinished=$false
 $logDeadline=[DateTime]::UtcNow.AddSeconds(5)
 do {
  try {
   $stream=[IO.File]::Open("$result\$LogName",[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::None)
   try {$reader=New-Object IO.StreamReader($stream);try{$text=$reader.ReadToEnd()}finally{$reader.Dispose()}}finally{$stream.Dispose()}
   $logFinished=$text.Contains('Uninstallation process succeeded.') -and $text.Contains('Log closed.')
  } catch [IO.IOException] { }
  if(!$logFinished){[Threading.Thread]::Sleep(20)}
 } until($logFinished -or [DateTime]::UtcNow -ge $logDeadline)
 if(!$logFinished){throw 'The isolated uninstall child did not finish and close its log'}
 # The child removes its own uninstaller copy last; allow it a moment.
 $folderDeadline=[DateTime]::UtcNow.AddSeconds(10)
 while((Test-Path -LiteralPath $fullTarget) -and [DateTime]::UtcNow -lt $folderDeadline){[Threading.Thread]::Sleep(50)}
}
function Get-FixtureRemainder {
 if(!(Test-Path -LiteralPath $fullTarget)){return 'nothing'}
 return ((Get-ChildItem -LiteralPath $fullTarget -Recurse -Force | ForEach-Object {$_.FullName.Substring($fullTarget.Length+1)}) -join ', ')
}
# Uninstall removes everything (owner decision, 2026-11-26): what the app or updater created in its
# version and control folders, and an unrelated file in the dedicated folder. A junction inside the
# folder is removed as a link; the folder it points to keeps its content.
$linkTarget=Join-Path $result 'uninstall-link-target'
New-Item -ItemType Directory -Path $linkTarget|Out-Null
[IO.File]::WriteAllText("$linkTarget\outside.txt",'outside the installation; preserve')
New-Item -ItemType Junction -Path "$fullTarget\linked-out" -Value $linkTarget|Out-Null
[IO.File]::WriteAllText("$fullTarget\versions\1.2.999.0\app-created.txt",'created by the app at runtime')
New-Item -ItemType Directory -Path ("$fullTarget\.silo-update\authority\"+[Guid]::NewGuid().ToString('N'))|Out-Null
New-Item -ItemType Directory -Path ("$fullTarget\.silo-update\staging\"+[Guid]::NewGuid().ToString('N')+'\bootstrap')|Out-Null
[IO.File]::WriteAllText("$fullTarget\foreign-on-uninstall.txt",'unrelated file in the dedicated folder')
Invoke-FixtureUninstall 'full-uninstall.log'
$uninstallLog=[IO.File]::ReadAllText("$result\full-uninstall.log")
if(!$uninstallLog.Contains('The installation folder is not protected; continuing uninstall without launcher cleanup.') -or
   $uninstallLog.Contains('Silo uninstall preflight could not start') -or $uninstallLog.Contains('Silo uninstall cleanup')){
 throw 'Uninstall did not skip the launcher and continue with Inno cleanup in the unprotected folder'
}
if(Test-Path -LiteralPath $fullTarget){throw ('Uninstall left the installation folder: '+(Get-FixtureRemainder))}
if([IO.File]::ReadAllText("$linkTarget\outside.txt") -ne 'outside the installation; preserve'){throw 'Uninstall deleted through a junction'}
# A later install over leftovers of a newer version (what an older uninstaller leaves) proceeds,
# removes those leftovers and installs; the next uninstall again removes the folder.
New-Item -ItemType Directory -Path ("$fullTarget\.silo-update\staging\"+[Guid]::NewGuid().ToString('N')+'\bootstrap')|Out-Null
New-Item -ItemType Directory -Path "$fullTarget\versions\1.2.1759.0"|Out-Null
[IO.File]::WriteAllText("$fullTarget\versions\1.2.1759.0\SiloPlayer.dll",'newer leftover; never executed')
$process=Start-Process -FilePath "$result\FullFixtureCurrent.exe" -WindowStyle Hidden -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/SP-','/NORESTART',('/DIR="'+$fullTarget+'"'),('/LOG="'+$result+'\full-over-leftovers.log"')) -PassThru
if(!$process.WaitForExit(30000) -or $process.ExitCode -ne 0){throw 'Install over leftovers failed'}
if(!(Test-Path -LiteralPath "$fullTarget\versions\1.2.999.0\SiloPlayer.exe") -or (Test-Path -LiteralPath "$fullTarget\versions\1.2.1759.0") -or
 (Test-Path -LiteralPath "$fullTarget\.silo-update\staging")){throw ('Install over leftovers did not replace them: '+(Get-FixtureRemainder))}
Invoke-FixtureUninstall 'full-uninstall-after-leftovers.log'
if(Test-Path -LiteralPath $fullTarget){throw ('Second uninstall left the installation folder: '+(Get-FixtureRemainder))}
$hash=[Security.Cryptography.SHA256]::Create();$stream=[IO.File]::OpenRead($sourcePath)
try{$sourceHash=[BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-','')}finally{$stream.Dispose();$hash.Dispose()}
[pscustomobject]@{appId=$fullId;setupPrivileges='lowest';sourceSha256=$sourceHash;productionIdentityMatchesUpdater=$true;freshInstall=$true;registeredUpgrade=$true;foreignFilePreservedOnUpgrade=$true;versionedPayloadRemoved=$true;installFolderRemovedOnUninstall=$true;linkTargetPreservedOnUninstall=$true;installedOverLeftovers=$true;uninstallLogClosedBeforeCleanup=$true;launcherSkippedForUnprotectedFolder=$true;productionAppChanged=$false}|ConvertTo-Json|Set-Content "$result\install-upgrade-uninstall.json"
Write-Output 'PASS: isolated fresh install and registered migration keep unrelated additions; uninstall removes the dedicated folder without following links; a reinstall over leftovers proceeds.'
}finally{
 foreach($name in @('GuardProbe.exe','FullFixtureLegacy.exe','FullFixtureCurrent.exe')){
  $output=Join-Path $result $name
  if(Test-Path -LiteralPath $output){Remove-Item -LiteralPath $output}
 }
 $sample=Join-Path $scratch 'sample.txt'
 if(Test-Path -LiteralPath $sample){Remove-Item -LiteralPath $sample}
 [IO.Directory]::Delete($scratch)
}
