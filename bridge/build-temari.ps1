$ErrorActionPreference = 'Stop'
$bridgeRoot = Split-Path -Parent $PSScriptRoot
$nativeRoot = Join-Path $PSScriptRoot 'Native\temari'
$output = Join-Path $PSScriptRoot 'Native\bin'
$cargo = Get-Command cargo -ErrorAction SilentlyContinue
if (-not $cargo) { throw '找不到 Rust cargo，无法构建 Apple Music Temari 解密组件' }

& $cargo.Source build --manifest-path (Join-Path $nativeRoot 'Cargo.toml') --release `
    --target x86_64-pc-windows-msvc
if ($LASTEXITCODE -ne 0) { throw 'Temari 解密组件构建失败' }

$source = Join-Path $nativeRoot 'target\x86_64-pc-windows-msvc\release\temari.dll'
if (-not (Test-Path -LiteralPath $source)) { throw 'Temari DLL 未生成' }
New-Item -ItemType Directory -Path $output -Force | Out-Null
Copy-Item -LiteralPath $source -Destination (Join-Path $output 'temari.dll') -Force
Write-Output (Join-Path $output 'temari.dll')
