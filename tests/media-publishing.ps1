#Requires -Version 7.2
$ErrorActionPreference = 'Stop'
$publisher = Join-Path $PSScriptRoot '../scripts/Publish-DesksyncMedia.ps1'
$temp = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
$root = Join-Path $temp ('desksync-media-test-' + [guid]::NewGuid().ToString('N'))
$source = Join-Path $root 'a-sync'
$otherSource = Join-Path $root 'b-sync'
$public = Join-Path $root 'a-public'
$otherPublic = Join-Path $root 'b-public'
$configPath = Join-Path $root 'accounts.json'
$requestPath = Join-Path $root 'request.json'

function Save-Request($Files) {
    @{ files = @($Files) } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $requestPath
}

function Assert-Rejected([string]$Account, [string]$Message) {
    try {
        $null = & $publisher -ConfigPath $configPath -Account $Account -RequestPath $requestPath
    } catch {
        if ($_.Exception.Message.Contains($Message)) { return }
        throw
    }
    throw "Expected publication to be rejected: $Message"
}

try {
    New-Item -Path $source,$otherSource,$public,$otherPublic -ItemType Directory | Out-Null
    $config = @{
        minimumFreeBytes = 0
        accounts = @{
            'studio-a' = @{ syncRoot = $source; publicRoot = $public; publicBaseUrl = 'https://media.example.com/a'; storageLimitBytes = 100 }
            'studio-b' = @{ syncRoot = $otherSource; publicRoot = $otherPublic; publicBaseUrl = 'https://media.example.com/b'; storageLimitBytes = 20 }
        }
    }
    $config | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $configPath
    $screenplay = Join-Path $source 'screenplay [draft].fdx'
    Set-Content -LiteralPath $screenplay -Value 'my script' -NoNewline
    $approvedHash = (Get-FileHash -LiteralPath $screenplay).Hash
    Save-Request @{ path = 'screenplay [draft].fdx'; sha256 = $approvedHash }
    $result = & $publisher -ConfigPath $configPath -Account studio-a -RequestPath $requestPath
    $retry = & $publisher -ConfigPath $configPath -Account studio-a -RequestPath $requestPath
    if ($result.files[0].url -ne $retry.files[0].url -or $result.availableBytes -ne 82 -or
        $result.publishedBytes -ne 9 -or -not $result.files[0].markdown.Contains('\[draft\]')) {
        throw 'Publication or idempotent storage accounting failed.'
    }

    $soundtrack = Join-Path $otherSource 'soundtrack.mp3'
    Set-Content -LiteralPath $soundtrack -Value 'synthetic soundtrack fixture' -NoNewline
    $soundtrackHash = (Get-FileHash -LiteralPath $soundtrack).Hash
    Save-Request @{ path = 'soundtrack.mp3'; sha256 = $soundtrackHash }
    Assert-Rejected studio-a 'has not arrived'
    Assert-Rejected studio-b 'storage limit'
    Save-Request @{ path = '../b-sync/soundtrack.mp3'; sha256 = $soundtrackHash }
    Assert-Rejected studio-a 'ordinary account-relative'

    $poster = Join-Path $source 'poster.jpg'
    Set-Content -LiteralPath $poster -Value 'poster data' -NoNewline
    Save-Request @(
        @{ path = 'poster.jpg'; sha256 = (Get-FileHash -LiteralPath $poster).Hash }
        @{ path = 'screenplay [draft].fdx'; sha256 = ('0' * 64) }
    )
    Assert-Rejected studio-a 'approved version to sync'
    if (@(Get-ChildItem -LiteralPath $public -File -Force).Count -ne 1) {
        throw 'The rejected batch left public or staged files.'
    }
    'PASS account isolation, byte limit, idempotency and checksum-backed batch publication'
} finally {
    $resolved = [IO.Path]::GetFullPath($root)
    if ([IO.Path]::GetDirectoryName($resolved) -ne $temp -or [IO.Path]::GetFileName($resolved) -notmatch '^desksync-media-test-[0-9a-f]{32}$') {
        throw 'Invalid publisher test directory.'
    }
    if ([IO.Directory]::Exists($resolved)) { [IO.Directory]::Delete($resolved, $true) }
}
