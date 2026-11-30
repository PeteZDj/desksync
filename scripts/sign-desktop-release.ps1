param([Parameter(Mandatory)][string[]]$Packages,[Parameter(Mandatory)][string]$Version,[string]$KeyPath='C:/ProgramData/DesksyncRelease/update-signing.pem')
$ErrorActionPreference='Stop'
$repo=Split-Path -Parent $PSScriptRoot
$out=Join-Path $repo releases
$rsa=[Security.Cryptography.RSA]::Create()
$rsa.ImportFromPem([IO.File]::ReadAllText($KeyPath))
$public=[Security.Cryptography.RSA]::Create()
$public.ImportFromPem([IO.File]::ReadAllText((Join-Path $repo src/Shared/UpdatePublicKey.pem)))
foreach($p in $Packages){
 $file=Get-Item -LiteralPath $p
 if($file.Name -notmatch '^Desksync-(\d+\.\d+\.\d+)-(mac|linux)-(x64|amd64|arm64)\.(pkg|deb)$' -or $Matches[1] -ne $Version){throw 'Unexpected installer name'}
 $platform=$Matches[2]
 $arch=if($Matches[3] -eq 'amd64'){'x64'}else{$Matches[3]}
 $data=[ordered]@{platform=$platform;arch=$arch;version=$Version;url="https://github.com/PeteZDj/desksync/releases/download/v$Version-desktop/$($file.Name)";bytes=$file.Length;sha256=(Get-FileHash $file.FullName).Hash.ToLowerInvariant()}
 $bytes=[Text.Encoding]::UTF8.GetBytes(($data|ConvertTo-Json -Compress))
 $signature=$rsa.SignData($bytes,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pss)
 if(!$public.VerifyData($bytes,$signature,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pss)){throw 'Unexpected signing key'}
 [IO.File]::WriteAllBytes((Join-Path $out "$platform-$arch.json"),$bytes)
 [IO.File]::WriteAllText((Join-Path $out "$platform-$arch.sig"),[Convert]::ToBase64String($signature))
}
$public.Dispose(); $rsa.Dispose()
