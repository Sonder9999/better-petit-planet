using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenCvSharp;

namespace BetterPetitPlanet.GameTask.AutoFishing;

public sealed class ToolTemplateEntry : IDisposable
{
    public string ToolName { get; }
    public string FileName { get; }
    public Mat IconGray { get; }
    public Mat? ActionGray { get; }

    public ToolTemplateEntry(string toolName, string fileName, Mat iconGray, Mat? actionGray)
    {
        ToolName = toolName;
        FileName = fileName;
        IconGray = iconGray;
        ActionGray = actionGray;
    }

    public void Dispose()
    {
        IconGray.Dispose();
        ActionGray?.Dispose();
    }
}

public sealed class WheelSlotTemplateEntry : IDisposable
{
    public string ToolName { get; }
    public Mat MaskGray { get; }
    public bool SelectedOnly { get; }

    public WheelSlotTemplateEntry(string toolName, Mat maskGray, bool selectedOnly)
    {
        ToolName = toolName;
        MaskGray = maskGray;
        SelectedOnly = selectedOnly;
    }

    public void Dispose() => MaskGray.Dispose();
}

/// <summary>
/// Preloads all fishing HUD/pin/tool-wheel templates once into memory so per-frame perception does zero disk IO.
/// Uses File.ReadAllBytes + Cv2.ImDecode so Unicode/Chinese Windows paths always load cleanly.
/// </summary>
public sealed class FishingTemplateBank : IDisposable
{
    public IReadOnlyDictionary<string, Mat> HighlightPins { get; }
    public Mat TabKeyGray { get; }
    public IReadOnlyList<ToolTemplateEntry> Tools { get; }
    public IReadOnlyDictionary<string, IReadOnlyList<WheelSlotTemplateEntry>> WheelSlots { get; }

    private FishingTemplateBank(
        Dictionary<string, Mat> highlightPins,
        Mat tabKeyGray,
        List<ToolTemplateEntry> tools,
        Dictionary<string, IReadOnlyList<WheelSlotTemplateEntry>> wheelSlots)
    {
        HighlightPins = highlightPins;
        TabKeyGray = tabKeyGray;
        Tools = tools;
        WheelSlots = wheelSlots;
    }

    public static Mat LoadGraySafe(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException($"Fishing template not found: {filePath}", filePath);
        byte[] bytes = File.ReadAllBytes(filePath);
        Mat mat = Cv2.ImDecode(bytes, ImreadModes.Grayscale);
        if (mat.Empty())
        {
            mat.Dispose();
            throw new InvalidDataException($"Failed to decode template image: {filePath}");
        }
        return mat;
    }

    public static FishingTemplateBank LoadFromDirectory(string? templatesDir = null)
    {
        string root = templatesDir ?? Path.Combine(AppContext.BaseDirectory, "Assets", "AutoFishing", "Templates");
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Fishing templates directory not found: {root}");

        var pinsDir = Path.Combine(root, "highlight_pins");
        var highlightPins = new Dictionary<string, Mat>(StringComparer.Ordinal);
        foreach (string pinName in new[] { "Bug", "BeachCreature", "FishHook" })
        {
            highlightPins[pinName] = LoadGraySafe(Path.Combine(pinsDir, $"{pinName}.png"));
        }

        var toolsDir = Path.Combine(root, "tools");
        Mat tabKeyGray = LoadGraySafe(Path.Combine(toolsDir, "TabKey.png"));

        var tools = new List<ToolTemplateEntry>();
        foreach (string iconPath in Directory.GetFiles(toolsDir, "*.png").OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase))
        {
            string stem = Path.GetFileNameWithoutExtension(iconPath);
            if (stem.Equals("TabKey", StringComparison.OrdinalIgnoreCase) ||
                stem.EndsWith(".action", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string actionPath = Path.Combine(toolsDir, $"{stem}.action.png");
            Mat? actionGray = File.Exists(actionPath) ? LoadGraySafe(actionPath) : null;
            tools.Add(new ToolTemplateEntry(stem, Path.GetFileName(iconPath), LoadGraySafe(iconPath), actionGray));
        }

        var wheelDir = Path.Combine(root, "tool_wheel");
        var rawGroups = new Dictionary<string, List<WheelSlotTemplateEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (string wheelPath in Directory.GetFiles(wheelDir, "*.png").OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase))
        {
            string stem = Path.GetFileNameWithoutExtension(wheelPath);
            bool selectedOnly = stem.EndsWith(".selected", StringComparison.OrdinalIgnoreCase);
            string toolName = selectedOnly ? stem[..^".selected".Length] : stem;
            if (!rawGroups.TryGetValue(toolName, out var list))
            {
                list = [];
                rawGroups[toolName] = list;
            }
            list.Add(new WheelSlotTemplateEntry(toolName, LoadGraySafe(wheelPath), selectedOnly));
        }

        var wheelSlots = rawGroups.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<WheelSlotTemplateEntry>)kv.Value,
            StringComparer.OrdinalIgnoreCase);

        return new FishingTemplateBank(highlightPins, tabKeyGray, tools, wheelSlots);
    }

    public void Dispose()
    {
        foreach (var mat in HighlightPins.Values) mat.Dispose();
        TabKeyGray.Dispose();
        foreach (var t in Tools) t.Dispose();
        foreach (var group in WheelSlots.Values)
            foreach (var entry in group) entry.Dispose();
    }
}
