<#
  build-installer.ps1 - one command to produce installer\out\DeltaT-Setup-<ver>.exe

  Steps:
    1. Publish DeltaT.App self-contained (bundles .NET 8 - target machines need nothing).
    2. Compile installer\DeltaT.iss with Inno Setup's ISCC.

  Usage (from anywhere):
    powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
    ...optional: -Runtime win-x64  -Configuration Release  -SkipPublish

  For a signed release, pass -SigningThumbprint for a publicly trusted code-signing
  certificate accessible in CurrentUser\My. SignTool must be installed with the Windows SDK.
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [switch]$SkipPublish,
    [ValidatePattern('^[0-9a-fA-F]{40}$')]
    [string]$SigningThumbprint,
    [string]$SignToolPath,
    [uri]$TimestampServer = 'http://timestamp.digicert.com'
)

$ErrorActionPreference = 'Stop'

$InstallerDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$RepoRoot     = Split-Path -Parent $InstallerDir
$AppProject   = Join-Path $RepoRoot 'src\DeltaT.App\DeltaT.App.csproj'
$PublishDir   = Join-Path $InstallerDir 'publish'
$IssFile      = Join-Path $InstallerDir 'DeltaT.iss'

# --- Version: read <Version> from the app .csproj so the installer name matches ---
[xml]$csproj = Get-Content $AppProject
$Version = ($csproj.Project.PropertyGroup.Version | Where-Object { $_ }) | Select-Object -First 1
if (-not $Version) { $Version = '1.0.0' }
Write-Host "DeltaT version: $Version" -ForegroundColor Cyan

$IsccSigningArguments = @()
if ($SigningThumbprint) {
    $Certificate = Get-Item -LiteralPath "Cert:\CurrentUser\My\$SigningThumbprint"
    if (-not $Certificate.HasPrivateKey) {
        throw "The selected signing certificate has no accessible private key."
    }
    if (-not $SignToolPath) {
        $SignToolPath = (Get-Command signtool.exe -ErrorAction SilentlyContinue).Source
    }
    if (-not $SignToolPath) {
        $SdkBin = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
        $SignToolPath = Get-ChildItem -Path "$SdkBin\*\x64\signtool.exe" -File |
            Sort-Object { [version]$_.Directory.Parent.Name } -Descending |
            Select-Object -First 1 -ExpandProperty FullName
    }
    if (-not $SignToolPath) {
        throw 'SignTool.exe was not found. Install the Windows SDK or pass -SignToolPath.'
    }
    $SignToolPath = (Resolve-Path -LiteralPath $SignToolPath).Path
    $TimestampUrl = $TimestampServer.AbsoluteUri
}

# --- 1. Publish (self-contained, single folder) ---
if (-not $SkipPublish) {
    if (Test-Path $PublishDir) { Remove-Item $PublishDir -Recurse -Force }
    Write-Host "Publishing $Runtime self-contained..." -ForegroundColor Cyan
    dotnet publish $AppProject `
        -c $Configuration `
        -r $Runtime `
        --self-contained true `
        -p:PublishSingleFile=false `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $PublishDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit $LASTEXITCODE)" }
} else {
    Write-Host "Skipping publish (using existing $PublishDir)" -ForegroundColor Yellow
}

if (-not (Test-Path (Join-Path $PublishDir 'DeltaT.App.exe'))) {
    throw "Publish output missing DeltaT.App.exe - cannot build installer."
}

if ($SigningThumbprint) {
    # The installed payload needs embedded signatures before it is compressed.
    Get-ChildItem -LiteralPath $PublishDir -Recurse -File |
        Where-Object { $_.Extension -in '.exe', '.dll' } |
        ForEach-Object {
            $FilePath = $_.FullName
            $Signature = Get-AuthenticodeSignature -LiteralPath $FilePath
            $HasValidEmbeddedSignature = $Signature.Status -eq 'Valid' -and
                $Signature.SignatureType -eq 'Authenticode' -and $Signature.TimeStamperCertificate
            $IsDeltaT = $_.Name -in 'DeltaT.App.exe', 'DeltaT.App.dll', 'DeltaT.Core.dll'
            if (-not $HasValidEmbeddedSignature -or
                ($IsDeltaT -and $Signature.SignerCertificate.Thumbprint -ne $SigningThumbprint)) {
                & $SignToolPath sign /sha1 $SigningThumbprint /fd SHA256 /tr $TimestampUrl /td SHA256 $FilePath
                if ($LASTEXITCODE -ne 0) { throw "Signing failed for $FilePath (exit $LASTEXITCODE)." }
            }
            & $SignToolPath verify /pa /tw /q $FilePath
            if ($LASTEXITCODE -ne 0) { throw "Signature verification failed for $FilePath (exit $LASTEXITCODE)." }
        }

    # Inno must invoke the signer itself to sign the uninstaller and temporary setup copies.
    $SignCommand = '$q{0}$q sign /sha1 {1} /fd SHA256 /tr $q{2}$q /td SHA256 $f' -f
        $SignToolPath, $SigningThumbprint, $TimestampUrl
    $IsccSigningArguments = @('/DSignRelease=1', "/SDeltaT=$SignCommand")
}

# --- 2. Locate ISCC (Inno Setup 6 compiler) ---
$IsccCandidates = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
)
$Iscc = $IsccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $Iscc) {
    throw "ISCC.exe not found. Install Inno Setup 6: winget install --id JRSoftware.InnoSetup"
}
Write-Host "Using ISCC: $Iscc" -ForegroundColor Cyan

# --- 3. Compile the installer ---
& $Iscc "/DAppVersion=$Version" "/DPublishDir=publish" @IsccSigningArguments $IssFile
if ($LASTEXITCODE -ne 0) { throw "ISCC failed (exit $LASTEXITCODE)" }

$Output = Join-Path $InstallerDir "out\DeltaT-Setup-$Version.exe"
if ($SigningThumbprint) {
    & $SignToolPath verify /pa /tw /q $Output
    if ($LASTEXITCODE -ne 0) { throw "Installer signature verification failed (exit $LASTEXITCODE)." }
    $Signature = Get-AuthenticodeSignature -LiteralPath $Output
    if ($Signature.Status -ne 'Valid' -or $Signature.SignerCertificate.Thumbprint -ne $SigningThumbprint) {
        throw 'The installer was not signed by the selected certificate.'
    }
}
Write-Host ""
Write-Host "Done -> $Output" -ForegroundColor Green
