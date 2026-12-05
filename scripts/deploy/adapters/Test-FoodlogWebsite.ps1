#Requires -Version 7.2
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][string]$Artifact,
    [Parameter(Mandatory)][version]$Version
)
$ErrorActionPreference = 'Stop'
$entries = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$zip = [IO.Compression.ZipFile]::OpenRead($Artifact)
try {
    if ($zip.Entries.Count -lt 1 -or $zip.Entries.Count -gt 25000) { throw 'Unexpected website archive entry count.' }
    [long]$expanded = 0
    foreach ($entry in $zip.Entries) {
        $name = $entry.FullName.Replace('\','/').TrimEnd('/')
        $type = ($entry.ExternalAttributes -shr 16) -band 0xf000
        $forbidden = @($name.Split('/') | Where-Object {
            ($_.StartsWith('.') -and $_ -notin @('.next','.well-known')) -or $_ -match '^(downloads|_repo|secrets?)$'
        })
        if ($name -notmatch '^[\w@ .()/,-]+$' -or $name -match '(^|/)(\.{1,2}|[^/]*[. ])(/|$)|//|^/' -or
            $type -notin @(0,0x8000,0x4000) -or ($entry.ExternalAttributes -band 0x400) -or
            $forbidden.Count -or $name -match '\.(pem|pfx|key|sqlite|db|sql|bak|env|zip|exe|dll|ps1|cmd|bat)$' -or
            -not $entries.Add($name)) {
            throw 'The website archive contains an unsupported, private, or ambiguous entry.'
        }
        $expanded += $entry.Length
        if ($expanded -gt 8GB) { throw 'Website archive exceeds the expanded size limit.' }
    }
    $kind = if ($entries.Contains('index.html')) { 'static IIS website' }
    elseif ($entries.Contains('server.js') -and $entries.Contains('.next/BUILD_ID') -and $entries.Contains('package.json')) { 'Next.js standalone bundle' }
    else { throw 'Use a static archive with root index.html or a Next.js standalone bundle with root server.js and .next/BUILD_ID.' }
    if ($PSCmdlet.ShouldProcess("foodlog.xyz $Version ($kind, $($entries.Count) entries)", 'Validate Foodlog website archive')) {
        throw 'The Foodlog website publisher is configured for dry runs only.'
    }
} finally { $zip.Dispose() }
