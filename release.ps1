#Requires -Version 5.1
<#
.SYNOPSIS
    Builds and publishes one OpenPixel update to everyone who is running it.

.DESCRIPTION
    Single-command release:
      1. Bumps version.txt (the one number used by the Windows app, its assembly
         metadata, the tray/Settings labels and the Android APK).
      2. Builds Release and publishes the self-contained Windows bundle.
      3. Zips it to releases\OpenPixel-v<version>-win-x64.zip for the updater.
      4. Builds releases\OpenPixel-Setup-v<version>.exe with Inno Setup.
      5. Commits the version bump, tags v<version>, pushes, and creates a normal
         GitHub Release on the repo the in-app updater polls. The release gets
         the Windows setup, the automatic-update ZIP, and the APK when requested.
      6. Running Windows clients pick it up within 10 minutes (or 6 s after the
         next launch), show "Installing update", swap the files, restart
         themselves, then show "Update installed".

    Prerequisites (one time):
      winget install --id GitHub.cli
      gh auth login
      Install Inno Setup 6 (used to compile the single-file Windows setup).
      Set GH_TOKEN or sign in with gh so release publishing can run.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\release.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\release.ps1 -Version 0.5.139 -Notes "Fixes notifications"

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\release.ps1 -IncludeAndroid

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\release.ps1 -DryRun
#>
[CmdletBinding()]
param(
    [string]$Version = "",
    [string]$Notes = "",
    [string]$ReleaseRepo = "JustNightt/OpenPixel",
    [switch]$IncludeAndroid,
    [switch]$DryRun,
    [switch]$SkipGitPush
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $Root

function Step([string]$text) { Write-Host "`n==> $text" -ForegroundColor Cyan }
function Fail([string]$text) { Write-Host "`nERROR: $text" -ForegroundColor Red; exit 1 }

$VersionFile = Join-Path $Root "version.txt"
if (-not (Test-Path $VersionFile)) { Fail "version.txt not found." }
$CurrentVersion = (Get-Content $VersionFile -Raw).Trim()

if ($Version) {
    if ($Version -notmatch '^\d+\.\d+\.\d+$') { Fail "Version must be x.y.z (got '$Version')." }
}
elseif ($DryRun) {
    $Version = $CurrentVersion
}
else {
    $parts = $CurrentVersion.Split('.')
    if ($parts.Count -lt 3) { Fail "version.txt must be x.y.z (got '$CurrentVersion')." }
    $Version = "$($parts[0]).$($parts[1]).$([int]$parts[2] + 1)"
}

if (-not $DryRun -and $Version -eq $CurrentVersion) {
    Fail "Version $Version is already the current version. Omit -Version to bump the patch number."
}
if ($DryRun -and $Version -ne $CurrentVersion) {
    Fail "DryRun uses version.txt as-is; set version.txt first or omit -Version."
}

$vp = $Version.Split('.')
$VersionCode = [int]$vp[0] * 10000 + [int]$vp[1] * 100 + [int]$vp[2]

if ($DryRun) {
    $BundleDir = Join-Path $env:TEMP "openpixel-release-dryrun\OpenPixel-v$Version-win-x64"
    $ZipPath = Join-Path $env:TEMP "openpixel-release-dryrun\OpenPixel-v$Version-win-x64.zip"
    $SetupPath = Join-Path $env:TEMP "openpixel-release-dryrun\OpenPixel-Setup-v$Version.exe"
    Write-Host "DRY RUN: no version bump, no git changes, no GitHub release." -ForegroundColor Yellow
}
else {
    $BundleDir = Join-Path $Root "publish\OpenPixel-v$Version-win-x64"
    $ZipPath = Join-Path $Root "releases\OpenPixel-v$Version-win-x64.zip"
    $SetupPath = Join-Path $Root "releases\OpenPixel-Setup-v$Version.exe"

    Step "Bumping version.txt and AndroidManifest.xml to $Version"
    [System.IO.File]::WriteAllText($VersionFile, "$Version`n", (New-Object System.Text.UTF8Encoding($false)))

    $ManifestPath = Join-Path $Root "App\app\src\main\AndroidManifest.xml"
    if (Test-Path $ManifestPath) {
        $manifest = Get-Content $ManifestPath -Raw
        $manifest = [regex]::Replace($manifest, 'android:versionCode="\d+"', "android:versionCode=`"$VersionCode`"")
        $manifest = [regex]::Replace($manifest, 'android:versionName="[^"]+"', "android:versionName=`"$Version`"")
        [System.IO.File]::WriteAllText($ManifestPath, $manifest, (New-Object System.Text.UTF8Encoding($false)))
    }
}

Step "Building Release"
& dotnet build (Join-Path $Root "OpenPixel.csproj") -c Release
if ($LASTEXITCODE -ne 0) { Fail "dotnet build failed." }

$BuiltDll = Join-Path $Root "OpenPixel.dll"
if (-not (Test-Path $BuiltDll)) { Fail "OpenPixel.dll was not produced in the repo root." }
$builtVersion = [System.Reflection.AssemblyName]::GetAssemblyName($BuiltDll).Version
if ($null -eq $builtVersion -or -not $builtVersion.ToString().StartsWith("$Version.")) {
    Fail "Built assembly version is '$builtVersion', expected $Version. Check version.txt / the generated AppVersion."
}

Step "Publishing self-contained Windows bundle"
if (Test-Path $BundleDir) { Remove-Item $BundleDir -Recurse -Force }
& dotnet publish (Join-Path $Root "OpenPixel.csproj") -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:PublishReadyToRun=true -o $BundleDir
if ($LASTEXITCODE -ne 0) { Fail "dotnet publish failed." }
if (-not (Test-Path (Join-Path $BundleDir "OpenPixel.exe"))) { Fail "Published bundle has no OpenPixel.exe." }
if (-not (Test-Path (Join-Path $BundleDir "OpenPixel.dll"))) { Fail "Published bundle has no OpenPixel.dll." }

Step "Zipping Windows bundle"
New-Item -ItemType Directory -Force -Path (Split-Path $ZipPath) | Out-Null
if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $BundleDir, $ZipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
$zipMb = [math]::Round((Get-Item $ZipPath).Length / 1MB, 1)
if ($zipMb -lt 20) { Fail "Zip looks too small ($zipMb MB); publish did not include the runtime." }
Write-Host "Bundle: $ZipPath ($zipMb MB)"

if (-not $DryRun) {
    Step "Building single-file Windows installer"
    $IsccCandidates = @(
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
        (Join-Path ${env:ProgramFiles} "Inno Setup 6\ISCC.exe"),
        (Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe")
    )
    $Iscc = $IsccCandidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
    if (-not $Iscc) {
        Fail "Inno Setup 6 was not found. Install it and make sure ISCC.exe is available, then rerun."
    }
    $IssPath = Join-Path $Root "installer\OpenPixel.iss"
    if (-not (Test-Path $IssPath)) { Fail "Installer script not found: $IssPath" }
    Write-Host "Compiling $IssPath with $Iscc"
    & $Iscc "/DMyAppVersion=$Version" "/DPublishDir=$BundleDir" $IssPath
    if ($LASTEXITCODE -ne 0) { Fail "Inno Setup compile failed." }
    if (-not (Test-Path $SetupPath)) { Fail "Installer was not produced: $SetupPath" }
    $setupMb = [math]::Round((Get-Item $SetupPath).Length / 1MB, 1)
    if ($setupMb -lt 20) { Fail "Installer looks too small ($setupMb MB); payload may be missing." }
    Write-Host "Installer: $SetupPath ($setupMb MB)"
}
else {
    Write-Host "Would build installer: $SetupPath"
}

$Assets = @($ZipPath)
if (-not $DryRun) { $Assets += $SetupPath }
if ($IncludeAndroid) {
    Step "Building Android APK"
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $Root "App\build_apk.ps1")
    if ($LASTEXITCODE -ne 0) { Fail "Android build failed." }
    $apk = Join-Path $Root "App\main.apk"
    if (-not (Test-Path $apk)) { Fail "App\main.apk was not produced." }
    $Assets += $apk
}

if ($DryRun) {
    Step "Dry run complete"
    Write-Host "Version: $Version"
    Write-Host "Assets: $($Assets -join ', ')"
    Write-Host "Installer would be: $SetupPath"
    Write-Host "Would publish to $ReleaseRepo as v$Version."
    exit 0
}

if (-not (Get-Command gh -ErrorAction SilentlyContinue)) {
    Fail "GitHub CLI (gh) is not installed. Run: winget install --id GitHub.cli   then: gh auth login"
}
& gh auth status *> $null
if ($LASTEXITCODE -ne 0) { Fail "gh is not signed in. Run: gh auth login" }

$Tag = "v$Version"
& gh release view $Tag --repo $ReleaseRepo *> $null
if ($LASTEXITCODE -eq 0) { Fail "Release $Tag already exists on $ReleaseRepo." }

$existingTag = & git tag --list $Tag
if ($existingTag) { Fail "Tag $Tag already exists locally. Bump to a new version." }

Step "Committing and tagging $Tag"
& git add -- version.txt App/app/src/main/AndroidManifest.xml
& git commit -m "Release $Tag" | Out-Null
if ($LASTEXITCODE -ne 0) { Fail "git commit failed (nothing staged or a hook rejected it)." }
& git tag $Tag
if ($LASTEXITCODE -ne 0) { Fail "Could not create tag $Tag." }

if (-not $SkipGitPush) {
    Step "Pushing commit and tag"
    & git push origin HEAD
    if ($LASTEXITCODE -ne 0) {
        Fail "git push failed. The commit and tag are local; fix credentials, push, then run: gh release create $Tag --repo $ReleaseRepo"
    }
    & git push origin $Tag
    if ($LASTEXITCODE -ne 0) { Fail "git push of tag $Tag failed." }
}

Step "Publishing GitHub release to $ReleaseRepo"
$releaseArgs = @("release", "create", $Tag) + $Assets + @("--repo", $ReleaseRepo, "--title", "OpenPixel $Tag", "--latest")
if ($Notes) {
    $releaseArgs += @("--notes", $Notes)
}
else {
    $releaseArgs += @("--notes", "OpenPixel $Tag. The single-file Windows setup and automatic-update ZIP are attached; running clients update automatically within 10 minutes.")
}
& gh @releaseArgs
if ($LASTEXITCODE -ne 0) { Fail "gh release create failed. The git tag is already pushed; create the release manually or bump the version." }

Step "Done"
Write-Host "Published $Tag to $ReleaseRepo" -ForegroundColor Green
Write-Host "Windows setup and automatic-update ZIP are attached."
Write-Host "Running Windows clients update within 10 minutes (or 6 seconds after next launch)."
if (-not $IncludeAndroid) {
    Write-Host "Android was not rebuilt; no APK was attached to this release." -ForegroundColor Yellow
}
