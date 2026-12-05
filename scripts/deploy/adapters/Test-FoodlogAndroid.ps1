#Requires -Version 7.2
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][string]$Artifact,
    [Parameter(Mandatory)][version]$Version,
    [Parameter(Mandatory)][string]$Java,
    [Parameter(Mandatory)][string]$ApkSignerJar,
    [Parameter(Mandatory)][string]$Aapt,
    [Parameter(Mandatory)][string]$PackageId,
    [Parameter(Mandatory)][string]$SignerSha256
)
$ErrorActionPreference = 'Stop'
$verified = & $Java -jar $ApkSignerJar verify --print-certs $Artifact
if ($LASTEXITCODE -ne 0) { throw 'Android signature validation failed.' }
$signers = @($verified | ForEach-Object {
    if ($_ -match '^Signer #\d+ certificate SHA-256 digest: ([a-fA-F0-9]{64})$') { $Matches[1] }
})
if ($signers.Count -ne 1 -or $signers[0] -ne $SignerSha256) {
    throw 'The APK is not signed by the pinned Foodlog signer.'
}
$badging = & $Aapt dump badging $Artifact
if ($LASTEXITCODE -ne 0) { throw 'Could not read the APK manifest.' }
$packageLine = $badging | Where-Object { $_ -match '^package:' } | Select-Object -First 1
if ($packageLine -notmatch "^package: name='([^']+)' versionCode='([0-9]+)' versionName='([^']+)'" -or
    $Matches[1] -cne $PackageId -or $Matches[3] -cne $Version.ToString()) {
    throw 'The APK package ID or release version did not match the request.'
}
$code = $Matches[2]
if ($PSCmdlet.ShouldProcess("$PackageId $Version (version code $code)", 'Verify Foodlog Android release')) {
    throw 'The Foodlog Android publisher is configured for dry runs only.'
}
