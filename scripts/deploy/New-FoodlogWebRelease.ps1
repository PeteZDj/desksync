#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Checkout,
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{40}$')][string]$Commit,
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference='Stop'
if($Version -eq '1.9.0'){throw 'The original Foody release already has a pinned build.'}
$actual=git -C $Checkout rev-parse HEAD
if($LASTEXITCODE -or $actual -cne $Commit){throw 'Check out the exact release commit first.'}
$asset="foodlog-foody-v$($Version.Replace('.','-'))"
$sources=[ordered]@{
    "$asset.css"='styles.css'; "$asset.js"='public/app-v2.js'; "$asset.svg"='public/foody.svg'
    'index.html'='index.html'; 'sw.js'='sw.js'
}
git -C $Checkout diff --quiet HEAD -- @($sources.Values)
if($LASTEXITCODE){throw 'Finish or commit changes to the website release sources first.'}
$path=[IO.Path]::GetFullPath($Output)
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))|Out-Null
$temp="$path.$([guid]::NewGuid().ToString('N')).new"
try{
    $zip=[IO.Compression.ZipFile]::Open($temp,'Create')
    try{
        foreach($name in @($sources.Keys)+@('release.json')){
            if($name -eq 'release.json'){
                $body=ConvertTo-Json -InputObject @{version=$Version;commit=$Commit} -Compress
            }else{
                $body=[IO.File]::ReadAllText((Join-Path $Checkout $sources[$name])).Replace([string][char]13+[char]10,[string][char]10)
                if($name -in @('index.html','sw.js')){
                    $body=$body -replace 'styles\.css\?v=\d+|foodlog-foody-v[\d-]+\.css',"$asset.css"
                    $body=$body -replace 'app-v2\.js\?v=\d+|foodlog-foody-v[\d-]+\.js',"$asset.js"
                    $body=$body -replace '(?<!foodlog-)foody\.svg\?v=\d+|foodlog-foody-v[\d-]+\.svg',"$asset.svg"
                    foreach($ext in 'css','js','svg'){if(-not $body.Contains("$asset.$ext")){throw "$name does not reference the $ext release asset."}}
                }
            }
            $entry=$zip.CreateEntry($name)
            $entry.LastWriteTime=[DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero)
            $writer=[IO.StreamWriter]::new($entry.Open(),[Text.UTF8Encoding]::new($false))
            try{$writer.Write($body)}finally{$writer.Dispose()}
        }
    }finally{$zip.Dispose()}
    [IO.File]::Move($temp,$path)
}finally{[IO.File]::Delete($temp)}
Get-FileHash -LiteralPath $path -Algorithm SHA256
