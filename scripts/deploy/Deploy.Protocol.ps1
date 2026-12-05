#Requires -Version 7.2
$script:Digest = [Security.Cryptography.HashAlgorithmName]::SHA256
$script:Padding = [Security.Cryptography.RSASignaturePadding]::Pkcs1

function Read-DeployJson([string]$Path, [int]$Limit = 65536) {
    $file = Get-Item -LiteralPath $Path -Force
    if ($file.PSIsContainer -or $file.Length -gt $Limit -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Expected a bounded, ordinary JSON file.'
    }
    $data = [IO.File]::ReadAllText($file.FullName) | ConvertFrom-Json -AsHashtable
    if ($data -isnot [System.Collections.IDictionary]) { throw 'Expected a JSON object.' }
    return $data
}

function Write-DeployJson([string]$Path, [object]$Data) {
    $temporary = "$Path.$([guid]::NewGuid().ToString('N')).tmp"
    try {
        [IO.File]::WriteAllText($temporary, (ConvertTo-Json -InputObject $Data -Depth 12 -Compress))
        [IO.File]::Move($temporary, $Path, $true)
    } finally { [IO.File]::Delete($temporary) }
}

function New-DeployEnvelope([object]$Payload, [string]$PrivateKey, [string]$KeyId) {
    $rsa = [Security.Cryptography.RSA]::Create()
    try {
        $rsa.ImportFromPem([IO.File]::ReadAllText($PrivateKey))
        if ($rsa.KeySize -lt 2048) { throw 'Use an RSA key of at least 2048 bits.' }
        $bytes = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $Payload -Depth 12 -Compress))
        return @{
            keyId = $KeyId
            payload = [Convert]::ToBase64String($bytes)
            signature = [Convert]::ToBase64String($rsa.SignData($bytes, $script:Digest, $script:Padding))
        }
    } finally { $rsa.Dispose() }
}

function Read-DeployEnvelope([object]$Envelope, [string]$PublicKey) {
    $bytes = [Convert]::FromBase64String($Envelope.payload)
    $signature = [Convert]::FromBase64String($Envelope.signature)
    $rsa = [Security.Cryptography.RSA]::Create()
    try {
        $rsa.ImportFromPem([IO.File]::ReadAllText($PublicKey))
        if ($rsa.KeySize -lt 2048 -or -not $rsa.VerifyData($bytes, $signature, $script:Digest, $script:Padding)) {
            throw 'Signature did not match the configured key.'
        }
    } finally { $rsa.Dispose() }
    $payload = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json -AsHashtable
    if ($payload -isnot [System.Collections.IDictionary]) { throw 'Expected a signed JSON object.' }
    return @{
        Data = $payload
        Hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
    }
}

function Assert-DeployDirectory([string]$Path) {
    $directory = Get-Item -LiteralPath $Path -Force
    if (-not $directory.PSIsContainer) { throw 'Expected a directory.' }
    while ($directory) {
        if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked Deploy directories are unsupported.' }
        $directory = $directory.Parent
    }
}
