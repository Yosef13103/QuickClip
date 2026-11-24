# SPDX-License-Identifier: GPL-3.0-only
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ResearchRoot
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$research = (Resolve-Path -LiteralPath $ResearchRoot).Path
$archives = Join-Path $research 'stage3-build/archives'
$hosted = Join-Path $research 'results/hosted-43942227891'
$pin = 'fe1ed7955f300efd17fc59f65938388e43d8bb06'
$source = Join-Path $archives 'obs-source.zip'
$binary = Join-Path $hosted 'obs-headless-x64.zip'
$dependency = Join-Path $archives 'windows-deps-2026-10-23-x64.zip'

function RequireHash([string]$Path, [string]$Expected) {
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $Expected) {
        throw "SHA256 mismatch: $Path"
    }
}

function ExtractFile($Zip, [string]$Entry, [string]$Destination) {
    $file = $Zip.GetEntry($Entry)
    if (!$file) { throw "Archive entry missing: $Entry" }
    [IO.Compression.ZipFileExtensions]::ExtractToFile($file, $Destination)
}

RequireHash $source '478824bfef124b262614ac90fc2ec96a9f870a2c423866a3c818202a00753903'
RequireHash $binary '14ca7199011e83e9b8669319caa4105a9d860bc40219a8297170a5dba0b2d406'
RequireHash $dependency '7508972a867a0ef68c26cd8bdba61fd999edd0a92fa9eb9585774de9bf51bfbe'
$pthreads = Join-Path $hosted 'runtime/w32-pthreads.dll'
RequireHash $pthreads 'ca6560578ca530b8ae01e5196bd99feaaccc8878d929d20edc121c6b54ddaf53'

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if ($LASTEXITCODE -or !$vs) { throw 'MSVC x64 tools unavailable' }
$vcvars = Join-Path $vs 'VC/Auxiliary/Build/vcvars64.bat'
foreach ($name in 'CL', '_CL_', 'LINK', '_LINK_') {
    if ([Environment]::GetEnvironmentVariable($name)) { throw "Unexpected compiler override: $name" }
}
if ("$repo$vcvars" -match '[%!`"\r\n]') { throw 'Unsupported character in build path' }

$run = Join-Path $repo ('.quickclip-local/agent/evidence/obs-gpu-bridge/run-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$runtime = Join-Path $run 'runtime'
New-Item -ItemType Directory -Path "$runtime/data" -Force | Out-Null
Expand-Archive -LiteralPath $source -DestinationPath "$run/source"
$obsHeaders = Join-Path $run "source/obs-studio-$pin/libobs"

$zip = [IO.Compression.ZipFile]::OpenRead($binary)
try {
    foreach ($file in 'obs.dll', 'libobs-d3d11.dll') { ExtractFile $zip "bin/$file" "$runtime/$file" }
    foreach ($entry in $zip.Entries | Where-Object FullName -match '^data/libobs/[a-z0-9_]+\.effect$') {
        ExtractFile $zip $entry.FullName "$runtime/data/$($entry.Name)"
    }
} finally { $zip.Dispose() }

$zip = [IO.Compression.ZipFile]::OpenRead($dependency)
try {
    foreach ($file in 'avcodec-62.dll', 'avformat-62.dll', 'avutil-60.dll', 'librist.dll', 'libx264-164.dll',
        'srt.dll', 'swresample-6.dll', 'swscale-9.dll', 'zlib.dll') {
        ExtractFile $zip "bin/$file" "$runtime/$file"
    }
} finally { $zip.Dispose() }
Copy-Item -LiteralPath $pthreads -Destination $runtime

$obsBytes = (Get-ChildItem -LiteralPath $runtime -File -Recurse | Measure-Object Length -Sum).Sum
if ($obsBytes -ne 48232880) { throw "Unexpected staged OBS package size: $obsBytes" }
$ff = Join-Path $repo 'deps/ffmpeg'
$ffDev = Join-Path $repo 'deps/ffmpeg-dev'
foreach ($file in 'avcodec-63.dll', 'avformat-63.dll', 'avutil-61.dll', 'swresample-7.dll', 'avfilter-12.dll', 'swscale-10.dll') {
    Copy-Item -LiteralPath (Join-Path $ff $file) -Destination $runtime
}

& "$repo/scripts/build-capture.ps1" *> "$run/native-build.log"
$objects = foreach ($unit in 'Api', 'Audio', 'DiscordDwmHost', 'GpuScale', 'GroupCapture') {
    '"{0}\src\QuickClip.Capture\bin\{1}.obj"' -f $repo, $unit
}
$objectArgs = $objects -join ' '
$libs = 'avcodec.lib avformat.lib avfilter.lib avutil.lib swresample.lib dxgi.lib d3d11.lib d3dcompiler.lib runtimeobject.lib windowsapp.lib ole32.lib avrt.lib mmdevapi.lib winmm.lib user32.lib dwmapi.lib gdi32.lib'
cmd.exe /d /c "call `"$vcvars`" >nul && cl /nologo /std:c++20 /EHsc /O2 /MT /W4 /WX /external:I `"$obsHeaders`" /external:I `"$PSScriptRoot`" /external:I `"$ffDev/include`" /external:W0 /Fo`"$run/bridge.obj`" /Fe`"$runtime/bridge.exe`" `"$PSScriptRoot/bridge.cpp`" $objectArgs /link /LIBPATH:`"$ffDev/lib`" $libs" *> "$run/bridge-build.log"
if ($LASTEXITCODE) { throw "Bridge compilation failed. See $run/bridge-build.log" }

$clip = Join-Path $run 'generated.mp4'
$trial = Start-Process -FilePath "$runtime/bridge.exe" -WorkingDirectory $runtime -WindowStyle Hidden -PassThru `
    -ArgumentList ('"{0}" "{1}"' -f $runtime, $clip) -RedirectStandardOutput "$run/bridge.stdout.log" `
    -RedirectStandardError "$run/bridge.stderr.log"
if (!$trial.WaitForExit(20000)) {
    $trial.Kill()
    $trial.WaitForExit()
    throw "Bridge timed out. See $run"
}
if ($trial.ExitCode -ne 0) { throw "Bridge failed with exit code $($trial.ExitCode). See $run" }

$stdout = Get-Content -LiteralPath "$run/bridge.stdout.log" -Raw
if ($stdout -notmatch 'authorization_denials=12' -or
    $stdout -notmatch 'frames=60 gpu_copies=60 bridge_readbacks=0 encoders=1 keyed_timeouts=1') {
    throw 'Bridge success counters missing'
}

# Independent validation of the generated encoded file. This decode runs after the bridge exits.
$json = & "$ff/ffprobe.exe" -v error -show_streams -show_packets -of json $clip
if ($LASTEXITCODE) { throw 'ffprobe failed' }
$probe = $json | ConvertFrom-Json
$stream = $probe.streams[0]
if ($probe.streams.Count -ne 1 -or $stream.codec_name -ne 'h264' -or $stream.width -ne 320 -or
    $stream.height -ne 180 -or $stream.avg_frame_rate -ne '60/1' -or $stream.color_space -ne 'bt709' -or
    $stream.color_range -ne 'tv' -or [double]$stream.duration -ne 1 -or $probe.packets.Count -ne 60) {
    throw 'Generated clip geometry, codec, color metadata, or duration mismatch'
}
$timeNum, $timeDen = $stream.time_base.Split('/') | ForEach-Object { [int64]$_ }
for ($i = 0; $i -lt 60; ++$i) {
    $packet = $probe.packets[$i]
    if ($packet.pts * $timeNum * 60 -ne $i * $timeDen -or $packet.dts -ne $packet.pts -or
        $packet.duration * $timeNum * 60 -ne $timeDen) { throw "Packet timing mismatch at $i" }
}

$decoded = Join-Path $run 'decoded.gray'
& "$ff/ffmpeg.exe" -v error -nostdin -hwaccel none -i $clip -vf 'scale=32:18:flags=neighbor' -pix_fmt gray -f rawvideo $decoded
if ($LASTEXITCODE) { throw 'Generated output decode failed' }
$pixels = [IO.File]::ReadAllBytes($decoded)
if ($pixels.Length -ne 32 * 18 * 60) { throw 'Decoded frame count mismatch' }
$maxBlack = 0
$minWhite = 255
for ($i = 0; $i -lt 60; ++$i) {
    for ($bit = 0; $bit -lt 6; ++$bit) {
        $value = $pixels[$i * 32 * 18 + 9 * 32 + 5 * $bit + 2]
        if ($i -band (1 -shl $bit)) { $minWhite = [Math]::Min($minWhite, $value) }
        else { $maxBlack = [Math]::Max($maxBlack, $value) }
    }
}
if ($maxBlack -gt 24 -or $minWhite -lt 231) { throw 'Decoded frame identity or luma mismatch' }

[ordered]@{
    frames = 60; gpuCopies = 60; bridgeReadbacks = 0; encoders = 1; authorizationDenials = 12
    keyedTimeouts = 1; obsRuntimeBytes = $obsBytes; decodedMaxBlack = $maxBlack; decodedMinWhite = $minWhite
    clipSha256 = (Get-FileHash -LiteralPath $clip).Hash.ToLowerInvariant(); evidence = $run
} | ConvertTo-Json | Tee-Object -FilePath "$run/validation.json"
