param(
    [ValidateSet('Win32','x64')][string]$Platform = 'x64',
    [Parameter(Mandatory=$true)][string]$Package,
    [Parameter(Mandatory=$true)][string]$SourceProfile,
    [Parameter(Mandatory=$true)][string]$Playlist
)
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$packagePath = (Resolve-Path -LiteralPath $Package).Path
$playlistPath = (Resolve-Path -LiteralPath $Playlist).Path
$library = Join-Path (Resolve-Path -LiteralPath $SourceProfile).Path 'online-source.json'
if (-not (Test-Path -LiteralPath $library)) { throw 'Source profile contains no source library' }
$testRoot = Join-Path $project ('build\decoder-host-' + $Platform + '-' + [Guid]::NewGuid().ToString('N'))
$hostSource = if ($Platform -eq 'Win32') { 'C:\Program Files (x86)\foobar2000' } else { 'C:\Program Files\foobar2000' }
$componentRoot = if ($Platform -eq 'Win32') { 'user-components' } else { 'user-components-x64' }
$component = Join-Path $testRoot "profile\$componentRoot\foo_lxmusic"
$testComponent = Join-Path $testRoot "profile\$componentRoot\foo_lx_playback_test"
$data = Join-Path $testRoot 'profile\foo_lxmusic'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vsRoot = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -property installationPath
& (Join-Path $vsRoot 'MSBuild\Current\Bin\MSBuild.exe') (Join-Path $PSScriptRoot 'PlaybackIntegration.vcxproj') /m /p:Configuration=Release "/p:Platform=$Platform" /v:minimal /nologo
if ($LASTEXITCODE -ne 0) { throw 'Playback integration component build failed' }
New-Item -ItemType Directory -Path $testRoot, $component, $testComponent, $data -Force | Out-Null
Get-ChildItem -LiteralPath $hostSource -File | Where-Object { $_.Name -eq 'foobar2000.exe' -or $_.Extension -eq '.dll' } | Copy-Item -Destination $testRoot
Copy-Item -LiteralPath (Join-Path $hostSource 'components') -Destination $testRoot -Recurse
if (Test-Path -LiteralPath (Join-Path $hostSource 'runtime')) { Copy-Item -LiteralPath (Join-Path $hostSource 'runtime') -Destination $testRoot -Recurse }
[IO.File]::WriteAllText((Join-Path $testRoot 'portable_mode_enabled'), '')
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::ExtractToDirectory($packagePath, $component)
Copy-Item -LiteralPath (Join-Path $project "build\playback-integration-$Platform\foo_lx_playback_test.dll") -Destination $testComponent
Copy-Item -LiteralPath $library -Destination $data
Copy-Item -LiteralPath $playlistPath -Destination (Join-Path $testRoot 'v3-playback.m3u')
$executable = Join-Path $testRoot 'foobar2000.exe'
$process = Start-Process -FilePath $executable -WorkingDirectory $testRoot -WindowStyle Hidden -PassThru
$deadline = [DateTime]::UtcNow.AddMinutes(3)
try {
    while (-not $process.WaitForExit(1000)) {
        if ([DateTime]::UtcNow -ge $deadline) { throw 'Playback integration timed out' }
    }
    $report = Join-Path $testRoot 'profile\playback-test.txt'
    if (-not (Test-Path -LiteralPath $report)) { throw 'Host did not start the test component' }
    $text = Get-Content -LiteralPath $report -Raw
    Write-Output "$Platform $text"
    if (-not $text.Contains('PASS 4 packaged-component host decoder and seek checks')) { throw 'Host playback test failed' }
} finally {
    # Stop only the test process created above, after checking its executable.
    if (-not $process.HasExited -and $process.Path -eq $executable) { Stop-Process -Id $process.Id }
}
