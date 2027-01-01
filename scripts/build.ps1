param([string]$OutputDirectory = 'dist')

$ErrorActionPreference = 'Stop'
Set-Location (Split-Path -Parent $PSScriptRoot)
$manifest = Get-Content -LiteralPath plugin.json -Encoding utf8 | ConvertFrom-Json
if (-not (Test-Path 'upstream/OtpClipboard/src/OtpClipboard.Core/OtpClipboard.Core.csproj')) {
    throw 'Run git submodule update --init first.'
}
$vs = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -prerelease -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'Install the Visual C++ x64 tools and Windows SDK.' }
& (Join-Path $vs 'Common7\Tools\Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
New-Item -ItemType Directory -Path dist/native,dist/obj -Force | Out-Null
cl.exe /nologo /std:c++20 /utf-8 /EHsc /O1 /MT /c /Fo:dist\obj\Paired.obj src/Paired.cpp
if ($LASTEXITCODE) { throw 'Bluetooth discovery build failed.' }
dotnet publish src/AndroidOtp.csproj -c Release -r win-x64 -o dist/native "-p:Version=$($manifest.version)"
if ($LASTEXITCODE) { throw 'Native build failed.' }
$asset = "$($manifest.id)-$($manifest.version).nekoplugin"
$output = New-Item -ItemType Directory -Path $OutputDirectory -Force
$target = Join-Path $output.FullName $asset
$checksum = Join-Path $output.FullName 'SHA256SUMS.txt'
$staged = Join-Path $output.FullName "$asset.pending"
$archive = [IO.Compression.ZipArchive]::new([IO.File]::Create($staged), [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in 'plugin.json', 'LICENSE', 'dist/native/LICENSE.TXT', 'dist/native/THIRD-PARTY-NOTICES.TXT', "dist/native/$($manifest.entry.program)") {
        $entry = $archive.CreateEntry((Split-Path -Leaf $file))
        $entry.LastWriteTime = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
        $stream = $entry.Open()
        try {
            $bytes = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $file).Path)
            $stream.Write($bytes, 0, $bytes.Length)
        }
        finally { $stream.Dispose() }
    }
} finally {
    $archive.Dispose()
}
python tests/test_plugin.py $staged
if ($LASTEXITCODE) { throw 'Package verification failed.' }
[IO.File]::Move($staged, $target, $true)
$digest = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant()
"$digest  $asset" | Set-Content -Encoding ascii -LiteralPath $checksum
Write-Output "$digest  $asset"
