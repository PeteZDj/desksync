#Requires -Version 7.2
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][string]$Artifact,
    [Parameter(Mandatory)][version]$Version,
    [Parameter(Mandatory)][string]$Policy,
    [ValidatePattern('^[a-f0-9]{40}$')][string]$Commit,
    [version]$UpgradeFrom
)
$ErrorActionPreference='Stop'
$p=Get-Content -LiteralPath $Policy -Raw | ConvertFrom-Json -AsHashtable
$root=[IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([string]$p.root))
if(-not (Test-Path -LiteralPath $root -PathType Container)){throw 'Publish root does not exist.'}
$versionText=$Version.ToString()
$artifactInfo=Get-Item -LiteralPath $Artifact
$hash=(Get-FileHash -LiteralPath $Artifact).Hash.ToLowerInvariant()
if($p.pinnedArtifacts -and $p.pinnedArtifacts[$versionText] -and $p.pinnedArtifacts[$versionText] -ne $hash){
    throw 'Artifact does not match the server-verified inventory for this version.'
}
$directory=Split-Path -Parent (Get-Item -LiteralPath $Policy).FullName
$temp=Join-Path (Join-Path $directory 'Transactions') ([guid]::NewGuid().ToString('N'))
$previous=[ordered]@{}
$headers=@{'Cache-Control'='no-cache'}
$assetRoot=[string]$p.assetBase
$public=[string]$p.publicBase

function Hash-Of([string]$File){(Get-FileHash -LiteralPath $File).Hash.ToLowerInvariant()}
function Open-Catalog([string]$Path){
    $envelope=Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
    $body=[Convert]::FromBase64String($envelope.payload)
    $rsa=[Security.Cryptography.RSA]::Create()
    try{
        $rsa.ImportFromPem([IO.File]::ReadAllText($p.publicKey))
        if(-not $rsa.VerifyData($body,[Convert]::FromBase64String($envelope.signature),
            [Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)){
            throw 'The release catalog signature does not match the established Suite key.'
        }
    }finally{$rsa.Dispose()}
    [Text.Encoding]::UTF8.GetString($body) | ConvertFrom-Json -AsHashtable -NoEnumerate
}
function Sign-Catalog([object]$Payload,[string]$Path){
    $body=[Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $Payload -Depth 14 -Compress))
    $key=[Security.Cryptography.CngKey]::Open('AfroSoftware Desktop Suite Release 1')
    try{
        $rsa=[Security.Cryptography.RSACng]::new($key)
        try{
            $signed=$rsa.SignData($body,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pkcs1)
            @{payload=[Convert]::ToBase64String($body);signature=[Convert]::ToBase64String($signed)} |
                ConvertTo-Json -Compress | Set-Content -LiteralPath $Path -Encoding utf8
        }finally{$rsa.Dispose()}
    }finally{$key.Dispose()}
    $null=Open-Catalog $Path
}
function Assert-Android {
    $output=& $p.java -jar $p.apkSigner verify --print-certs $Artifact
    if($LASTEXITCODE){throw 'APK signature verification failed.'}
    $certs=@($output | ForEach-Object {if($_ -match '^Signer #\d+ certificate SHA-256 digest: ([a-f0-9]{64})$'){$Matches[1]}})
    if($certs.Count -ne 1 -or $certs[0] -ine $p.certificate){
        throw 'APK signer does not match the existing release identity.'
    }
    $badging=& $p.aapt dump badging $Artifact
    if($LASTEXITCODE){throw 'APK manifest inspection failed.'}
    $match=@($badging | Select-String "^package: name='([^']+)' versionCode='(\d+)' versionName='([^']+)'")
    if($match.Count -ne 1 -or $match[0].Matches[0].Groups[1].Value -cne $p.package -or
        $match[0].Matches[0].Groups[3].Value -cne $versionText){throw 'APK package or versionName is incorrect.'}
    if($p.kind -eq 'foodlog-android' -and -not ($badging -match "uses-permission: name='android.permission.REQUEST_INSTALL_PACKAGES'")){
        throw 'The Foodlog APK is missing the website updater permission.'
    }
    return [long]$match[0].Matches[0].Groups[2].Value
}
function Record-Previous([string]$Target){
    if($previous.Contains($Target)){return}
    if(Test-Path -LiteralPath $Target){
        $backup=Join-Path $temp ("prior-"+$previous.Count)
        [IO.File]::Copy($Target,$backup)
        $previous[$Target]=$backup
    }else{$previous[$Target]=''}
}
function Replace-ReleaseFile([string]$Source,[string]$Target,[switch]$Immutable){
    if($Immutable -and (Test-Path -LiteralPath $Target)){
        if((Hash-Of $Target) -ne (Hash-Of $Source)){throw 'An immutable release file already has different bytes.'}
        return
    }
    Record-Previous $Target
    [IO.Directory]::CreateDirectory((Split-Path -Parent $Target)) | Out-Null
    $part="$Target.$([guid]::NewGuid().ToString('N')).new"
    try{
        [IO.File]::Copy($Source,$part)
        if((Hash-Of $Source) -ne (Hash-Of $part)){throw 'The staged release file failed SHA-256 verification.'}
        [IO.File]::Move($part,$Target,(-not $Immutable))
    }finally{[IO.File]::Delete($part)}
}
function Get-Live([string]$Url,[string]$Name){
    $target=Join-Path $temp $Name
    $probe="$Url$(if($Url.Contains('?')){'&'}else{'?'})desksync_probe=$([guid]::NewGuid().ToString('N'))"
    $response=Invoke-WebRequest -Uri $probe -Headers $headers -OutFile $target -PassThru -TimeoutSec 100 -MaximumRedirection 2
    if($response.StatusCode -ne 200){throw "Live verification could not read $Url"}
    return $target
}
function Assert-LiveHash([string]$Url,[string]$Expected){
    $read=Get-Live $Url 'asset-probe.bin'
    if((Hash-Of $read) -ne $Expected){throw "The live asset SHA-256 differs at $Url"}
}
function Assert-LiveCatalogRow([string]$CatalogUrl,[string]$Package,[string]$ProductId,[string]$ExpectedUrl){
    $verified=Open-Catalog (Get-Live $CatalogUrl 'catalog-live.json')
    $liveRow=@(if($Package){$verified.apps | Where-Object package -ceq $Package}
               else{$verified | Where-Object id -ceq $ProductId})
    if($liveRow.Count -ne 1 -or $liveRow[0].sha256 -ne $hash -or $liveRow[0].version -cne $versionText -or
        $liveRow[0].url -cne $ExpectedUrl -or $liveRow[0].bytes -ne $artifactInfo.Length -or
        ($Package -and ($liveRow[0].certificate -cne $p.certificate -or $liveRow[0].code -ne $code))){
        throw 'The live signed Suite catalog did not advertise the verified release.'
    }
}
function Invoke-Original([hashtable]$Arguments,[switch]$DryRun){
    if((Hash-Of $p.publisher) -ne $p.publisherSha256){throw 'The pinned release publisher has changed.'}
    if($DryRun){$Arguments.WhatIf=$true}
    & $p.publisher @Arguments
}
function Get-WebAssets {
    $zip=[IO.Compression.ZipFile]::OpenRead($Artifact)
    try{
        $records=[Collections.Generic.List[object]]::new()
        foreach($entry in $zip.Entries){
            if($entry.FullName -match '^foodlog-foody-v1\.(js|css|svg)$'){
                $records.Add($entry.FullName)
            }
        }
        $records.ToArray()
    }finally{$zip.Dispose()}
}

function Get-VersionedWebAssets {
    if (-not $Commit -or $versionText -notmatch '^\d+\.\d+\.\d+$') { throw 'A three-part version and approved Git commit are required.' }
    $prefix = "foodlog-foody-v$($versionText.Replace('.','-'))"
    $assets = @("$prefix.css","$prefix.js","$prefix.svg")
    $names = $assets + @('index.html','sw.js','release.json')
    $zip = [IO.Compression.ZipFile]::OpenRead($Artifact)
    try {
        if ($zip.Entries.Count -ne $names.Count) { throw 'Expected the five deployable website files and release.json.' }
        foreach ($name in $names) {
            $records = @($zip.Entries | Where-Object FullName -CEQ $name)
            if ($records.Count -ne 1 -or $records[0].Length -lt 1 -or $records[0].Length -gt 2MB) {
                throw "Missing, duplicate or oversized website entry: $name"
            }
        }
        foreach ($name in @('index.html','sw.js','release.json')) {
            $stream = [IO.StreamReader]::new($zip.GetEntry($name).Open())
            try { $body = $stream.ReadToEnd() } finally { $stream.Dispose() }
            if ($name -eq 'release.json') {
                $manifest = $body | ConvertFrom-Json
                if ($manifest.version -cne $versionText -or $manifest.commit -cne $Commit) {
                    throw 'The website manifest version or commit differs from the signed request.'
                }
            } else {
                foreach ($asset in $assets) {
                    if (-not $body.Contains($asset)) { throw "$name does not reference $asset" }
                }
            }
        }
        return $assets
    } finally { $zip.Dispose() }
}

if($p.kind -eq 'foodlog-web'){
    if ($p.currentVersionFile -and (Test-Path -LiteralPath $p.currentVersionFile) -and
        $Version -le [version]([IO.File]::ReadAllText($p.currentVersionFile).Trim())) {
        throw 'The website release version must advance the current live version.'
    }
    $arguments=@{Package=$Artifact;Version=$versionText;WebRoot=$root}
    $legacyWeb = $versionText -ceq '1.9.0'
    if ($legacyWeb) {
        Invoke-Original $arguments -DryRun
        $assets = @(Get-WebAssets)
    } else {
        $assets = @(Get-VersionedWebAssets)
    }
}elseif($p.kind -eq 'foodlog-android'){
    $code=Assert-Android
    if($UpgradeFrom){
        $current=(Get-Content -LiteralPath (Join-Path $root 'versions.json') -Raw | ConvertFrom-Json).apps.foodlog.versionName
        if([version]$current -ne $UpgradeFrom){throw 'The Android upgrade smoke test did not use the currently published Foodlog version.'}
    }
    $arguments=@{Apk=$Artifact;Version=$versionText;Downloads=$root;BuildTools=$p.buildTools;ExpectedCertificate=$p.certificate;Notes=$p.notes}
    Invoke-Original $arguments -DryRun
    if($p.suiteAndroidRoot){
        $suiteCatalogPath=Join-Path $p.suiteAndroidRoot 'catalog.json'
        $catalog=Open-Catalog $suiteCatalogPath
        $rows=@($catalog.apps | Where-Object package -ceq $p.package)
        if($catalog.channel -cne 'afrosoftware-android-v1' -or $rows.Count -gt 1 -or
            ($rows.Count -eq 1 -and ($code -le $rows[0].code -or $Version -le [version]$rows[0].version))){
            throw 'Foodlog Android version and versionCode must advance the signed Suite catalog.'
        }
        $suitePath="$($p.package)/$code/foodlog-$versionText.apk"
        $suiteUrl="$($p.suiteAndroidBase)/$suitePath"
        $row=@{
            name='Foodlog'; package=$p.package; version=$versionText; code=$code
            description='Food diary, meal planning and hydration tracking.'
            url=$suiteUrl; bytes=$artifactInfo.Length; sha256=$hash; certificate=$p.certificate
        }
        $catalog.apps=@($catalog.apps | Where-Object package -CNE $p.package)+@($row)
    }
}elseif($p.kind -eq 'suite-windows'){
    if($artifactInfo.VersionInfo.ProductName.Trim() -cne 'AfroSoftware Suite' -or
        $artifactInfo.VersionInfo.ProductVersion.Trim() -cne $versionText){throw 'Windows installer metadata does not match the Suite and requested version.'}
    $catalog=Open-Catalog (Join-Path $root 'catalog.json')
    $rows=@($catalog | Where-Object id -ceq 'suite')
    if($rows.Count -ne 1 -or $Version -le [version]$rows[0].version){throw 'Suite Windows version must advance the signed catalog.'}
    $row=$rows[0]
    $leaf="AfroSoftware-Suite-Setup-$versionText.exe"
    $versioned=$leaf
    $row.version=$versionText
    $row.url="$assetRoot/$leaf"
    $row.bytes=$artifactInfo.Length
    $row.sha256=$hash
}elseif($p.kind -eq 'suite-android'){
    $code=Assert-Android
    $catalog=Open-Catalog (Join-Path $root 'catalog.json')
    $rows=@($catalog.apps | Where-Object package -ceq $p.package)
    if($rows.Count -ne 1 -or $code -le $rows[0].code -or $Version -le [version]$rows[0].version){
        throw 'Suite Android version and versionCode must advance the signed catalog.'
    }
    $row=$rows[0]
    if($UpgradeFrom -and [version]$row.version -ne $UpgradeFrom){throw 'The Android upgrade smoke test did not use the currently published Suite version.'}
    $leaf="AfroSoftware-$versionText.apk"
    $versioned="$($p.package)/$code/$leaf"
    $row.version=$versionText
    $row.code=$code
    $row.url="$assetRoot/$versioned"
    $row.bytes=$artifactInfo.Length
    $row.sha256=$hash
    $row.certificate=$p.certificate
}else{throw 'The server publisher policy specifies an unsupported application.'}

if(-not $PSCmdlet.ShouldProcess($root,"Promote and verify $($p.kind) $Version")){return}
New-Item -ItemType Directory -Path $temp -Force | Out-Null
try{
    switch($p.kind){
        'foodlog-web' {
            $zip=[IO.Compression.ZipFile]::OpenRead($Artifact)
            try{
                foreach($name in $assets){
                    $path=Join-Path $temp $name
                    [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry($name),$path)
                    Replace-ReleaseFile $path (Join-Path $root $name) -Immutable
                    Assert-LiveHash "$public/$name" (Hash-Of $path)
                }
                if (-not $legacyWeb) {
                    foreach ($name in @('sw.js','index.html')) {
                        $path = Join-Path $temp $name
                        [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry($name),$path)
                        Replace-ReleaseFile $path (Join-Path $root $name)
                    }
                }
            }finally{$zip.Dispose()}
            if ($legacyWeb) {
                foreach($name in @('index.html','sw.js')){Record-Previous (Join-Path $root $name)}
                $arguments.Remove('WhatIf')
                Invoke-Original $arguments
            }
            foreach($url in @("$public/app","$public/sw.js")){
                $source=[IO.File]::ReadAllText((Get-Live $url 'entry-probe.txt'))
                foreach($name in $assets){if(-not $source.Contains($name)){throw "Live entry $url does not reference $name"}}
            }
            if ($p.currentVersionFile) {
                $stateFile = Join-Path $temp 'website-version.txt'
                [IO.File]::WriteAllText($stateFile,$versionText)
                Replace-ReleaseFile $stateFile $p.currentVersionFile
            }
        }
        'foodlog-android' {
            $leaf="foodlog-$versionText.apk"
            Replace-ReleaseFile $Artifact (Join-Path $root $leaf) -Immutable
            Assert-LiveHash "$assetRoot/$leaf" $hash
            if($suiteCatalogPath){
                $candidate=Join-Path $temp 'catalog-next.json'
                Sign-Catalog $catalog $candidate
                Replace-ReleaseFile $Artifact (Join-Path $p.suiteAndroidRoot $suitePath) -Immutable
                Assert-LiveHash $suiteUrl $hash
            }
            foreach($name in @('foodlog-android.apk','foodlog.apk','versions.json')){Record-Previous (Join-Path $root $name)}
            $arguments.Remove('WhatIf')
            Invoke-Original $arguments
            $feed=Get-Content -LiteralPath (Get-Live "$assetRoot/versions.json" 'foodlog-feed.json') -Raw | ConvertFrom-Json
            if($feed.apps.foodlog.versionName -cne $versionText -or $feed.apps.foodlog.versionCode -ne $code -or
                $feed.apps.foodlog.sha256 -ne $hash -or $feed.apps.foodlog.apkUrl -cne "$assetRoot/$leaf"){
                throw 'The live Foodlog feed did not advertise the verified release.'
            }
            if($suiteCatalogPath){
                Replace-ReleaseFile $candidate $suiteCatalogPath
                Assert-LiveCatalogRow -CatalogUrl "$($p.suiteAndroidBase)/catalog.json" -Package $p.package -ExpectedUrl $suiteUrl
            }
        }
        default {
            $candidate=Join-Path $temp 'catalog-next.json'
            Sign-Catalog $catalog $candidate
            Replace-ReleaseFile $Artifact (Join-Path $root $versioned) -Immutable
            Assert-LiveHash $row.url $hash
            Replace-ReleaseFile $Artifact (Join-Path $root $p.alias)
            Replace-ReleaseFile $candidate (Join-Path $root 'catalog.json')
            Assert-LiveCatalogRow -CatalogUrl "$assetRoot/catalog.json" -Package $p.package -ProductId 'suite' -ExpectedUrl $row.url
        }
    }
    "Published and verified $($p.kind) $versionText."
}catch{
    $failure=$_.Exception.Message
    $targets=@($previous.Keys)
    [array]::Reverse($targets)
    $rollbackErrors=[Collections.Generic.List[string]]::new()
    foreach($target in $targets){
        try{
            $backup=$previous[$target]
            if($backup){
                $part="$target.$([guid]::NewGuid().ToString('N')).rollback"
                try{[IO.File]::Copy($backup,$part);[IO.File]::Move($part,$target,$true)}
                finally{[IO.File]::Delete($part)}
                if((Hash-Of $target) -ne (Hash-Of $backup)){throw 'Rollback hash mismatch.'}
            }else{[IO.File]::Delete($target)}
        }catch{$rollbackErrors.Add([IO.Path]::GetFileName($target))}
    }
    if($rollbackErrors.Count){throw "$failure Rollback needs operator review for $($rollbackErrors -join ', '). Recovery copies: $temp"}
    throw "ROLLBACK_VERIFIED: $failure Previous live files were restored."
}
