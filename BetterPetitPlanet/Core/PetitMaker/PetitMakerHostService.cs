using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BetterPetitPlanet.GameTask.MapScanner;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Core.PetitMaker;

public sealed record LatestScanSaveResult(
    bool Found,
    string? FilePath,
    string? SaveJson,
    PetitMakerSaveSummary? Summary,
    string Message);

/// <summary>
/// Coordinates locating latest MapScanner v3 SaveFile outputs, validating imported archives,
/// and persisting edited archives returned by PetitMaker.
/// </summary>
public sealed class PetitMakerHostService
{
    private readonly string _baseDirectory;
    private readonly string _scanOutputDirectory;

    public IPetitMakerAssetResolver AssetResolver { get; }
    public string ScanOutputDirectory => _scanOutputDirectory;
    public string ExportDirectory => Path.Combine(_baseDirectory, "data", "petitmaker-exports");

    public PetitMakerHostService(
        IPetitMakerAssetResolver? assetResolver = null,
        string? scanOutputDirectory = null,
        string? baseDirectory = null)
    {
        _baseDirectory = Path.GetFullPath(
            string.IsNullOrWhiteSpace(baseDirectory) ? AppPathResolver.InstallRoot : baseDirectory);
        AssetResolver = assetResolver ?? new PetitMakerAssetResolver(_baseDirectory);
        _scanOutputDirectory = string.IsNullOrWhiteSpace(scanOutputDirectory)
            ? Path.Combine(_baseDirectory, "data", "map_scanner", "output")
            : Path.GetFullPath(scanOutputDirectory);
    }

    /// <summary>
    /// Searches <c>data/map_scanner/output</c> for the most recent valid PetitMaker v3 SaveFile JSON.
    /// </summary>
    public LatestScanSaveResult TryLoadLatestScanSave()
    {
        if (!Directory.Exists(_scanOutputDirectory))
        {
            return new LatestScanSaveResult(
                false,
                null,
                null,
                null,
                "未找到扫描输出目录，请先执行地图扫描或导入存档");
        }

        List<FileInfo> candidates;
        try
        {
            candidates = new DirectoryInfo(_scanOutputDirectory)
                .EnumerateFiles("*.json", SearchOption.AllDirectories)
                .OrderByDescending(f => f.Name.Contains("petitmaker", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(f => f.LastWriteTimeUtc)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new LatestScanSaveResult(false, null, null, null, $"读取扫描目录失败：{ex.Message}");
        }

        foreach (var file in candidates)
        {
            try
            {
                string json = File.ReadAllText(file.FullName);
                if (PetitMakerExporter.TryValidateSaveFileJson(json, out var summary, out _) && summary is not null)
                {
                    return new LatestScanSaveResult(
                        true,
                        file.FullName,
                        json,
                        summary,
                        $"已加载 {file.Name} ({summary.Width}x{summary.Height})");
                }
            }
            catch (IOException)
            {
                // Skip locked or unreadable files and continue scanning older candidates.
            }
        }

        return new LatestScanSaveResult(
            false,
            null,
            null,
            null,
            "未检测到有效 v3 存档，可导入 JSON 或加载示例岛屿");
    }

    public LatestScanSaveResult TryLoadSaveFromFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new LatestScanSaveResult(false, filePath, null, null, "所选存档文件不存在");

        try
        {
            string json = File.ReadAllText(filePath);
            if (!PetitMakerExporter.TryValidateSaveFileJson(json, out var summary, out var error) || summary is null)
                return new LatestScanSaveResult(false, filePath, null, null, $"存档校验失败：{error}");

            return new LatestScanSaveResult(
                true,
                filePath,
                json,
                summary,
                $"已导入 {Path.GetFileName(filePath)} ({summary.Width}x{summary.Height})");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new LatestScanSaveResult(false, filePath, null, null, $"读取存档失败：{ex.Message}");
        }
    }

    public string SaveExportedJson(string saveJson, string? targetFilePath = null)
    {
        if (!PetitMakerExporter.TryValidateSaveFileJson(saveJson, out _, out var error))
            throw new InvalidDataException($"无法保存无效的 PetitMaker v3 存档：{error}");

        string outputPath;
        if (!string.IsNullOrWhiteSpace(targetFilePath))
        {
            outputPath = Path.GetFullPath(targetFilePath);
            string? dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
        }
        else
        {
            Directory.CreateDirectory(ExportDirectory);
            outputPath = Path.Combine(ExportDirectory, $"petitmaker_v3_{DateTime.Now:yyyyMMdd_HHmmss}.json");
        }

        File.WriteAllText(outputPath, saveJson);
        return outputPath;
    }
}
