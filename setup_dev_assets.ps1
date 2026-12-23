# ==============================================================================
# BetterPetitPlanet 开发者资源自动下载与部署脚本 (setup_dev_assets.ps1)
#
# 功能说明：
# 1. 独立下载 OCR 模型 (ch_PP-OCRv3_rec_infer.onnx / ch_PP-OCRv3_det_infer.onnx)
#    并部署至 BetterPetitPlanet/Assets/Models/Ocr/ (约 13 MB，无需下载完整客户端发布包)
# 2. 独立下载精选乐曲包 (songs.zip) 并部署至 data/songs/recorder/ (约 17 KB)
# 3. 下载真实截图测试集 (item-name-samples.zip)，解压样本原图至指定测试目录
#    (默认 ../../pick_images)，并同步标注文件至 Test/BetterPetitPlanet.Test/Fixtures/
# ==============================================================================

[CmdletBinding()]
param(
    [string]$AssetsRepo = "Sonder9999/better-petit-planet-assets",
    [string]$LegacySamplesRepo = "Sonder9999/better-petit-planet",
    [string]$LegacySamplesTag = "v0.4.0",
    [string]$SampleDir = "../../pick_images",
    [string]$Mirror = "",
    [switch]$UseMirror,
    [switch]$Force,
    [switch]$SkipModels,
    [switch]$SkipYolo,
    [switch]$SkipSongs,
    [switch]$SkipSamples
)

$ErrorActionPreference = "Stop"
$ProjectRoot = $PSScriptRoot

# 1. 确定镜像代理
$EffectiveMirror = ""
if ($UseMirror -and [string]::IsNullOrWhiteSpace($Mirror)) {
    $EffectiveMirror = "https://ghfast.top/"
} elseif (-not [string]::IsNullOrWhiteSpace($Mirror)) {
    $EffectiveMirror = $Mirror.TrimEnd('/') + '/'
}

$ModelsReleaseUrl = "${EffectiveMirror}https://github.com/$AssetsRepo/releases/download/models"
$SongsReleaseUrl  = "${EffectiveMirror}https://github.com/$AssetsRepo/releases/download/songs"
$LegacySamplesUrl = "${EffectiveMirror}https://github.com/$LegacySamplesRepo/releases/download/$LegacySamplesTag"

Write-Host "==================================================" -ForegroundColor Cyan
Write-Host "  BetterPetitPlanet 开发者资源部署工具" -ForegroundColor Cyan
Write-Host "==================================================" -ForegroundColor Cyan
Write-Host "资产仓库: $AssetsRepo (models / songs)"
if (-not [string]::IsNullOrWhiteSpace($EffectiveMirror)) {
    Write-Host "加速镜像: $EffectiveMirror" -ForegroundColor Yellow
}
Write-Host "样本目录: $SampleDir"
Write-Host ""

# 临时下载工作目录
$TempDownloadDir = Join-Path $ProjectRoot ".temp_assets"
if (-not (Test-Path $TempDownloadDir)) {
    New-Item -ItemType Directory -Path $TempDownloadDir -Force | Out-Null
}

function Invoke-FastDownload {
    param(
        [string]$Url,
        [string]$DestPath,
        [string]$Label
    )

    Write-Host "正在下载 $Label ..." -ForegroundColor Cyan
    Write-Host "URL: $Url" -ForegroundColor DarkGray

    $curl = Get-Command "curl.exe" -ErrorAction SilentlyContinue
    $success = $false

    if ($curl) {
        & curl.exe -fL --progress-bar -o $DestPath $Url
        if ($LASTEXITCODE -eq 0 -and (Test-Path $DestPath) -and (Get-Item $DestPath).Length -gt 0) {
            $success = $true
        }
    }

    if (-not $success) {
        Write-Host "尝试使用 PowerShell WebClient 下载..." -ForegroundColor Yellow
        $oldProgress = $ProgressPreference
        $ProgressPreference = 'SilentlyContinue'
        try {
            Invoke-WebRequest -Uri $Url -OutFile $DestPath -UseBasicParsing
            if ((Test-Path $DestPath) -and (Get-Item $DestPath).Length -gt 0) {
                $success = $true
            }
        } catch {
            Write-Host "下载失败: $_" -ForegroundColor Red
        } finally {
            $ProgressPreference = $oldProgress
        }
    }

    if (-not $success) {
        throw "无法从 $Url 下载 $Label。如果网络受限，请尝试添加参数 -UseMirror 或 -Mirror [镜像URL]。"
    }

    $sizeMb = [math]::Round(((Get-Item $DestPath).Length / 1MB), 2)
    Write-Host "下载完成: $Label ($sizeMb MB)" -ForegroundColor Green
}

function Extract-ZipAll {
    param(
        [string]$ZipPath,
        [string]$DestinationDir
    )
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem

    if (-not (Test-Path $DestinationDir)) {
        New-Item -ItemType Directory -Path $DestinationDir -Force | Out-Null
    }

    $archive = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        foreach ($entry in $archive.Entries) {
            if ($entry.FullName.EndsWith('/') -or $entry.FullName.EndsWith('\')) {
                continue
            }
            $targetFile = Join-Path $DestinationDir $entry.FullName
            $parent = [System.IO.Path]::GetDirectoryName($targetFile)
            if (-not (Test-Path $parent)) {
                New-Item -ItemType Directory -Path $parent -Force | Out-Null
            }
            [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $targetFile, $true)
        }
    } finally {
        $archive.Dispose()
    }
}

# ==============================================================================
# 第一部分：部署独立 OCR 模型 (不依赖客户端主发布包)
# ==============================================================================
$ModelsTargetDir = Join-Path $ProjectRoot "BetterPetitPlanet\Assets\Models\Ocr"
$RecModelTarget = Join-Path $ModelsTargetDir "ch_PP-OCRv3_rec_infer.onnx"
$DetModelTarget = Join-Path $ModelsTargetDir "ch_PP-OCRv3_det_infer.onnx"

$needModels = (-not $SkipModels) -and ($Force -or (-not (Test-Path $RecModelTarget)) -or (-not (Test-Path $DetModelTarget)))

if ($needModels) {
    Write-Host "[1/3] 正在准备独立 OCR 模型..." -ForegroundColor Yellow
    New-Item -ItemType Directory -Path $ModelsTargetDir -Force | Out-Null

    # 1. 文本识别模型 (ch_PP-OCRv3_rec_infer.onnx ~10.2 MB)
    if ($Force -or (-not (Test-Path $RecModelTarget))) {
        $recUrl = "$ModelsReleaseUrl/ch_PP-OCRv3_rec_infer.onnx"
        $recTemp = Join-Path $TempDownloadDir "ch_PP-OCRv3_rec_infer.onnx"
        Invoke-FastDownload -Url $recUrl -DestPath $recTemp -Label "OCR 识别模型 (ch_PP-OCRv3_rec_infer.onnx)"
        Move-Item -Path $recTemp -Destination $RecModelTarget -Force
    }

    # 2. 文本检测模型 (ch_PP-OCRv3_det_infer.onnx ~2.3 MB)
    if ($Force -or (-not (Test-Path $DetModelTarget))) {
        $detUrl = "$ModelsReleaseUrl/ch_PP-OCRv3_det_infer.onnx"
        $detTemp = Join-Path $TempDownloadDir "ch_PP-OCRv3_det_infer.onnx"
        Invoke-FastDownload -Url $detUrl -DestPath $detTemp -Label "OCR 检测模型 (ch_PP-OCRv3_det_infer.onnx)"
        Move-Item -Path $detTemp -Destination $DetModelTarget -Force
    }

    Write-Host "OCR 模型部署就绪。" -ForegroundColor Green
} else {
    Write-Host "[1/4] OCR 模型已就绪，跳过更新（可使用 -Force 强制更新）。" -ForegroundColor DarkGray
}

# ==============================================================================
# 第一点五部分：部署独立 YOLO11 视觉模型 (直接拉取裸 .onnx)
# ==============================================================================
$YoloTargetDir = Join-Path $ProjectRoot "BetterPetitPlanet\Assets\Models\Yolo"
$RequiredYoloModels = @("fishing_v5.onnx", "tree_v2.onnx")

$needYolo = (-not $SkipYolo) -and ($Force -or ($RequiredYoloModels | Where-Object { -not (Test-Path (Join-Path $YoloTargetDir $_)) }))

if ($needYolo) {
    Write-Host ""
    Write-Host "[2/4] 正在准备 YOLO11 视觉模型..." -ForegroundColor Yellow
    New-Item -ItemType Directory -Path $YoloTargetDir -Force | Out-Null

    foreach ($yoloModel in $RequiredYoloModels) {
        $destModel = Join-Path $YoloTargetDir $yoloModel
        if ($Force -or (-not (Test-Path $destModel))) {
            $yoloUrl = "$ModelsReleaseUrl/$yoloModel"
            $yoloTemp = Join-Path $TempDownloadDir $yoloModel
            Invoke-FastDownload -Url $yoloUrl -DestPath $yoloTemp -Label "YOLO11 模型 ($yoloModel)"
            Move-Item -Path $yoloTemp -Destination $destModel -Force
        }
    }
    Write-Host "YOLO11 模型部署就绪。" -ForegroundColor Green
} else {
    Write-Host ""
    Write-Host "[2/4] YOLO11 模型已就绪，跳过更新（可使用 -Force 强制更新）。" -ForegroundColor DarkGray
}

# ==============================================================================
# 第二部分：部署精选乐曲包 (songs-default-v1.zip)
# ==============================================================================
$SongsTargetDir = Join-Path $ProjectRoot "data\songs\recorder"
$DefaultSongs = @("dao_xiang.json", "one_last_kiss.json", "see_you_again.json")

$needSongs = (-not $SkipSongs) -and ($Force -or ($DefaultSongs | Where-Object { -not (Test-Path (Join-Path $SongsTargetDir $_)) }))

if ($needSongs) {
    Write-Host ""
    Write-Host "[3/4] 正在准备乐曲资源..." -ForegroundColor Yellow

    $LocalSongsZip = Join-Path $ProjectRoot "songs.zip"
    $SongsZipToUse = ""

    if (Test-Path $LocalSongsZip) {
        Write-Host "检测到本地乐曲包: $LocalSongsZip，直接解压..." -ForegroundColor Green
        $SongsZipToUse = $LocalSongsZip
    } else {
        $DownloadSongsZip = Join-Path $TempDownloadDir "songs-default-v1.zip"
        $SongsZipUrl = "$SongsReleaseUrl/songs-default-v1.zip"
        Invoke-FastDownload -Url $SongsZipUrl -DestPath $DownloadSongsZip -Label "精选乐曲包 (songs-default-v1.zip)"
        $SongsZipToUse = $DownloadSongsZip
    }

    $SongsExtractBase = Join-Path $ProjectRoot "data\songs"
    Extract-ZipAll -ZipPath $SongsZipToUse -DestinationDir $SongsExtractBase
    Write-Host "内置乐曲部署就绪。" -ForegroundColor Green
} else {
    Write-Host ""
    Write-Host "[3/4] 乐曲资源已就绪，跳过更新（可使用 -Force 强制更新）。" -ForegroundColor DarkGray
}

# ==============================================================================
# 第三部分：部署测试集 (item-name-samples.zip)
# ==============================================================================
if (-not $SkipSamples) {
    Write-Host ""
    Write-Host "[4/4] 正在准备物品名称测试集..." -ForegroundColor Yellow

    # 解析样本输出目录
    $ResolvedSampleDir = [System.IO.Path]::GetFullPath((Join-Path $ProjectRoot $SampleDir))
    $FixtureAnnotationDest = Join-Path $ProjectRoot "Test\BetterPetitPlanet.Test\Fixtures\item-name-samples.json"

    $LocalSamplesZip = Join-Path $ProjectRoot "item-name-samples.zip"
    $SamplesZipToUse = ""

    if (Test-Path $LocalSamplesZip) {
        Write-Host "检测到本地测试集压缩包: $LocalSamplesZip，直接解压..." -ForegroundColor Green
        $SamplesZipToUse = $LocalSamplesZip
    } else {
        $DownloadSamplesZip = Join-Path $TempDownloadDir "item-name-samples.zip"
        $SamplesZipUrl = "$LegacySamplesUrl/item-name-samples.zip"
        Invoke-FastDownload -Url $SamplesZipUrl -DestPath $DownloadSamplesZip -Label "物品名称真实测试集 (item-name-samples.zip)"
        $SamplesZipToUse = $DownloadSamplesZip
    }

    Write-Host "正在解压样本图片至: $ResolvedSampleDir ..." -ForegroundColor Cyan
    Extract-ZipAll -ZipPath $SamplesZipToUse -DestinationDir $ResolvedSampleDir

    # 同步 item-name-samples.json 至 Test/BetterPetitPlanet.Test/Fixtures/
    $ExtractedJson = Join-Path $ResolvedSampleDir "item-name-samples.json"
    if (Test-Path $ExtractedJson) {
        Write-Host "正在同步标注文件至工程 Fixtures: $FixtureAnnotationDest ..." -ForegroundColor Cyan
        $fixtureDir = Split-Path $FixtureAnnotationDest -Parent
        if (-not (Test-Path $fixtureDir)) {
            New-Item -ItemType Directory -Path $fixtureDir -Force | Out-Null
        }
        Copy-Item -Path $ExtractedJson -Destination $FixtureAnnotationDest -Force
    }

    $pngCount = (Get-ChildItem -Path $ResolvedSampleDir -Filter *.png -ErrorAction SilentlyContinue).Count
    Write-Host "测试集部署成功: $pngCount 张样本截图已就绪。" -ForegroundColor Green
} else {
    Write-Host ""
    Write-Host "[3/3] 跳过测试集下载部署 (-SkipSamples)。" -ForegroundColor DarkGray
}

# ==============================================================================
# 第四部分：清理临时下载缓存
# ==============================================================================
if (Test-Path $TempDownloadDir) {
    Remove-Item -Path $TempDownloadDir -Recurse -Force -ErrorAction SilentlyContinue
}

# ==============================================================================
# 总结与开发运行指引
# ==============================================================================
Write-Host ""
Write-Host "==================================================" -ForegroundColor Green
Write-Host "  开发者资产部署完成！" -ForegroundColor Green
Write-Host "==================================================" -ForegroundColor Green
Write-Host "已部署组件："
Write-Host "  - OCR 检测模型: BetterPetitPlanet/Assets/Models/Ocr/ch_PP-OCRv3_det_infer.onnx"
Write-Host "  - OCR 识别模型: BetterPetitPlanet/Assets/Models/Ocr/ch_PP-OCRv3_rec_infer.onnx"
Write-Host "  - YOLO11 模型: BetterPetitPlanet/Assets/Models/Yolo/ (fishing_v5, tree_v2, flower_v2)"
Write-Host "  - 默认乐曲目录: data/songs/recorder/"
if (-not $SkipSamples) {
    Write-Host "  - 真实测试截图: $SampleDir ($ResolvedSampleDir)"
    Write-Host "  - 测试标注文件: Test/BetterPetitPlanet.Test/Fixtures/item-name-samples.json"
}
Write-Host ""
Write-Host "快速验证运行命令：" -ForegroundColor Cyan
Write-Host "  `$env:PETIT_ITEM_NAME_SAMPLES = '$SampleDir'" -ForegroundColor White
Write-Host "  dotnet test Test/BetterPetitPlanet.Test/BetterPetitPlanet.Test.csproj -p:Platform=x64" -ForegroundColor White
Write-Host "==================================================" -ForegroundColor Green
