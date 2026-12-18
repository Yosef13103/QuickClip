# Hosted-only real released application, embedded worker and candidate installer.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Default','Alternate')][string]$Layout,
    [Parameter(Mandatory)][string]$CandidateSetup,
    [Parameter(Mandatory)][string]$CandidatePayload,
    [ValidateSet('1.2.0','1.2.2','1.3.2')][string]$ReleasedVersion = '1.2.0',
    [ValidateSet('1.2.1','1.3.1','1.3.2','1.3.3','1.3.4')][string]$CandidateVersion = '1.2.1',
    [switch]$ExpectMuninnTransfer
)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Disposable GitHub-hosted runner only.' }
$installKey = 'HKCU:\Software\QuickClip Personal\Install'
$uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{90FB3786-4F27-41D1-B7D6-44E671DE28CA}_is1'
$profile = Join-Path $env:APPDATA 'QuickClip Personal'
$local = Join-Path $env:LOCALAPPDATA 'QuickClip Personal'
$default = Join-Path $env:LOCALAPPDATA 'Programs\QuickClip Personal'
if ((Test-Path $installKey) -or (Test-Path $uninstallKey) -or (Test-Path $profile) -or
    (Test-Path $local) -or (Test-Path $default) -or (Get-Process QuickClip -ErrorAction SilentlyContinue) -or $env:QUICKCLIP_PERSONAL_DATA_DIR) { throw 'Unused installed Personal profile required.' }
$CandidateSetup = (Resolve-Path -LiteralPath $CandidateSetup).Path
$CandidatePayload = (Resolve-Path -LiteralPath $CandidatePayload).Path
$version = $CandidateVersion
if ([version]$CandidateVersion -le [version]$ReleasedVersion) { throw 'Candidate must be newer than released baseline.' }
if ([IO.Path]::GetFileName($CandidateSetup) -cne "QuickClip-Personal-$version-setup.exe") { throw 'Wrong fixture candidate package.' }
$info = [Diagnostics.FileVersionInfo]::GetVersionInfo($CandidateSetup)
if ($info.FileVersion.Trim() -ne "$version.0" -or $info.FileDescription.TrimEnd() -ne 'QuickClip Personal setup (in-place update v1)') { throw 'Candidate setup identity/protocol differs.' }
$scratch = Join-Path $env:RUNNER_TEMP ('quickclip-released-upgrade-'+[Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $scratch
$destination = $default
$drive = $null
$parent = $worker = $restarted = $null
$stage = $null
$oldSetup = Join-Path $scratch "QuickClip-Personal-$ReleasedVersion-setup.exe"
function Wait-Until([scriptblock]$Condition, [int]$Seconds, [string]$Failure) {
    $until = [DateTime]::UtcNow.AddSeconds($Seconds)
    do { if (& $Condition) { return }; Start-Sleep -Milliseconds 200 } while ([DateTime]::UtcNow -lt $until)
    throw $Failure
}
function Invoke-Setup([string]$File, [string]$Arguments) {
    $proc = Start-Process -FilePath $File -ArgumentList $Arguments -PassThru
    try {
        if (!$proc.WaitForExit(180000)) { $proc.Kill($true); throw 'Fixture setup timed out.' }
        if ($proc.ExitCode -ne 0) { throw "Fixture setup failed ($($proc.ExitCode))." }
    } finally { $proc.Dispose() }
}
function Assert-Installed([string]$Expected) {
    $reg = Get-ItemProperty -LiteralPath $installKey
    $unreg = Get-ItemProperty -LiteralPath $uninstallKey
    $exeInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
    if ($reg.Executable -ine $exe -or $unreg.InstallLocation -ine ($destination+'\') -or
        $unreg.DisplayVersion -cne $Expected -or $exeInfo.ProductName -cne 'QuickClip Personal' -or
        $exeInfo.FileVersion.Trim() -ne "$Expected.0") { throw "Unexpected installed identity for $Expected." }
}
function Quit-Fixture([Diagnostics.Process]$Process) {
    # The released app checks the installer lease before routing CLI arguments.
    # Send the same --quit IPC message directly, after checking the actual parent.
    # This only runs in the previously verified clean disposable profile.
    if ($Process.HasExited -or $Process.MainModule.FileName -ine $exe) { throw 'Wrong fixture process.' }
    $null = $Process.Handle
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', ('QuickClip.Personal.Instance.'+[Environment]::UserName), [IO.Pipes.PipeDirection]::Out)
    try {
        $pipe.Connect(10000)
        $bytes = [Text.Encoding]::UTF8.GetBytes('--quit')
        $pipe.Write($bytes,0,$bytes.Length)
    } finally { $pipe.Dispose() }
    if (!$Process.WaitForExit(30000)) { throw "Application PID $($Process.Id) did not exit in time." }
    if ($Process.ExitCode -ne 0) { throw "Application PID $($Process.Id) exited with code $($Process.ExitCode)." }
}

try {
    if ($Layout -eq 'Alternate') {
        $used = @(Get-PSDrive -PSProvider FileSystem | ForEach-Object Name)
        $letter = @('Q','R','S','T','U','V','W','X','Y','Z') | Where-Object {$_ -notin $used} | Select-Object -First 1
        if (!$letter) { throw 'No free fixture drive letter.' }
        $drive = $letter+':'
        subst.exe $drive $scratch
        if ($LASTEXITCODE) { throw 'Could not create alternate fixture drive.' }
        $destination = "$drive\Games With Spaces\QuickClip Personal"
    }
    $exe = Join-Path $destination 'QuickClip.exe'
    $releasedPin = switch ($ReleasedVersion) {
        '1.2.0' { @{ Size=134864259; Sha256='087bc18fbc57930f1c3bfca53720562ee8a2ae2184443650cd2091fe2291e916' } }
        '1.2.2' { @{ Size=134857168; Sha256='14f90c04db9c57b63793be8ec6147ad3281451a148a21417164cff29d76c793e' } }
        '1.3.2' { @{ Size=134988074; Sha256='8bf7aacdbee876d4627297a8dff5fd096654f37e0880201371868c312a980de6' } }
        default { throw 'Unpinned released baseline.' }
    }
    $releasedUrl = "https://github.com/Yosef13103/QuickClip/releases/download/personal-v$ReleasedVersion/QuickClip-Personal-$ReleasedVersion-setup.exe"
    Invoke-WebRequest -Uri $releasedUrl -OutFile $oldSetup -TimeoutSec 180
    if ((Get-Item -LiteralPath $oldSetup).Length -ne $releasedPin.Size -or
        (Get-FileHash -LiteralPath $oldSetup -Algorithm SHA256).Hash -ine $releasedPin.Sha256) {
        throw 'Released installer digest/length mismatch.'
    }
    $installArgs = '/SP- /VERYSILENT /SUPPRESSMSGBOXES /NORESTART'
    if ($Layout -eq 'Alternate') { $installArgs += ' /DIR="'+$destination+'"' }
    Invoke-Setup $oldSetup $installArgs
    Assert-Installed $ReleasedVersion
    $acl = (Get-Acl -LiteralPath $destination).Sddl
    # Read released resource without loading/executing its managed assembly.
    $helper = Join-Path $scratch 'ExtractWorker.cs'
    @'
using System;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using var pe = new PEReader(File.OpenRead(args[0]));
var md = pe.GetMetadataReader();
foreach (var h in md.ManifestResources)
{
    var r = md.GetManifestResource(h);
    if (md.GetString(r.Name) != "QuickClip.PersonalInstall.ps1" || !r.Implementation.IsNil) continue;
    var section = pe.GetSectionData(pe.PEHeaders.CorHeader!.ResourcesDirectory.RelativeVirtualAddress);
    int offset = checked((int)r.Offset);
    var reader = section.GetReader(offset, section.Length-offset);
    int size = reader.ReadInt32();
    if (size <= 0 || size > reader.RemainingBytes) throw new InvalidDataException("Invalid worker resource.");
    File.WriteAllBytes(args[1], reader.ReadBytes(size));
    return;
}
throw new InvalidDataException("Released worker resource missing.");
'@ | Set-Content -LiteralPath $helper -Encoding utf8
    $stage = Join-Path (Join-Path $local 'updates') ([Guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $stage -Force
    $script = Join-Path $stage 'install.ps1'
    $helperProject = Join-Path $scratch 'ExtractWorker.csproj'
    [IO.File]::WriteAllText($helperProject, '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup><ItemGroup><Compile Include="ExtractWorker.cs" /></ItemGroup></Project>')
    dotnet run --project $helperProject -- (Join-Path $destination 'QuickClip.dll') $script
    if ($LASTEXITCODE -or !(Test-Path -LiteralPath $script -PathType Leaf)) { throw 'Released worker extraction failed.' }
    Write-Host "Exact released worker SHA256: $((Get-FileHash -LiteralPath $script).Hash)"
    $package = Join-Path $stage ([IO.Path]::GetFileName($CandidateSetup))
    Copy-Item -LiteralPath $CandidateSetup -Destination $package
    $size = (Get-Item -LiteralPath $package).Length
    $hash = (Get-FileHash -LiteralPath $package).Hash
    if ($hash -ne (Get-FileHash -LiteralPath $CandidateSetup).Hash) { throw 'Fixture package copy differs.' }
    $clips = Join-Path $scratch 'fixture-clips'
    $null = New-Item -ItemType Directory -Path $clips, $profile -Force
    $sentinel = Join-Path $clips 'library-sentinel.txt'
    [IO.File]::WriteAllText($sentinel,'keep this fixture unchanged')
    $sentinelHash = (Get-FileHash -LiteralPath $sentinel).Hash
    $settings = Join-Path $profile 'settings.json'
    [IO.File]::WriteAllText($settings,(@{
        RecordingEnabled=$false; EnableReplayOnStartup=$false; ReplayOnboardingCompleted=$true
        CheckForUpdates=$false; StartInTray=$true; GuidedSetupStep=$null
        BufferSeconds=47; ClipsFolder=$clips; SeenVersion=$version
        Games=@{EnabledLaunchers=@(); DiscoverSteam=$false; DiscoverEpic=$false; DiscoverGog=$false}
    } | ConvertTo-Json -Depth 5))
    if ($ExpectMuninnTransfer) {
        $null=New-Item -ItemType Directory -Path $local -Force
        Set-Content -LiteralPath (Join-Path $local 'quickclip.log') -Value 'obsolete diagnostics'
        $seedSource=Join-Path $scratch 'SeedLibrary.cs'
        $seedProject=Join-Path $scratch 'SeedLibrary.csproj'
        Set-Content -LiteralPath $seedSource -Encoding utf8 -Value @(
            'using System; using System.IO; using System.Reflection; using System.Runtime.Loader; using System.Runtime.InteropServices; using System.Data.Common;',
            'string folder=Path.GetDirectoryName(args[0])!;',
            'AssemblyLoadContext.Default.Resolving += (context,name) => { string file=Path.Combine(folder,name.Name+".dll"); return File.Exists(file)?context.LoadFromAssemblyPath(file):null; };',
            'string sqlite=Path.Combine(folder,"e_sqlite3.dll"); if(File.Exists(sqlite)) NativeLibrary.Load(sqlite);',
            'var assembly=Assembly.LoadFrom(args[0]); var type=assembly.GetType("QuickClip.Library.LibraryDatabase",true)!;',
            'var db=Activator.CreateInstance(type,args[1]); using var connection=(DbConnection)type.GetMethod("Open")!.Invoke(db,null)!;',
            'using var cmd=connection.CreateCommand();cmd.CommandText="INSERT INTO tags(name,name_key) VALUES (''Keep'',''KEEP'')";cmd.ExecuteNonQuery();'
        )
        Set-Content -LiteralPath $seedProject -Value '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0-windows</TargetFramework><UseWPF>true</UseWPF><EnableDefaultCompileItems>false</EnableDefaultCompileItems><PlatformTarget>x64</PlatformTarget></PropertyGroup><ItemGroup><Compile Include="SeedLibrary.cs" /></ItemGroup></Project>'
        $db=Join-Path $local 'library\clips.sqlite3'
        dotnet run --project $seedProject -- (Join-Path $destination 'QuickClip.dll') $db
        if($LASTEXITCODE -or !(Test-Path -LiteralPath $db)){throw 'Could not seed the actual released library schema'}
    }
    $parent = Start-Process -FilePath $exe -ArgumentList '--tray' -PassThru
    Wait-Until {
        if ($parent.HasExited) { throw 'Released application exited before readiness.' }
        try { $m = [Threading.Mutex]::OpenExisting('Local\QuickClip.Personal.Instance'); $m.Dispose(); return $true }
        catch [Threading.WaitHandleCannotBeOpenedException] { return $false }
    } 30 'Released application did not acquire its primary instance.'
    Start-Sleep -Seconds 2
    if ($ExpectMuninnTransfer) {
        $shared = Join-Path ([Environment]::GetFolderPath('MyVideos')) 'QuickClip Personal Shared'
        $null=New-Item -ItemType Directory -Path $shared -Force
        1..5 | ForEach-Object { Set-Content -LiteralPath (Join-Path $shared "$_.mp4") -Value "shared fixture $_" }
        $sharedProof = @(Get-ChildItem $shared -File | Get-FileHash)
        $runKey='HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
        if (!(Test-Path $runKey)) {$null=New-Item -Path $runKey -Force}
        Set-ItemProperty -LiteralPath $runKey -Name 'QuickClip Personal' -Value ('"{0}" --windows-startup' -f $exe)
    }
    $plan = @{Executable=$exe; Package=[IO.Path]::GetFileName($package); Size=$size; Sha256=$hash
        CurrentVersion=$ReleasedVersion; Version=$version; ParentId=$parent.Id; ParentStart=$parent.StartTime.ToFileTimeUtc().ToString()}
    [IO.File]::WriteAllText((Join-Path $stage 'plan.json'),($plan | ConvertTo-Json))
    $psi = [Diagnostics.ProcessStartInfo]::new((Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'))
    $psi.UseShellExecute=$false
    $psi.CreateNoWindow=$true
    foreach ($arg in @('-NoProfile','-NonInteractive','-STA','-ExecutionPolicy','Bypass','-File',$script)) { $psi.ArgumentList.Add($arg) }
    $worker = [Diagnostics.Process]::Start($psi)
    Wait-Until {
        if ($worker.HasExited -or (Test-Path -LiteralPath (Join-Path $stage 'error.txt'))) { throw 'Released worker failed before readiness.' }
        Test-Path -LiteralPath (Join-Path $stage 'ready')
    } 90 'Released worker never signaled readiness.'
    # Instrumented approval; actual ordinary application shutdown and released worker.
    [IO.File]::WriteAllText((Join-Path $stage 'commit'),'')
    Start-Sleep -Milliseconds 500
    if ($parent.HasExited -or (Test-Path -LiteralPath (Join-Path $stage 'setup.log'))) { throw 'Setup started before old app shutdown.' }
    Assert-Installed $ReleasedVersion
    Quit-Fixture $parent
    Wait-Until {
        if (Test-Path -LiteralPath (Join-Path $stage 'error.txt')) { throw 'Released worker reported a failure.' }
        $worker.HasExited
    } 240 'Released worker did not finish.'
    if ($worker.ExitCode -ne 0) { throw "Released worker exited $($worker.ExitCode)." }
    if ($ExpectMuninnTransfer) {
        $migration = Join-Path $env:LOCALAPPDATA 'Muninn Migration'
        Wait-Until {
            if (Test-Path $migration) {
                $errorFile=Get-ChildItem -LiteralPath $migration -Recurse -File -Filter error.txt | Select-Object -First 1
                if ($errorFile) { throw (Get-Content -LiteralPath $errorFile.FullName -Raw) }
                return [bool](Get-ChildItem -LiteralPath $migration -Recurse -File -Filter complete | Select-Object -First 1)
            }
            return $false
        } 600 'The automatic Muninn migration did not finish.'
        $newKey='HKCU:\Software\Muninn\Install'
        $muninn=(Get-ItemProperty -LiteralPath $newKey -Name Executable).Executable
        if ($muninn -ine "$env:LOCALAPPDATA\Programs\Muninn\Muninn.exe" -or !(Test-Path $muninn)) {throw 'Normal Muninn installation missing'}
        if (Test-Path $exe) {throw 'QuickClip executable was retained'}
        if ((Test-Path $profile) -or (Test-Path $local)) {throw 'Legacy profile was not retired to recovery'}
        if (!(Get-ChildItem -LiteralPath $migration -Recurse -File -Filter original-profiles.txt | Select-Object -First 1)) {throw 'No retirement receipt'}

        if ((Test-Path $installKey) -or (Test-Path $uninstallKey)) {throw 'QuickClip installation registration was retained'}
        if (Get-ItemProperty -LiteralPath $runKey -Name 'QuickClip Personal' -ErrorAction SilentlyContinue) {throw 'QuickClip startup was retained'}
        $menu=[Environment]::GetFolderPath('Programs')
        $lnk=Join-Path $menu 'Muninn.lnk'
        if (!(Test-Path $lnk) -or (New-Object -ComObject WScript.Shell).CreateShortcut($lnk).TargetPath -ine $muninn) {throw 'Muninn Start shortcut missing'}
        if (Test-Path (Join-Path $menu 'QuickClip Personal.lnk')) {throw 'QuickClip Start shortcut was retained'}
        if (!(Get-Process Muninn -ErrorAction SilentlyContinue | Where-Object Path -ieq $muninn)) {throw 'Muninn was not opened automatically'}
        $newSettings=Get-Content -LiteralPath "$env:APPDATA\Muninn\settings.json" -Raw | ConvertFrom-Json
        if ($newSettings.BufferSeconds -ne 47 -or $newSettings.RecordingEnabled -or $newSettings.ClipsFolder -ine $clips) {throw 'Muninn settings did not transfer'}
        $newDb="$env:LOCALAPPDATA\Muninn\library\clips.sqlite3"
        Set-Content -LiteralPath (Join-Path $scratch 'verify.py') -Value 'import sqlite3,sys;c=sqlite3.connect(sys.argv[1],timeout=15);assert c.execute("pragma quick_check").fetchone()[0]=="ok";assert c.execute("select count(*) from tags where name=?",("Keep",)).fetchone()[0]==1'
        python (Join-Path $scratch 'verify.py') $newDb
        if ($LASTEXITCODE) {throw 'Migrated library did not preserve tag and integrity'}
        foreach ($proof in $sharedProof) { if ((Get-FileHash $proof.Path).Hash -ne $proof.Hash) {throw 'Shared media changed'} }
        if ((Get-FileHash $sentinel).Hash -ne $sentinelHash) {throw 'Recording media changed'}
        Write-Host 'PASS: released 1.3.2 OTA automatically installed and opened normal Muninn, migrated settings and library, ignored logs, preserved all five shared files, and uninstalled QuickClip.'
        return
    }
    Assert-Installed $version
    if (Test-Path -LiteralPath (Join-Path $local 'updates\pending')) { throw 'Successful upgrade left a recovery marker.' }
    foreach ($rel in [IO.File]::ReadAllLines((Join-Path $CandidatePayload 'quickclip-install-files.txt'))) {
        $expected = Join-Path $CandidatePayload $rel
        $actual = Join-Path $destination $rel
        if (!(Test-Path -LiteralPath $actual -PathType Leaf) -or (Get-FileHash -LiteralPath $actual).Hash -ne (Get-FileHash -LiteralPath $expected).Hash) { throw "Installed payload differs: $rel" }
    }
    if ((Get-Acl -LiteralPath $destination).Sddl -ne $acl) { throw 'Installation ACL changed.' }
    Wait-Until {
        $script:restarted = Get-Process QuickClip -ErrorAction SilentlyContinue | Where-Object {$_.Id -ne $parent.Id -and $_.Path -ieq $exe} | Select-Object -First 1
        $null -ne $script:restarted
    } 30 'Updated application did not restart.'
    Start-Sleep -Seconds 3
    if ($restarted.HasExited) { throw 'Updated application exited after restart.' }
    Quit-Fixture $restarted
    $saved = Get-Content -LiteralPath $settings -Raw | ConvertFrom-Json
    if ($saved.BufferSeconds -ne 47 -or $saved.RecordingEnabled -or $saved.ClipsFolder -ine $clips -or (Get-FileHash -LiteralPath $sentinel).Hash -ne $sentinelHash) { throw 'Settings or fixture library changed.' }
    Write-Host "PASS: exact released installer and worker upgraded actual application to $version ($Layout), validated payload, restart, registration, ACL and fixture data."
} catch {
    if ($stage) { foreach ($file in @('error.txt','setup.log')) { $log = Join-Path $stage $file; if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Tail 40 } } }
    throw
} finally {
    # Clean hosted runner only. Never touch an owner's app.
    foreach ($proc in @($worker,$parent,$restarted)) { if ($proc -and !$proc.HasExited) { $proc.Kill($true); $proc.WaitForExit(10000) | Out-Null } }
    if ($drive) { subst.exe $drive /D }
}
