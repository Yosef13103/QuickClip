# Exercise only the synthetic profile created by test-released-personal-upgrade.ps1.
$ErrorActionPreference='Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true') { throw 'Hosted fixture only' }
$source = Join-Path $env:APPDATA 'QuickClip Personal\settings.json'
$before = (Get-FileHash $source).Hash
$old = Get-Content $source -Raw | ConvertFrom-Json
if ($old.BufferSeconds -ne 47 -or !$old.ClipsFolder.StartsWith($env:RUNNER_TEMP) -or !(Test-Path "$($old.ClipsFolder)\library-sentinel.txt")) { throw 'Not the upgrade fixture' }
$menu=[Environment]::GetFolderPath('Programs')
$start=(New-Object -ComObject WScript.Shell).CreateShortcut("$menu\Transfer to Muninn.lnk")
if ($start.TargetPath -ine "$env:LOCALAPPDATA\Programs\QuickClip Personal\QuickClip.exe" -or $start.Arguments -cne '--transfer-to-muninn') { throw 'Transfer shortcut missing' }
$dest="$env:LOCALAPPDATA\Muninn Transfer"
if(Test-Path $dest){throw 'Already transferred'}
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class FixtureDialogs {
    public delegate bool Visit(IntPtr w, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumThreadWindows(uint id, Visit visit, IntPtr data);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr w, out uint id);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr w, StringBuilder b, int size);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr w, StringBuilder b, int size);
    [DllImport("user32.dll")] static extern IntPtr GetDlgItem(IntPtr w, int id);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetDlgItemText(IntPtr w, int id, StringBuilder b, int size);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr w, uint msg, IntPtr id, IntPtr param);
    public static string Check(uint thread, uint owner, string caption, int choice) {
        string result = "";
        EnumThreadWindows(thread, (w,unused) => {
            GetWindowThreadProcessId(w, out uint actual);
            if (owner != actual) return true;
            var b = new StringBuilder(4096);
            GetClassName(w,b,b.Capacity);
            if (b.ToString() != "#32770") return true;
            GetWindowText(w,b,b.Capacity);
            var title = b.ToString();
            GetDlgItemText(w,65535,b,b.Capacity);
            result = title + " " + b.ToString();
            if (title != caption || (choice == 6 && !b.ToString().Contains("Download Muninn 0.0.1"))) return true;
            var button = GetDlgItem(w,choice);
            // A one-button Windows message box may expose its close action as IDCANCEL.
            if (choice == 1 && title == "Transfer complete" && b.ToString().Contains("Open Muninn (transferred)")) {
                if (PostMessage(w,0x0010,IntPtr.Zero,IntPtr.Zero)) result="invoked";
                return false;
            }
            if (button != IntPtr.Zero && PostMessage(button,0x00F5,IntPtr.Zero,IntPtr.Zero)) result="invoked";
            return false;
        },IntPtr.Zero);
        return result;
    }
}
"@
$proc=Start-Process $start.TargetPath -ArgumentList $start.Arguments -PassThru
function Invoke-FixtureButton([string]$caption,[int]$button) {
    $until=[DateTime]::UtcNow.AddSeconds(100)
    $last=''
    do {
        Start-Sleep -Milliseconds 500
        $proc.Refresh()
        if ($proc.HasExited) { throw "Transfer exited before $caption" }
        foreach ($thread in $proc.Threads) {
            $msg=[FixtureDialogs]::Check($thread.Id,$proc.Id,$caption,$button)
            if ($msg -eq 'invoked') {return}
            if ($msg) { $last=$msg }
        }
    }while([DateTime]::UtcNow -lt $until)
    throw "Missing fixture dialog $caption. Last dialog $last"
}
Invoke-FixtureButton 'Transfer to Muninn' 6
Invoke-FixtureButton 'Transfer complete' 1
if (!$proc.WaitForExit(15000) -or $proc.ExitCode) {throw 'Transfer failed'}
$shortcut=(New-Object -ComObject WScript.Shell).CreateShortcut("$menu\Muninn (transferred).lnk")
if ($shortcut.TargetPath -ine "$dest\Muninn\Launch-Muninn-Portable.cmd" -or !(Test-Path $shortcut.TargetPath)) {throw 'Missing isolated launcher'}
$s=Get-Content "$dest\Muninn\Data\settings\settings.json" -Raw|ConvertFrom-Json
if ($s.BufferSeconds -ne 47 -or $s.RecordingEnabled -or !$s.LegacyMigrationReview -or $s.ClipsFolder -ine $old.ClipsFolder -or (Get-FileHash $source).Hash -ne $before) {throw 'Source or copied settings mismatch'}
Write-Host 'PASS: installed transfer command, consent, source preservation, isolated launcher and recording-off gate.'
