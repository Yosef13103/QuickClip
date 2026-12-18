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
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$proc=Start-Process $start.TargetPath -ArgumentList $start.Arguments -PassThru
function Invoke-FixtureButton([string]$caption,[string]$button) {
    $until=[DateTime]::UtcNow.AddMinutes(3)
    do {
        Start-Sleep -Milliseconds 400
        if ($proc.HasExited) { throw "Transfer exited before $caption" }
        $u=[Windows.Automation.AutomationElement]
        $scope=[Windows.Automation.TreeScope]
        $condition=[Windows.Automation.PropertyCondition]::new($u::ProcessIdProperty,$proc.Id)
        foreach ($win in $u::RootElement.FindAll($scope::Children,$condition)) {
            if ($win.Current.ClassName -ne '#32770') {continue}
            $nodes=$win.FindAll($scope::Descendants,[Windows.Automation.Condition]::TrueCondition)
            $text=($nodes|ForEach-Object {$_.Current.Name}) -join ' '
            if ($win.Current.Name -ne $caption -or ($button -eq 'Yes' -and $text -notlike '*Download Muninn 0.0.1*')) {throw "Unexpected fixture message: $text"}
            foreach($node in $nodes){
                if ($node.Current.ControlType -eq [Windows.Automation.ControlType]::Button -and $node.Current.Name.Replace('&','') -eq $button){
                    $node.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
                    return
                }
            }
        }
    }while([DateTime]::UtcNow -lt $until)
    throw "No $button button for $caption"
}
Invoke-FixtureButton 'Transfer to Muninn' 'Yes'
Invoke-FixtureButton 'Transfer complete' 'OK'
if (!$proc.WaitForExit(15000) -or $proc.ExitCode) {throw 'Transfer failed'}
$shortcut=(New-Object -ComObject WScript.Shell).CreateShortcut("$menu\Muninn (transferred).lnk")
if ($shortcut.TargetPath -ine "$dest\Muninn\Launch-Muninn-Portable.cmd" -or !(Test-Path $shortcut.TargetPath)) {throw 'Missing isolated launcher'}
$s=Get-Content "$dest\Muninn\Data\settings\settings.json" -Raw|ConvertFrom-Json
if ($s.BufferSeconds -ne 47 -or $s.RecordingEnabled -or !$s.LegacyMigrationReview -or $s.ClipsFolder -ine $old.ClipsFolder -or (Get-FileHash $source).Hash -ne $before) {throw 'Source or copied settings mismatch'}
Write-Host 'PASS: installed transfer command, consent, source preservation, isolated launcher and recording-off gate.'
