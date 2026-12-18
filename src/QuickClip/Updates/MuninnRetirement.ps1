param([int]$BridgePid,[long]$BridgeStart,[string]$OldExe,[string]$Uninstaller,[string]$MuninnExe)
$ErrorActionPreference='Stop'
$work=$PSScriptRoot
$oldKey='HKCU:\Software\QuickClip Personal\Install'
$oldUninstall='HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{90FB3786-4F27-41D1-B7D6-44E671DE28CA}_is1'
$newKey='HKCU:\Software\Muninn\Install'
try {
    $bridge=Get-Process -Id $BridgePid -ErrorAction SilentlyContinue
    if ($bridge -and $bridge.StartTime.ToFileTimeUtc() -eq $BridgeStart) {
        if (!$bridge.WaitForExit(120000)) {throw 'QuickClip did not close.'}
    }
    if ((Get-ItemProperty -LiteralPath $newKey -Name Executable).Executable -ine $MuninnExe -or !(Test-Path -LiteralPath $MuninnExe -PathType Leaf)) {
        throw 'Muninn registration changed before removing QuickClip.'
    }
    if ((Get-ItemProperty -LiteralPath $oldKey -Name Executable).Executable -ine $OldExe) {
        throw 'QuickClip registration changed.'
    }
    $registration=Get-ItemProperty -LiteralPath $oldUninstall
    if ($registration.InstallLocation.TrimEnd('\') -ine (Split-Path -Parent $OldExe) -or $registration.UninstallString.Trim('"') -ine $Uninstaller) {
        throw 'QuickClip uninstall registration changed.'
    }
    $args='/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NOCLOSEAPPLICATIONS /NORESTARTAPPLICATIONS /LOG="{0}"' -f (Join-Path $work 'uninstall.log')
    $proc=Start-Process -FilePath $Uninstaller -ArgumentList $args -PassThru -Wait
    if ($proc.ExitCode -ne 0 -or (Test-Path -LiteralPath $OldExe) -or (Test-Path -LiteralPath $oldUninstall) -or (Test-Path -LiteralPath $oldKey)) {
        throw "QuickClip removal did not complete (exit $($proc.ExitCode))."
    }
    $app=Start-Process -FilePath $MuninnExe -WorkingDirectory (Split-Path -Parent $MuninnExe) -PassThru
    if ($app.WaitForExit(3000)) {throw "Muninn exited during startup ($($app.ExitCode))."}
    Set-Content -LiteralPath (Join-Path $work 'complete') -Value 'Muninn installed and opened; QuickClip uninstalled'
} catch {
    Set-Content -LiteralPath (Join-Path $work 'error.txt') -Value $_.Exception.Message
    Add-Type -AssemblyName System.Windows.Forms
    [Windows.Forms.MessageBox]::Show($_.Exception.Message + [Environment]::NewLine + 'Your recordings and migration backup are retained. Open Muninn from the Start menu if setup completed.', 'Upgrade to Muninn') | Out-Null
    exit 1
}
