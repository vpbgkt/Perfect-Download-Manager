# Builds the AI pack (perfectdm.exe, the helper AI apps talk to), signs it and publishes it. PDM downloads
# it when the user switches on AI apps (src/PDM.App.Core/AiApps/AiPack.cs), so it is not in the installer.
#
# The pack has its own version and is released only when src/PDM.Agent or src/PDM.AgentProtocol changes.
# Every PDM that has AI apps switched on takes the newer pack at its next start. Raise AgentPipe.Version
# only together with a PDM release: a PDM refuses a pack that speaks another protocol version.
#
# Needs: Visual Studio's C++ tools, node, and the AWS CLI with access to the update bucket and the
# signing key (see backend/updates/sign-release.ps1).
#
# Usage:
#   ./build/publish-ai-pack.ps1 -Version 1.0.0              build, sign, upload
#   ./build/publish-ai-pack.ps1 -Version 1.0.0 -BuildOnly   build the zip and stop

param(
    [Parameter(Mandatory = $true)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [switch]$BuildOnly,
    [string]$Region = "ap-south-1",
    [string]$BucketName = "pdm-updates",
    [string]$PrivateKeyParam = "/pdm/updates/private-key"
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$out = Join-Path $repo "dist/ai-pack"
$zip = Join-Path $repo "dist/perfectdm-$Version.zip"

# The linker lookup calls vswhere.exe by name (see publish-aot-dist.ps1).
$env:PATH = "$(Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer');$env:PATH"

if (Test-Path $out) { Remove-Item $out -Recurse -Force }
dotnet publish (Join-Path $repo "src/PDM.Agent/PDM.Agent.csproj") -c Release -r win-x64 -p:PublishAot=true `
    -p:StripSymbols=true "-p:Version=$Version" -o $out --nologo
if ($LASTEXITCODE -ne 0) { throw "publish failed" }

$exe = Join-Path $out "perfectdm.exe"
$built = (& $exe version | Out-String).Trim()
if ($built -ne $Version) { throw "perfectdm.exe reports version '$built', not $Version" }

if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path $exe -DestinationPath $zip -CompressionLevel Optimal
$size = (Get-Item $zip).Length
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()
Write-Host ("Pack: {0} ({1:N2} MB), SHA-256 {2}" -f $zip, ($size / 1MB), $hash)
if ($BuildOnly) { return }

# What PDM will check against: its own copy of the public key and protocol version.
$config = Get-Content (Join-Path $repo "src/PDM.Licensing/Aws/LicensingConfig.cs") -Raw
$publicKey = [regex]::Match($config, 'UpdatePublicKeyBase64\s*=\s*"([^"]+)"').Groups[1].Value
$messages = Get-Content (Join-Path $repo "src/PDM.AgentProtocol/AgentMessages.cs") -Raw
$protocol = [regex]::Match($messages, 'const int Version = (\d+);').Groups[1].Value
if (-not $publicKey -or -not $protocol) { throw "Could not read the public key or the protocol version from the source" }

$account = (aws sts get-caller-identity --query Account --output text)
if ($LASTEXITCODE -ne 0) { throw "aws sts get-caller-identity failed" }
$bucket = "$BucketName-$($account.Trim())-aps1"
$packageUrl = "https://$bucket.s3.$Region.amazonaws.com/ai-pack/perfectdm-$Version.zip"

# A published version is never replaced: a PDM that is downloading it would get a mix.
aws s3api head-object --bucket $bucket --key "ai-pack/perfectdm-$Version.zip" --region $Region 2>$null | Out-Null
if ($LASTEXITCODE -eq 0) { throw "Version $Version is already published. Choose a higher one." }

$manifest = Join-Path $repo "dist/ai-pack-manifest-$Version.json"
$signer = Join-Path ([System.IO.Path]::GetTempPath()) "pdm-sign-$([guid]::NewGuid().ToString('N')).mjs"
$pem = New-TemporaryFile
try {
    $parameter = aws ssm get-parameter --name $PrivateKeyParam --region $Region --with-decryption --output json
    if ($LASTEXITCODE -ne 0) { throw "Could not fetch the signing key" }
    [System.IO.File]::WriteAllText($pem.FullName, (($parameter | Out-String) | ConvertFrom-Json).Parameter.Value)

    # The signed text must match AiPackManifest.SignedBytes. Its first line keeps it from passing as a
    # signature for a PDM update, which the same key signs.
    @'
import crypto from "node:crypto";
import fs from "node:fs";

const [pemFile, publicKey, out, version, protocol, url, size, hash] = process.argv.slice(2);
const text = Buffer.from(["pdm-ai-pack", version, protocol, url, size, hash].join("\n"), "utf8");
const signature = crypto.sign("sha256", text, { key: fs.readFileSync(pemFile, "utf8"), dsaEncoding: "der" });

const embedded = crypto.createPublicKey({ key: Buffer.from(publicKey, "base64"), format: "der", type: "spki" });
if (!crypto.verify("sha256", text, { key: embedded, dsaEncoding: "der" }, signature)) {
  console.error("The signing key does not belong to the public key in PDM.");
  process.exit(1);
}

fs.writeFileSync(out, JSON.stringify({
  Version: version, Protocol: Number(protocol), PackageUrl: url, PackageSizeBytes: Number(size),
  PackageSha256: hash, Signature: signature.toString("base64")
}, null, 2));
'@ | Set-Content $signer -Encoding ascii
    node $signer $pem.FullName $publicKey $manifest $Version $protocol $packageUrl $size $hash
    if ($LASTEXITCODE -ne 0) { throw "signing failed" }
} finally {
    Remove-Item $pem.FullName, $signer -Force -ErrorAction SilentlyContinue
}

# The package first, so the manifest never names a file that is not there yet.
aws s3 cp $zip "s3://$bucket/ai-pack/perfectdm-$Version.zip" --region $Region --only-show-errors
if ($LASTEXITCODE -ne 0) { throw "package upload failed" }
aws s3 cp $manifest "s3://$bucket/ai-pack/manifest.json" --content-type "application/json" `
    --cache-control "no-cache" --region $Region --only-show-errors
if ($LASTEXITCODE -ne 0) { throw "manifest upload failed" }

Write-Host "Published AI pack $Version. PDM reads https://$bucket.s3.$Region.amazonaws.com/ai-pack/manifest.json"
