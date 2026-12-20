# BetterPetitPlanet Release Publish Script
# Default: builds local preview into ./release (fast local iteration).
# With -PackageRelease: additionally builds ./release-dist with GitHub Release assets
#   (BetterPetitPlanet-Installer.exe, app.zip, ocr-models.zip, songs.zip, music-skins.zip, manifest.json).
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
$DistDir = Join-Path $ProjectRoot "release-dist"
$ProjectPath = Join-Path $ProjectRoot "BetterPetitPlanet\BetterPetitPlanet.csproj"
$UpdaterProjectPath = Join-Path $ProjectRoot "BetterPetitPlanet.Updater\BetterPetitPlanet.Updater.csproj"
$SongsSource = Join-Path $ProjectRoot "data\songs"
$SongsDest = Join-Path $ReleaseDir "data\songs"
$TargetExe = Join-Path $ReleaseDir "BetterPetitPlanet.exe"

# Read version from BetterPetitPlanet.csproj
[xml]$csprojXml = Get-Content -Path $ProjectPath -Raw
$AppVersion = ($csprojXml.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
if ([string]::IsNullOrWhiteSpace($AppVersion)) {
    $AppVersion = "0.2.0"
}
if ([string]::IsNullOrWhiteSpace($Tag)) {
    $Tag = "v$AppVersion"
}

Write-Host "==================================================" -ForegroundColor Cyan
Write-Host "Compiling and publishing BetterPetitPlanet v$AppVersion (Win-x64 Release)..." -ForegroundColor Cyan
Write-Host "==================================================" -ForegroundColor Cyan

# 0. If files in release are locked by a running instance, rename them to .old
if (Test-Path $ReleaseDir) {
    @("BetterPetitPlanet.exe", "BetterPetitPlanet.dll", "BetterPetitPlanet.MusicOverlay.Gpu.dll", "BetterPetitPlanet.GameCapture.dll", "BetterPetitPlanet.HotkeyCapture.dll", "BetterPetitPlanet.WindowsInput.dll", "BetterPetitPlanet.UpdateCore.dll", "BetterPetitPlanet.Updater.exe") | ForEach-Object {
        $filePath = Join-Path $ReleaseDir $PSItem
        if (Test-Path $filePath) {
            try {
                $stream = [System.IO.File]::Open($filePath, 'Open', 'Write')
                $stream.Close()
            } catch {
                $oldPath = "$filePath.old"
                Remove-Item $oldPath -Force -ErrorAction SilentlyContinue
                Move-Item $filePath $oldPath -Force -ErrorAction SilentlyContinue
                Write-Host "Renamed locked file for update: $PSItem -> $PSItem.old" -ForegroundColor Yellow
            }
        }
    }
}

# 1. Self-contained + ReadyToRun ahead-of-time machine code compilation for main app
dotnet publish $ProjectPath `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishReadyToRun=true `
    -o $ReleaseDir

if ($LASTEXITCODE -ne 0) {
    Write-Host "Main app publish failed with error code $LASTEXITCODE" -ForegroundColor Red
    exit $LASTEXITCODE
}

# 1.1 Publish lightweight single-file Updater/Installer
$UpdaterTempDir = Join-Path $ProjectRoot ".temp_assets\updater-publish"
if (Test-Path $UpdaterTempDir) {
    Remove-Item -Path $UpdaterTempDir -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host "Publishing single-file BetterPetitPlanet.Updater.exe..." -ForegroundColor Cyan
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
    Copy-Item -Path $PublishedUpdaterExe -Destination (Join-Path $ReleaseDir "BetterPetitPlanet.Updater.exe") -Force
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

# 3. Copy OCR models (recognition & detection)
$ModelDestDir = Join-Path $ReleaseDir "Assets\Models\Ocr"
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

# 3.1 Prune deprecated/unused YOLO models in release output (keep all local repo models untouched)
$ActiveYoloModels = @("fishing_v2.onnx", "tree_v2.onnx", "flower_v2.onnx")
$YoloDestDir = Join-Path $ReleaseDir "Assets\Models\Yolo"
if (Test-Path $YoloDestDir) {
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

    # Split core app patch (~5 MB) vs heavy runtime base (cached across minor updates)
    function Test-IsCoreAppPatchFile([string]$rel) {
        if ($rel -match '^BetterPetitPlanet(\..+)?\.(exe|dll|deps\.json|runtimeconfig\.json)$' -and
            $rel -notmatch '^BetterPetitPlanet\.Updater\.exe$') {
            return $true
        }
        if ($rel.StartsWith("Assets/", [System.StringComparison]::OrdinalIgnoreCase) -and
            -not $rel.StartsWith("Assets/Models/Ocr/", [System.StringComparison]::OrdinalIgnoreCase) -and
            -not $rel.StartsWith("Assets/MusicOverlay/Reference/", [System.StringComparison]::OrdinalIgnoreCase)) {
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
        "Assets/Models/Ocr/",
        "Assets/MusicOverlay/Reference/"
    )

    $RuntimeBaseZipPath = Join-Path $DistDir "runtime-base.zip"
    New-FilteredZipFromDirectory -SourceDir $ReleaseDir -ZipPath $RuntimeBaseZipPath -ExcludePrefixes $GlobalExcludes -Predicate { param($r) -not (Test-IsCoreAppPatchFile $r) }

    $AppPatchZipPath = Join-Path $DistDir "app-patch.zip"
    New-FilteredZipFromDirectory -SourceDir $ReleaseDir -ZipPath $AppPatchZipPath -ExcludePrefixes $GlobalExcludes -Predicate { param($r) Test-IsCoreAppPatchFile $r }

    $packages = [ordered]@{
        runtimeBase = Build-AssetEntry -FilePath $RuntimeBaseZipPath -TargetSubPath "" -AssetVersion "net8-rt-2"
        app         = Build-AssetEntry -FilePath $AppPatchZipPath -TargetSubPath "" -AssetVersion $AppVersion
    }

    # Package ocr-models.zip
    if ((Test-Path $ModelDestDir) -and (Get-ChildItem -Path $ModelDestDir -Filter "*.onnx" -ErrorAction SilentlyContinue).Count -gt 0) {
        $OcrZipPath = Join-Path $DistDir "ocr-models.zip"
        New-ZipFromDirectory -SourceDir $ModelDestDir -ZipPath $OcrZipPath
        $packages.ocrModels = Build-AssetEntry -FilePath $OcrZipPath -TargetSubPath "Assets/Models/Ocr" -AssetVersion "ppocr-v3"
    }

    # Package standalone yolo-models.zip (active models only, for developer setup / manual download;
    # active models are also included in app-patch.zip for smooth v0.3.0 -> v0.4.0 auto-upgrade)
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

    # Package all-in-one portable zip (ready to extract and run: app + runtime + OCR models + 3 songs + music skins)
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
        "Assets/MusicOverlay/Reference/"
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

# Clean updater temp dir
if (Test-Path $UpdaterTempDir) {
    Remove-Item -Path $UpdaterTempDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "==================================================" -ForegroundColor Green
Write-Host "Publish successful! Output directory: $ReleaseDir" -ForegroundColor Green
Write-Host "Direct executable: $TargetExe" -ForegroundColor Green
Write-Host "==================================================" -ForegroundColor Green
