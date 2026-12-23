# BetterPetitPlanet Release Publish Script
# Default: builds clean nested local release into ../release:
#   release/
#     app/                    (app binaries, .NET runtime, locales, Assets)
#     config/                 (user config.json, preserved across publishes)
#     data/                   (user songs, skins, logs, cookies, preserved across publishes)
#     BetterPetitPlanet.exe   (thin root launcher -> app\BetterPetitPlanet.exe)
#     Uninstall.exe           (single-file uninstaller & updater)
# With -PackageRelease: additionally builds ./release-dist with GitHub Release assets.
[CmdletBinding()]
param(
    [string]$CondaPrefix = $env:CONDA_PREFIX,
    [string]$CustomOcrModelDirectory = $null,
    [string]$OutputDir = "",
    [switch]$PackageRelease,
    [switch]$LocalManifest,
    [string]$Repo = "Sonder9999/better-petit-planet",
    [string]$Tag = "",
    [string]$ReleaseNotes = ""
)

$ErrorActionPreference = "Stop"

$ProjectRoot = $PSScriptRoot
$ReleaseDir = if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    Join-Path (Split-Path $ProjectRoot -Parent) "release"
} else {
    $OutputDir
}
$AppDir = Join-Path $ReleaseDir "app"
$DistDir = Join-Path $ProjectRoot "release-dist"
$ProjectPath = Join-Path $ProjectRoot "BetterPetitPlanet\BetterPetitPlanet.csproj"
$LauncherProjectPath = Join-Path $ProjectRoot "BetterPetitPlanet.Launcher\BetterPetitPlanet.Launcher.csproj"
$UpdaterProjectPath = Join-Path $ProjectRoot "BetterPetitPlanet.Updater\BetterPetitPlanet.Updater.csproj"
$SongsSource = Join-Path $ProjectRoot "data\songs"
$SongsDest = Join-Path $ReleaseDir "data\songs"
$TargetExe = Join-Path $ReleaseDir "BetterPetitPlanet.exe"

# Read version from BetterPetitPlanet.csproj
[xml]$csprojXml = Get-Content -Path $ProjectPath -Raw
$AppVersion = ($csprojXml.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
if ([string]::IsNullOrWhiteSpace($AppVersion)) {
    $AppVersion = "0.6.1"
}
if ([string]::IsNullOrWhiteSpace($Tag)) {
    $Tag = "v$AppVersion"
}

Write-Host "==================================================" -ForegroundColor Cyan
Write-Host "Compiling and publishing BetterPetitPlanet v$AppVersion (Win-x64 Release)..." -ForegroundColor Cyan
Write-Host "==================================================" -ForegroundColor Cyan

# 0. Clean legacy flat files/folders in ReleaseDir root (strictly preserving config/ and data/)
New-Item -ItemType Directory -Path $ReleaseDir -Force | Out-Null
New-Item -ItemType Directory -Path $AppDir -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $ReleaseDir "config") -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $ReleaseDir "data") -Force | Out-Null

$KeepRootDirs = @("app", "config", "data")
$KeepRootFiles = @("BetterPetitPlanet.exe", "Uninstall.exe")

Get-ChildItem -Path $ReleaseDir -Directory -ErrorAction SilentlyContinue | ForEach-Object {
    if ($KeepRootDirs -notcontains $_.Name) {
        Write-Host "Cleaning legacy root directory: $($_.Name)" -ForegroundColor DarkYellow
        Remove-Item -Path $_.FullName -Recurse -Force -ErrorAction SilentlyContinue
    }
}
Get-ChildItem -Path $ReleaseDir -File -ErrorAction SilentlyContinue | ForEach-Object {
    if ($KeepRootFiles -notcontains $_.Name) {
        Remove-Item -Path $_.FullName -Force -ErrorAction SilentlyContinue
    }
}

# Rename locked binaries to .old if currently running
foreach ($pair in @(
    @{ Dir = $ReleaseDir; Name = "BetterPetitPlanet.exe" },
    @{ Dir = $ReleaseDir; Name = "Uninstall.exe" },
    @{ Dir = $AppDir; Name = "BetterPetitPlanet.exe" },
    @{ Dir = $AppDir; Name = "BetterPetitPlanet.dll" },
    @{ Dir = $AppDir; Name = "BetterPetitPlanet.MusicOverlay.Gpu.dll" },
    @{ Dir = $AppDir; Name = "BetterPetitPlanet.GameCapture.dll" },
    @{ Dir = $AppDir; Name = "BetterPetitPlanet.HotkeyCapture.dll" },
    @{ Dir = $AppDir; Name = "BetterPetitPlanet.WindowsInput.dll" },
    @{ Dir = $AppDir; Name = "BetterPetitPlanet.UpdateCore.dll" }
)) {
    $filePath = Join-Path $pair.Dir $pair.Name
    if (Test-Path $filePath) {
        try {
            $stream = [System.IO.File]::Open($filePath, 'Open', 'Write')
            $stream.Close()
        } catch {
            $oldPath = "$filePath.old"
            Remove-Item $oldPath -Force -ErrorAction SilentlyContinue
            Move-Item $filePath $oldPath -Force -ErrorAction SilentlyContinue
            Write-Host "Renamed locked file for update: $($pair.Name) -> $($pair.Name).old" -ForegroundColor Yellow
        }
    }
}

# 1. Self-contained + ReadyToRun ahead-of-time machine code compilation for main app into release\app\
dotnet publish $ProjectPath `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishReadyToRun=true `
    -o $AppDir

if ($LASTEXITCODE -ne 0) {
    Write-Host "Main app publish failed with error code $LASTEXITCODE" -ForegroundColor Red
    exit $LASTEXITCODE
}

# 1.1 Publish thin trimmed single-file root launcher -> release\BetterPetitPlanet.exe
$LauncherTempDir = Join-Path $ProjectRoot ".temp_assets\launcher-publish"
if (Test-Path $LauncherTempDir) {
    Remove-Item -Path $LauncherTempDir -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host "Publishing thin root launcher BetterPetitPlanet.exe..." -ForegroundColor Cyan
dotnet publish $LauncherProjectPath `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:PublishTrimmed=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $LauncherTempDir

if ($LASTEXITCODE -ne 0) {
    Write-Host "Launcher publish failed with error code $LASTEXITCODE" -ForegroundColor Red
    exit $LASTEXITCODE
}

$PublishedLauncherExe = Join-Path $LauncherTempDir "BetterPetitPlanet.exe"
if (Test-Path $PublishedLauncherExe) {
    Copy-Item -Path $PublishedLauncherExe -Destination $TargetExe -Force
}

# 1.2 Publish single-file Updater/Uninstaller -> release\Uninstall.exe
$UpdaterTempDir = Join-Path $ProjectRoot ".temp_assets\updater-publish"
if (Test-Path $UpdaterTempDir) {
    Remove-Item -Path $UpdaterTempDir -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host "Publishing single-file Uninstall.exe (Updater/Uninstaller)..." -ForegroundColor Cyan
dotnet publish $UpdaterProjectPath `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:EnableCompressionInSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $UpdaterTempDir

if ($LASTEXITCODE -ne 0) {
    Write-Host "Updater publish failed with error code $LASTEXITCODE" -ForegroundColor Red
    exit $LASTEXITCODE
}

$PublishedUpdaterExe = Join-Path $UpdaterTempDir "BetterPetitPlanet.Updater.exe"
if (Test-Path $PublishedUpdaterExe) {
    Copy-Item -Path $PublishedUpdaterExe -Destination (Join-Path $ReleaseDir "Uninstall.exe") -Force
}

# 2. Copy selected songs (dao_xiang.json, one_last_kiss.json, and see_you_again.json for release)
$RecorderSongsDest = Join-Path $ReleaseDir "data\songs\recorder"
$GuitarSongsDest = Join-Path $ReleaseDir "data\songs\guitar"
$CommonSongsDest = Join-Path $ReleaseDir "data\songs\common"
if (Test-Path $SongsDest) {
    Remove-Item -Path $SongsDest -Recurse -Force -ErrorAction SilentlyContinue
}
New-Item -ItemType Directory -Path $RecorderSongsDest -Force | Out-Null
New-Item -ItemType Directory -Path $GuitarSongsDest -Force | Out-Null
New-Item -ItemType Directory -Path $CommonSongsDest -Force | Out-Null

$CommonSongsSource = Join-Path $SongsSource "common"
if (Test-Path $CommonSongsSource) {
    Copy-Item -Path (Join-Path $CommonSongsSource "*") -Destination $CommonSongsDest -Recurse -Force -ErrorAction SilentlyContinue
}

$ReleaseSongs = @("dao_xiang.json", "one_last_kiss.json", "see_you_again.json")
foreach ($songFile in $ReleaseSongs) {
    $srcRecorderSongPath = Join-Path $SongsSource "recorder\$songFile"
    if (Test-Path $srcRecorderSongPath) {
        Write-Host "Copying release recorder song: $songFile" -ForegroundColor Yellow
        Copy-Item -Path $srcRecorderSongPath -Destination (Join-Path $RecorderSongsDest $songFile) -Force
    } else {
        Write-Host "Warning: Release recorder song not found at $srcRecorderSongPath" -ForegroundColor DarkYellow
    }

    $srcGuitarSongPath = Join-Path $SongsSource "guitar\$songFile"
    if (Test-Path $srcGuitarSongPath) {
        Write-Host "Copying release guitar song: $songFile" -ForegroundColor Yellow
        Copy-Item -Path $srcGuitarSongPath -Destination (Join-Path $GuitarSongsDest $songFile) -Force
    } else {
        Write-Host "Warning: Release guitar song not found at $srcGuitarSongPath" -ForegroundColor DarkYellow
    }
}

# 2.1 Copy music skins (release includes only default Nahida skin + shared UI/hold assets)
$SkinsSource = Join-Path $ProjectRoot "data\music-skins"
$SkinsDest = Join-Path $ReleaseDir "data\music-skins"
if (Test-Path $SkinsSource) {
    Write-Host "Copying release default music skin (nahida + shared UI/hold) from $SkinsSource to $SkinsDest..." -ForegroundColor Yellow
    if (Test-Path $SkinsDest) {
        Remove-Item -Path $SkinsDest -Recurse -Force -ErrorAction SilentlyContinue
    }
    $skinsSourceRoot = (Resolve-Path $SkinsSource).Path.TrimEnd('\', '/')
    $copiedSkinCount = 0
    Get-ChildItem -Path $SkinsSource -Recurse -File | ForEach-Object {
        $rel = $_.FullName.Substring($skinsSourceRoot.Length + 1).Replace('\', '/')
        $includeSkinFile = (
            ($rel -match '(?i)nahida') -or
            ($rel -match '^assets/ui/') -or
            ($rel -match '^assets/hold/[^/]+$')
        )
        if ($includeSkinFile) {
            $destFile = Join-Path $SkinsDest $rel.Replace('/', '\')
            $destParent = Split-Path -Path $destFile -Parent
            if (-not (Test-Path $destParent)) {
                New-Item -ItemType Directory -Path $destParent -Force | Out-Null
            }
            Copy-Item -Path $_.FullName -Destination $destFile -Force
            $copiedSkinCount++
        }
    }
    Write-Host "Copied $copiedSkinCount default music skin files." -ForegroundColor Yellow
} else {
    Write-Host "Warning: Music skins directory not found at $SkinsSource" -ForegroundColor DarkYellow
}

# 2.2 Copy offline backpack icon recognition dataset + item catalog into release\data\backpack_assets
$BackpackAssetsSource = Join-Path $ProjectRoot "data\backpack_assets"
$BackpackAssetsDest = Join-Path $ReleaseDir "data\backpack_assets"
$BackpackDatasetSrc = Join-Path $BackpackAssetsSource "recognition_dataset"
$BackpackItemsSrc = Join-Path $BackpackAssetsSource "items_full.json"
if ((Test-Path $BackpackDatasetSrc) -or (Test-Path $BackpackItemsSrc)) {
    New-Item -ItemType Directory -Path $BackpackAssetsDest -Force | Out-Null
    if (Test-Path $BackpackItemsSrc) {
        Write-Host "Copying backpack item catalog: items_full.json" -ForegroundColor Yellow
        Copy-Item -Path $BackpackItemsSrc -Destination (Join-Path $BackpackAssetsDest "items_full.json") -Force
    }
    if (Test-Path $BackpackDatasetSrc) {
        $BackpackDatasetDest = Join-Path $BackpackAssetsDest "recognition_dataset"
        if (-not (Test-Path (Join-Path $BackpackDatasetDest "dataset_index.json"))) {
            Write-Host "Copying offline backpack icon recognition dataset to $BackpackDatasetDest..." -ForegroundColor Yellow
            Copy-Item -Path $BackpackDatasetSrc -Destination $BackpackAssetsDest -Recurse -Force
        } else {
            Write-Host "Offline backpack icon recognition dataset already present in release (skipping recopy)." -ForegroundColor DarkGray
        }
    }
}

# 3. Copy OCR models (recognition & detection) into release\app\Assets\Models\Ocr
$ModelDestDir = Join-Path $AppDir "Assets\Models\Ocr"
New-Item -ItemType Directory -Path $ModelDestDir -Force | Out-Null

$ocrSearchDirs = @(
    (Join-Path $ProjectRoot "BetterPetitPlanet\Assets\Models\Ocr")
)
if ($CustomOcrModelDirectory -and (Test-Path $CustomOcrModelDirectory)) {
    $ocrSearchDirs += $CustomOcrModelDirectory
}
if ($CondaPrefix -and (Test-Path $CondaPrefix)) {
    $ocrSearchDirs += (Join-Path $CondaPrefix "Lib\site-packages\rapidocr_onnxruntime\models")
}
if ($env:USERPROFILE) {
    foreach ($cSub in @("miniconda3", "anaconda3", "miniforge3")) {
        $candidateConda = Join-Path $env:USERPROFILE "$cSub\Lib\site-packages\rapidocr_onnxruntime\models"
        if (Test-Path $candidateConda) {
            $ocrSearchDirs += $candidateConda
        }
    }
}

foreach ($modelName in @("ch_PP-OCRv3_rec_infer.onnx", "ch_PP-OCRv3_det_infer.onnx")) {
    $foundPath = $null
    foreach ($searchDir in $ocrSearchDirs) {
        $candidatePath = Join-Path $searchDir $modelName
        if (Test-Path $candidatePath) {
            $foundPath = $candidatePath
            break
        }
    }
    if ($foundPath) {
        Write-Host "Copying OCR model: $modelName from $foundPath" -ForegroundColor Yellow
        Copy-Item -Path $foundPath -Destination (Join-Path $ModelDestDir $modelName) -Force
    } else {
        Write-Host "Warning: OCR model $modelName not found in search paths; skipping." -ForegroundColor DarkYellow
    }
}

# 3.1 Prune deprecated/unused YOLO models in release\app\Assets\Models\Yolo
$YoloDestDir = Join-Path $AppDir "Assets\Models\Yolo"
if (Test-Path $YoloDestDir) {
    $LatestFishingModel = Get-ChildItem -Path $YoloDestDir -Filter "fishing*.onnx" -File |
        Sort-Object {
            if ($_.BaseName -match '_v(\d+)$') { [int]$Matches[1] } else { -1 }
        } -Descending |
        Select-Object -First 1
    $ActiveYoloModels = @("tree_v2.onnx")
    if ($LatestFishingModel) {
        $ActiveYoloModels += $LatestFishingModel.Name
        Write-Host "Selected latest fishing YOLO model for release: $($LatestFishingModel.Name)" -ForegroundColor Green
    }
    Get-ChildItem -Path $YoloDestDir -Filter "*.onnx" -File | ForEach-Object {
        if ($ActiveYoloModels -notcontains $_.Name) {
            Write-Host "Excluding deprecated/unused YOLO model from release output: $($_.Name)" -ForegroundColor DarkYellow
            Remove-Item -Path $_.FullName -Force
        }
    }
}

# 4. Optional: package GitHub Release assets + manifest.json into ./release-dist
if ($PackageRelease) {
    Write-Host ""
    Write-Host "==================================================" -ForegroundColor Cyan
    Write-Host "Packaging GitHub Release assets into $DistDir ..." -ForegroundColor Cyan
    Write-Host "==================================================" -ForegroundColor Cyan

    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem

    if (Test-Path $DistDir) {
        Remove-Item -Path $DistDir -Recurse -Force
    }
    New-Item -ItemType Directory -Path $DistDir -Force | Out-Null

    function New-ZipFromDirectory {
        param(
            [string]$SourceDir,
            [string]$ZipPath,
            [string[]]$ExcludePrefixes = @()
        )
        if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
        $zip = [System.IO.Compression.ZipFile]::Open($ZipPath, [System.IO.Compression.ZipArchiveMode]::Create)
        try {
            $baseLen = $SourceDir.TrimEnd('\', '/').Length + 1
            Get-ChildItem -Path $SourceDir -Recurse -File | ForEach-Object {
                $rel = $_.FullName.Substring($baseLen).Replace('\', '/')
                foreach ($prefix in $ExcludePrefixes) {
                    if ($rel.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)) {
                        return
                    }
                }
                [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                    $zip, $_.FullName, $rel, [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
            }
        } finally {
            $zip.Dispose()
        }
    }

    function Build-AssetEntry {
        param(
            [string]$FilePath,
            [string]$TargetSubPath,
            [string]$AssetVersion
        )
        $fileInfo = Get-Item $FilePath
        $sha = (Get-FileHash -Path $FilePath -Algorithm SHA256).Hash.ToLowerInvariant()
        $url = if ($LocalManifest) {
            $fileInfo.Name
        } else {
            "https://github.com/$Repo/releases/download/$Tag/$($fileInfo.Name)"
        }
        return [ordered]@{
            fileName      = $fileInfo.Name
            url           = $url
            sha256        = $sha
            sizeBytes     = $fileInfo.Length
            version       = $AssetVersion
            targetSubPath = $TargetSubPath
        }
    }

    # Copy standalone Installer exe
    $InstallerDistExe = Join-Path $DistDir "BetterPetitPlanet-Installer.exe"
    Copy-Item -Path $PublishedUpdaterExe -Destination $InstallerDistExe -Force

    # Split core app patch vs heavy runtime base (cached across minor updates)
    function Test-IsCoreAppPatchFile([string]$rel) {
        if ($rel -ieq "BetterPetitPlanet.exe") {
            return $true
        }
        if ($rel -match '^app/BetterPetitPlanet(\..+)?\.(exe|dll|deps\.json|runtimeconfig\.json)$') {
            return $true
        }
        if ($rel.StartsWith("app/Assets/", [System.StringComparison]::OrdinalIgnoreCase) -and
            -not $rel.StartsWith("app/Assets/Models/Ocr/", [System.StringComparison]::OrdinalIgnoreCase) -and
            -not $rel.StartsWith("app/Assets/MusicOverlay/Reference/", [System.StringComparison]::OrdinalIgnoreCase)) {
            return $true
        }
        return $false
    }

    function New-FilteredZipFromDirectory {
        param(
            [string]$SourceDir,
            [string]$ZipPath,
            [string[]]$ExcludePrefixes,
            [scriptblock]$Predicate
        )
        if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
        $zip = [System.IO.Compression.ZipFile]::Open($ZipPath, [System.IO.Compression.ZipArchiveMode]::Create)
        try {
            $baseLen = $SourceDir.TrimEnd('\', '/').Length + 1
            Get-ChildItem -Path $SourceDir -Recurse -File | ForEach-Object {
                $rel = $_.FullName.Substring($baseLen).Replace('\', '/')
                foreach ($prefix in $ExcludePrefixes) {
                    if ($rel.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)) {
                        return
                    }
                }
                if (& $Predicate $rel) {
                    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                        $zip, $_.FullName, $rel, [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
                }
            }
        } finally {
            $zip.Dispose()
        }
    }

    $GlobalExcludes = @(
        "config/",
        "data/logs/",
        "data/diagnostics/",
        "data/cache/",
        "data/map_scanner/",
        "data/blueprint_guide/",
        "data/snapshots/",
        "data/validation/",
        "data/backpack_icons/",
        "data/backpack_assets/",
        "data/backpack_scanner/",
        "data/fishing_samples/",
        "data/navigation/",
        "data/state/",
        "data/songs/",
        "data/music-skins/",
        "data/mihoyo_cookies.json",
        "data/act.mihoyo.com_cookies.json",
        "data/market_best_cache.json",
        "data/wiki_display_settings.json",
        "data/wiki_unlocks.json",
        "app/Assets/Models/Ocr/",
        "app/Assets/MusicOverlay/Reference/"
    )

    $RuntimeBaseZipPath = Join-Path $DistDir "runtime-base.zip"
    New-FilteredZipFromDirectory -SourceDir $ReleaseDir -ZipPath $RuntimeBaseZipPath -ExcludePrefixes $GlobalExcludes -Predicate {
        param($r)
        (-not (Test-IsCoreAppPatchFile $r)) -and ($r -ine "Uninstall.exe")
    }

    $AppPatchZipPath = Join-Path $DistDir "app-patch.zip"
    New-FilteredZipFromDirectory -SourceDir $ReleaseDir -ZipPath $AppPatchZipPath -ExcludePrefixes $GlobalExcludes -Predicate {
        param($r)
        Test-IsCoreAppPatchFile $r
    }

    $packages = [ordered]@{
        runtimeBase = Build-AssetEntry -FilePath $RuntimeBaseZipPath -TargetSubPath "" -AssetVersion "net8-rt-3"
        app         = Build-AssetEntry -FilePath $AppPatchZipPath -TargetSubPath "" -AssetVersion $AppVersion
    }

    # Package ocr-models.zip -> app/Assets/Models/Ocr
    if ((Test-Path $ModelDestDir) -and (Get-ChildItem -Path $ModelDestDir -Filter "*.onnx" -ErrorAction SilentlyContinue).Count -gt 0) {
        $OcrZipPath = Join-Path $DistDir "ocr-models.zip"
        New-ZipFromDirectory -SourceDir $ModelDestDir -ZipPath $OcrZipPath
        $packages.ocrModels = Build-AssetEntry -FilePath $OcrZipPath -TargetSubPath "app/Assets/Models/Ocr" -AssetVersion "ppocr-v3"
    }

    # Package standalone yolo-models.zip
    if ((Test-Path $YoloDestDir) -and (Get-ChildItem -Path $YoloDestDir -Filter "*.onnx" -ErrorAction SilentlyContinue).Count -gt 0) {
        $YoloZipPath = Join-Path $DistDir "yolo-models.zip"
        New-ZipFromDirectory -SourceDir $YoloDestDir -ZipPath $YoloZipPath
    }

    # Package songs.zip
    if (Test-Path $SongsDest) {
        $SongsZipPath = Join-Path $DistDir "songs.zip"
        New-ZipFromDirectory -SourceDir $SongsDest -ZipPath $SongsZipPath
        $packages.songs = Build-AssetEntry -FilePath $SongsZipPath -TargetSubPath "data/songs" -AssetVersion $AppVersion
    }

    # Package music-skins.zip
    if (Test-Path $SkinsDest) {
        $SkinsZipPath = Join-Path $DistDir "music-skins.zip"
        New-ZipFromDirectory -SourceDir $SkinsDest -ZipPath $SkinsZipPath
        $packages.musicSkins = Build-AssetEntry -FilePath $SkinsZipPath -TargetSubPath "data/music-skins" -AssetVersion $AppVersion
    }

    # Package backpack-assets.zip -> data/backpack_assets
    if ((Test-Path $BackpackAssetsDest) -and (Test-Path (Join-Path $BackpackAssetsDest "recognition_dataset\dataset_index.json"))) {
        $BackpackZipPath = Join-Path $DistDir "backpack-assets.zip"
        New-ZipFromDirectory -SourceDir $BackpackAssetsDest -ZipPath $BackpackZipPath
        $packages.backpackAssets = Build-AssetEntry -FilePath $BackpackZipPath -TargetSubPath "data/backpack_assets" -AssetVersion "backpack-v1"
    }

    # Package all-in-one portable zip
    $PortableExcludes = @(
        "config/",
        "data/logs/",
        "data/diagnostics/",
        "data/cache/",
        "data/map_scanner/",
        "data/blueprint_guide/",
        "data/snapshots/",
        "data/validation/",
        "data/backpack_icons/",
        "data/backpack_scanner/",
        "data/fishing_samples/",
        "data/navigation/",
        "data/state/",
        "data/mihoyo_cookies.json",
        "data/act.mihoyo.com_cookies.json",
        "data/market_best_cache.json",
        "data/wiki_display_settings.json",
        "data/wiki_unlocks.json",
        "app/Assets/MusicOverlay/Reference/"
    )
    $PortableZipPath = Join-Path $DistDir "BetterPetitPlanet-$Tag-win-x64.zip"
    New-FilteredZipFromDirectory -SourceDir $ReleaseDir -ZipPath $PortableZipPath -ExcludePrefixes $PortableExcludes -Predicate {
        param($r)
        -not ($r.EndsWith(".pdb", [System.StringComparison]::OrdinalIgnoreCase) -or $r.EndsWith(".old", [System.StringComparison]::OrdinalIgnoreCase))
    }

    # Copy standalone OCR models and setup_dev_assets.ps1 for developer convenience
    foreach ($modelName in @("ch_PP-OCRv3_rec_infer.onnx", "ch_PP-OCRv3_det_infer.onnx")) {
        $modelFile = Join-Path $ModelDestDir $modelName
        if (Test-Path $modelFile) {
            Copy-Item -Path $modelFile -Destination (Join-Path $DistDir $modelName) -Force
        }
    }
    $DevSetupScript = Join-Path $ProjectRoot "setup_dev_assets.ps1"
    if (Test-Path $DevSetupScript) {
        Copy-Item -Path $DevSetupScript -Destination (Join-Path $DistDir "setup_dev_assets.ps1") -Force
    }

    $manifest = [ordered]@{
        schemaVersion = 1
        version       = $AppVersion
        tag           = $Tag
        publishedAt   = (Get-Date).ToString("o")
        releaseNotes  = if ([string]::IsNullOrWhiteSpace($ReleaseNotes)) { "BetterPetitPlanet $Tag Release" } else { $ReleaseNotes }
        mirrors       = @("https://ghfast.top/", "https://gh-proxy.com/")
        packages      = $packages
    }

    $ManifestPath = Join-Path $DistDir "manifest.json"
    $manifestJson = $manifest | ConvertTo-Json -Depth 6
    [System.IO.File]::WriteAllText($ManifestPath, $manifestJson, [System.Text.UTF8Encoding]::new($false))

    Write-Host "Release distribution assets generated in: $DistDir" -ForegroundColor Green
    Get-ChildItem -Path $DistDir | ForEach-Object {
        $mb = [math]::Round($_.Length / 1MB, 2)
        Write-Host "  - $($_.Name) ($mb MB)" -ForegroundColor White
    }
}

# Clean temp publish dirs
foreach ($tmp in @($LauncherTempDir, $UpdaterTempDir)) {
    if (Test-Path $tmp) {
        Remove-Item -Path $tmp -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host "==================================================" -ForegroundColor Green
Write-Host "Publish successful! Output directory: $ReleaseDir" -ForegroundColor Green
Write-Host "Root layout:" -ForegroundColor Green
Get-ChildItem -Path $ReleaseDir | ForEach-Object {
    $kind = if ($_.PSIsContainer) { "[DIR] " } else { "[FILE]" }
    Write-Host "  $kind $($_.Name)" -ForegroundColor White
}
Write-Host "Direct executable: $TargetExe" -ForegroundColor Green
Write-Host "==================================================" -ForegroundColor Green
