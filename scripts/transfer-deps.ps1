# Only the managed assembly changes for the final Personal handoff.
$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or (Test-Path deps)) { throw 'Fresh hosted checkout required.' }
$ProgressPreference='SilentlyContinue'
$zip = Join-Path $env:RUNNER_TEMP 'personal132.zip'
Invoke-WebRequest https://github.com/Yosef13103/QuickClip/releases/download/personal-v1.3.2/QuickClip-Personal-1.3.2-win-x64.zip -OutFile $zip
if ((Get-FileHash $zip).Hash -ne '4ab7020f69be36d2c02073eb0b18b0eff9aa9fed4327c3ae8fa6657c7f5a4d14') { throw 'Wrong legacy payload' }
mkdir deps | Out-Null
tar -xf $zip -C deps --strip-components 1 QuickClip-Personal/ffmpeg QuickClip-Personal/libmpv-2.dll QuickClip-Personal/QuickClipCapture.dll
if ($LASTEXITCODE) { throw 'Legacy extraction failed.' }
$inno = Join-Path $env:RUNNER_TEMP 'inno.nupkg'
Invoke-WebRequest https://api.nuget.org/v3-flatcontainer/tools.innosetup/6.7.3/tools.innosetup.6.7.3.nupkg -OutFile $inno
if ((Get-FileHash $inno).Hash -ne 'f780898e402ff80612cc8d9fcb8c6e02932bd1cb4c900ffdaa31f9341cfb49f4') { throw 'Wrong compiler' }
mkdir deps/innosetup | Out-Null
tar -xf $inno -C deps/innosetup --strip-components 1 tools
if ($LASTEXITCODE) { throw 'Compiler extraction failed.' }
