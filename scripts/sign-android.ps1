#Requires -Version 7.4
param([switch]$Initialize)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Use the Windows account that owns the Android release key.' }
$root = Split-Path $PSScriptRoot -Parent
Set-Location -LiteralPath $root
$dir = Join-Path $HOME '.android\TieU-Signing'
$store = Join-Path $dir 'release.p12'
$protected = Join-Path $dir 'pass.dpapi'
$pin = Join-Path $PSScriptRoot 'android-cert.sha256'
$keytool = Join-Path $env:JAVA_HOME 'bin\keytool.exe'
$signer = Join-Path $env:ANDROID_HOME 'build-tools\36.0.0\apksigner.bat'
$file = 'out/mobile/TieU-Android-unsigned.apk'
$apk = 'out/mobile/tieu-android-1.0.0.apk'
if ($env:TIEU_SIGN_PASSWORD) { throw 'Reserved environment variable already in use.' }
if ($Initialize) {
  if ((Test-Path $dir) -or (Test-Path $pin)) { throw 'A signing identity already exists.' }
  $security = [Security.AccessControl.DirectorySecurity]::new()
  $security.SetAccessRuleProtection($true, $false)
  $security.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
    [Security.Principal.WindowsIdentity]::GetCurrent().User, 'FullControl',
    'ContainerInherit, ObjectInherit', 'None', 'Allow'))
  [IO.FileSystemAclExtensions]::Create([IO.DirectoryInfo]::new($dir), $security)
  $secret = ConvertTo-SecureString ([Convert]::ToHexString(
    [Security.Cryptography.RandomNumberGenerator]::GetBytes(36))) -AsPlainText -Force
  ConvertFrom-SecureString $secret | Out-File -Encoding ascii -NoClobber $protected
  try {
    $env:TIEU_SIGN_PASSWORD = [Net.NetworkCredential]::new('', $secret).Password
    & $keytool -genkeypair -alias tieu -keyalg RSA -keysize 3072 -sigalg SHA256withRSA -validity 12000 -storetype PKCS12 -keystore $store -storepass:env TIEU_SIGN_PASSWORD -dname 'CN=TieU Android,O=TieU' -noprompt
    if ($LASTEXITCODE) { throw 'Key creation failed. Inspect the protected directory before retrying.' }
    & $keytool -exportcert -alias tieu -keystore $store -storepass:env TIEU_SIGN_PASSWORD -file "$dir\public.der"
    if ($LASTEXITCODE) { throw 'Certificate export failed.' }
    (Get-FileHash "$dir\public.der").Hash | Out-File -Encoding ascii -NoClobber $pin
  } finally {
    Remove-Item Env:TIEU_SIGN_PASSWORD -ErrorAction SilentlyContinue
    $secret.Dispose()
  }
  return
}
$expected = (Get-Content -Raw $pin).Trim()
if ($expected -notmatch '^[0-9A-F]{64}$') { throw 'Missing or malformed certificate pin.' }
python -B -X utf8 -c "from pathlib import Path; from mobile.build import verify; verify(Path('$file'), release=True, signed=False)"
if ($LASTEXITCODE) { throw 'Unexpected APK identity or permissions.' }
$secret = ConvertTo-SecureString (Get-Content -Raw $protected).Trim()
try {
  $env:TIEU_SIGN_PASSWORD = [Net.NetworkCredential]::new('', $secret).Password
  & $signer sign --ks $store --ks-key-alias tieu --ks-pass env:TIEU_SIGN_PASSWORD --v4-signing-enabled false --out "$apk.tmp" $file
  if ($LASTEXITCODE) { throw 'APK signing failed.' }
} finally {
  Remove-Item Env:TIEU_SIGN_PASSWORD -ErrorAction SilentlyContinue
  $secret.Dispose()
}
$proof = & $signer verify --verbose --print-certs "$apk.tmp"
if ($LASTEXITCODE -or !($proof -match "^Signer #1 certificate SHA-256 digest: $expected$") -or
    !($proof -match '^Number of signers: 1$')) { throw 'Unexpected Android signature.' }
Move-Item -LiteralPath "$apk.tmp" -Destination $apk -Force
Get-FileHash -LiteralPath $apk
