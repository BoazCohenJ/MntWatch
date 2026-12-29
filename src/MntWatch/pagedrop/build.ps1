# Builds pagedrop for both processors WSL runs on. The compiler version is pinned, so the result is the same
# on every machine. Needs uv (https://docs.astral.sh/uv/). -Check compares with the committed files instead.
param([switch]$Check)
$ErrorActionPreference = 'Stop'
$out = if ($Check) { Join-Path ([IO.Path]::GetTempPath()) 'pagedrop-check' } else { $PSScriptRoot }
New-Item -ItemType Directory -Force $out | Out-Null
foreach ($cpu in 'x86_64', 'aarch64') {
    Push-Location $PSScriptRoot
    uvx --from ziglang==0.15.2 python-zig cc -target "$cpu-linux-none" -Os -ffreestanding -fno-stack-protector -fno-builtin `
        -fno-asynchronous-unwind-tables -fno-sanitize=all -nostdlib -static '-Wl,--build-id=none' -s -o (Join-Path $out "pagedrop.$cpu") pagedrop.c
    $code = $LASTEXITCODE
    Pop-Location
    if ($code -ne 0) { throw "build for $cpu failed" }
    $hash = (Get-FileHash (Join-Path $out "pagedrop.$cpu") -Algorithm SHA256).Hash
    "$cpu $((Get-Item (Join-Path $out "pagedrop.$cpu")).Length) bytes $hash"
    if ($Check -and $hash -ne (Get-FileHash (Join-Path $PSScriptRoot "pagedrop.$cpu") -Algorithm SHA256).Hash) {
        throw "pagedrop.$cpu doesn't match pagedrop.c; run build.ps1 and commit the result"
    }
}
