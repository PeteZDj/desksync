#Requires -Version 7.2
[CmdletBinding(DefaultParameterSetName = 'Status')]
param(
    [Parameter(Mandatory)][string]$ConfigPath,
    [Parameter(Mandatory)][ValidatePattern('^[a-z0-9][a-z0-9-]{0,62}$')][string]$Account,
    [Parameter(Mandatory, ParameterSetName = 'Publish')][string]$RequestPath
)

$ErrorActionPreference = 'Stop'
$pathComparer = [StringComparison]::OrdinalIgnoreCase
$templatePath = Join-Path $PSScriptRoot 'creator-media.web.config'
[xml]$template = Get-Content -LiteralPath $templatePath -Raw
$allowedExtensions = $template.SelectNodes("//fileExtensions/add[@allowed='true']").fileExtension

function Test-Within([string]$Parent, [string]$Child) {
    $prefix = [IO.Path]::TrimEndingDirectorySeparator($Parent) + [IO.Path]::DirectorySeparatorChar
    return $Child.Equals($Parent, $pathComparer) -or $Child.StartsWith($prefix, $pathComparer)
}

function Assert-OrdinaryPath([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force
    while ($item) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Links and junctions are not supported: $($item.FullName)"
        }
        $item = if ($item -is [IO.DirectoryInfo]) { $item.Parent } else { $item.Directory }
    }
}

function Get-AccountDirectory([string]$Path) {
    if ($Path -notmatch '^[a-zA-Z]:[\\/]') { throw 'Use a fully qualified local directory.' }
    $full = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Path))
    if ($full -eq [IO.Path]::GetPathRoot($full) -or -not [IO.Directory]::Exists($full)) {
        throw "Provision a dedicated account directory first: $full"
    }
    Assert-OrdinaryPath $full
    return $full
}

function Get-TreeBytes([string]$Root) {
    # Skip linked entries: the publisher cannot read through them.
    $options = [IO.EnumerationOptions]::new()
    $options.RecurseSubdirectories = $true
    $options.IgnoreInaccessible = $false
    $options.AttributesToSkip = [IO.FileAttributes]::ReparsePoint
    [long]$total = 0
    foreach ($file in [IO.DirectoryInfo]::new($Root).EnumerateFiles('*', $options)) {
        $total += $file.Length
    }
    return $total
}

function Resolve-Source([string]$Root, [string]$RelativePath) {
    $segments = $RelativePath -split '[\\/]'
    foreach ($segment in $segments) {
        if (-not $segment -or $segment.StartsWith('.') -or $segment -match '[<>:"|?*\x00-\x1f]|[ .]$' -or
            $segment -match '^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(\.|$)') {
            throw "Use an ordinary account-relative file path: $RelativePath"
        }
    }
    $source = [IO.Path]::GetFullPath([IO.Path]::Combine($Root, ($segments -join '\')))
    if (-not (Test-Within $Root $source) -or -not [IO.File]::Exists($source)) {
        throw "File has not arrived in the account's DeskSync folder: $RelativePath"
    }
    Assert-OrdinaryPath $source
    return [IO.FileInfo]::new($source)
}

if (-not $IsWindows) { throw 'Run the publisher on the Windows IIS host.' }
$configFile = (Get-Item -LiteralPath $ConfigPath -Force).FullName
Assert-OrdinaryPath $configFile
$config = Get-Content -LiteralPath $configFile -Raw | ConvertFrom-Json -AsHashtable
if ($config -isnot [System.Collections.IDictionary] -or $config.accounts -isnot [System.Collections.IDictionary]) {
    throw 'The configuration must contain an accounts object.'
}

$profiles = @{}
$roots = [Collections.Generic.List[string]]::new()
$publicUrls = [Collections.Generic.List[string]]::new()
foreach ($id in $config.accounts.Keys) {
    $entry = $config.accounts[$id]
    if ($id -cnotmatch '^[a-z0-9][a-z0-9-]{0,62}$' -or $entry -isnot [System.Collections.IDictionary] -or
        $entry.storageLimitBytes -isnot [long] -or $entry.storageLimitBytes -le 0) {
        throw "Invalid ID or storageLimitBytes for account $id."
    }
    $source = Get-AccountDirectory $entry.syncRoot
    $public = Get-AccountDirectory $entry.publicRoot
    foreach ($root in @($source, $public)) {
        if (Test-Within $root $configFile) { throw 'Store the config outside all account folders.' }
        foreach ($other in $roots) {
            if ((Test-Within $root $other) -or (Test-Within $other $root)) {
                throw "Account folders must be separate: $root and $other"
            }
        }
        $roots.Add($root)
    }

    [uri]$baseUrl = $null
    if (-not [uri]::TryCreate($entry.publicBaseUrl, [UriKind]::Absolute, [ref]$baseUrl) -or
        $baseUrl.Scheme -ne 'https' -or $baseUrl.UserInfo -or $baseUrl.Query -or $baseUrl.Fragment -or
        $baseUrl.AbsolutePath -notmatch '^(/[a-zA-Z0-9_-]+)+/?$') {
        throw "Configure a dedicated HTTPS directory URL for account $id."
    }
    $url = $baseUrl.AbsoluteUri.TrimEnd('/')
    foreach ($otherUrl in $publicUrls) {
        if ($url.Equals($otherUrl, $pathComparer) -or $url.StartsWith("$otherUrl/", $pathComparer) -or
            $otherUrl.StartsWith("$url/", $pathComparer)) {
            throw 'Account public URLs must not overlap.'
        }
    }
    $publicUrls.Add($url)
    $profiles[$id] = @{ Source = $source; Public = $public; Url = $url; Limit = $entry.storageLimitBytes }
}
if (-not $profiles.ContainsKey($Account)) { throw "Publishing is not configured for $Account." }
$profile = $profiles[$Account]
$minimumFreeBytes = $config.minimumFreeBytes ?? 2GB
if ($minimumFreeBytes -isnot [long] -or $minimumFreeBytes -lt 0) {
    throw 'minimumFreeBytes must be a nonnegative integer.'
}

# Hold a server-wide lock beside the operator's configuration, including during staging.
$lockPath = Join-Path (Split-Path -Parent $configFile) '.desksync-publisher.lock'
if ([IO.File]::Exists($lockPath)) { Assert-OrdinaryPath $lockPath }
$lock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'Write', 'None')
$staged = [Collections.Generic.List[string]]::new()
$written = [Collections.Generic.List[string]]::new()
try {
    $items = [Collections.Generic.List[object]]::new()
    $planned = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
    [long]$newBytes = 0
    if ($PSCmdlet.ParameterSetName -eq 'Publish') {
        $request = Get-Content -LiteralPath $RequestPath -Raw | ConvertFrom-Json -AsHashtable
        if ($request -isnot [System.Collections.IDictionary] -or $request.files -isnot [array] -or
            -not $request.files.Count) { throw 'Use a request containing a nonempty files array.' }
        foreach ($file in $request.files) {
            if ($file -isnot [System.Collections.IDictionary] -or $file.path -isnot [string] -or
                $file.sha256 -isnot [string] -or $file.sha256 -notmatch '^[a-f0-9]{64}$') {
                throw 'Each file needs an account-relative path and the original SHA-256.'
            }
            $source = Resolve-Source $profile.Source $file.path
            $extension = $source.Extension.ToLowerInvariant()
            if ($extension -notin $allowedExtensions) { throw "Unsupported creator file type: $extension" }
            $digest = $file.sha256.ToLowerInvariant()
            $stem = [IO.Path]::GetFileNameWithoutExtension($source.Name)
            $slug = ($stem.ToLowerInvariant() -replace '[^a-z0-9]+', '-').Trim('-')
            if (-not $slug) { $slug = 'asset' }
            if ($slug.Length -gt 60) { $slug = $slug.Substring(0, 60).TrimEnd('-') }
            $name = ('{0}-{1}{2}' -f $slug, $digest.Substring(0, 20), $extension)
            $target = Join-Path $profile.Public $name
            if ((Test-Path -LiteralPath $target) -or $planned.ContainsKey($target)) {
                if ((Get-FileHash -LiteralPath $source.FullName -Algorithm SHA256).Hash -ne $digest) {
                    throw "Waiting for the approved version to sync: $($file.path)"
                }
            }
            if (Test-Path -LiteralPath $target) {
                Assert-OrdinaryPath $target
                if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $digest) {
                    throw "Existing publication differs from the approved checksum: $name"
                }
            } elseif ($planned.ContainsKey($target)) {
                if ($planned[$target].Digest -ne $digest) { throw "Publication name collision: $name" }
            } else {
                $planned.Add($target, @{ Source = $source.FullName; Digest = $digest; Bytes = $source.Length })
                $newBytes += $source.Length
            }
            $url = "$($profile.Url)/$name"
            $label = $stem -replace '([\\\[\]*_\x60])', '\$1'
            $items.Add([pscustomobject]@{
                path = $file.path
                url = $url
                sha256 = $digest
                markdown = "[$label]($url)"
            })
        }
    }

    $synced = Get-TreeBytes $profile.Source
    $published = Get-TreeBytes $profile.Public
    if ($newBytes -gt 0 -and ($synced + $published + $newBytes -gt $profile.Limit)) {
        throw 'This batch would exceed the account storage limit.'
    }
    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($profile.Public))
    if ($newBytes -gt 0 -and $drive.AvailableFreeSpace - $newBytes -lt $minimumFreeBytes) {
        throw 'This batch would leave less than the publishing disk reserve.'
    }

    foreach ($target in $planned.Keys) {
        $entry = $planned[$target]
        $part = Join-Path $profile.Public ('.' + [guid]::NewGuid().ToString('N') + '.desksync-upload')
        $staged.Add($part)
        Assert-OrdinaryPath $entry.Source
        $inputFile = [IO.File]::Open($entry.Source, 'Open', 'Read', 'Read')
        try {
            Assert-OrdinaryPath $entry.Source
            if ($inputFile.Length -ne $entry.Bytes) { throw "Source size changed: $($entry.Source)" }
            $outputFile = [IO.File]::Open($part, 'CreateNew', 'Write', 'None')
            try { $inputFile.CopyTo($outputFile) }
            finally { $outputFile.Dispose() }
        } finally { $inputFile.Dispose() }
        if ((Get-FileHash -LiteralPath $part -Algorithm SHA256).Hash -ne $entry.Digest) {
            throw "Waiting for the approved version to sync: $($entry.Source)"
        }
        $entry.Staged = $part
    }

    if ($newBytes -gt 0) {
        $synced = Get-TreeBytes $profile.Source
        if ($synced + $published + $newBytes -gt $profile.Limit) {
            throw 'The account exceeded its storage limit while the batch was being staged.'
        }
        if ($drive.AvailableFreeSpace -lt $minimumFreeBytes) {
            throw 'The publishing disk dropped below its free space reserve while staging.'
        }
    }
    foreach ($target in $planned.Keys) {
        [IO.File]::Move($planned[$target].Staged, $target)
        $written.Add($target)
    }
    [pscustomobject]@{
        account = $Account
        storageLimitBytes = $profile.Limit
        syncedBytes = $synced
        publishedBytes = $published + $newBytes
        availableBytes = [Math]::Max(0, $profile.Limit - $synced - $published - $newBytes)
        files = $items.ToArray()
    }
} catch {
    foreach ($target in $written) { [IO.File]::Delete($target) }
    throw
} finally {
    try { foreach ($part in $staged) { [IO.File]::Delete($part) } }
    finally { $lock.Dispose() }
}
