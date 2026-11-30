param([Parameter(Mandatory)][string]$Source,[Parameter(Mandatory)][string]$Ndk)
$ErrorActionPreference='Stop'
$repo=Split-Path -Parent $PSScriptRoot
if((git -C $Source rev-parse HEAD) -ne 'd6d0181f7d466381c4b39ec8fd944c364f939b32' -or (git -C $Source status --porcelain --untracked-files=no)){throw 'Use a clean checkout of Syncthing v2.1.7'}
Push-Location $Source
try {
    $env:GOOS='android'
    $env:CGO_ENABLED='1'
    foreach($row in @(@('arm64','arm64-v8a','aarch64'),@('amd64','x86_64','x86_64'))){
        $env:GOARCH=$row[0]
        $env:CC=Join-Path $Ndk ("toolchains/llvm/prebuilt/windows-x86_64/bin/"+$row[2]+"-linux-android24-clang.cmd")
        $dest=Join-Path $repo ("artifacts/android-engine/"+$row[1])
        New-Item -ItemType Directory -Force $dest | Out-Null
        go build -tags noassets,noupgrade -trimpath -buildmode=pie -ldflags '-checklinkname=0 -s -w -X github.com/syncthing/syncthing/lib/build.Version=v2.1.7 -extldflags=-Wl,-z,max-page-size=16384' -o (Join-Path $dest libsyncthing.so) ./cmd/syncthing
        if($LASTEXITCODE){throw "Android engine build failed for $env:GOARCH"}
    }
} finally {Pop-Location}
