using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;

namespace BetterPetitPlanet.Perception;

public sealed record YOLOModelInspectionResult(
    string FilePath,
    string FileName,
    bool IsCompatible,
    string? IncompatibleReason,
    int InputWidth,
    int InputHeight,
    int RawClassCount,
    int[] ClassToCanonicalMap,
    IReadOnlyList<string> RawClassNames)
{
    public int MappedClassCount => ClassToCanonicalMap.Count(id => id >= 0);
}

/// <summary>
/// Inspects ONNX YOLO detection models for shape/task/class-metadata compatibility
/// and maps model class indices to canonical BPP class IDs.
/// </summary>
public static partial class YOLOModelInspector
{
    private static readonly Regex DictEntryRegex = MyDictEntryRegex();
    private static readonly Regex IntTokenRegex = MyIntTokenRegex();

    [GeneratedRegex(@"(?:['""]?(\d+)['""]?\s*:\s*(?:'([^']*)'|""([^""]*)""))", RegexOptions.Compiled)]
    private static partial Regex MyDictEntryRegex();

    [GeneratedRegex(@"\d+", RegexOptions.Compiled)]
    private static partial Regex MyIntTokenRegex();

    public static YOLOModelInspectionResult Inspect(string filePath, ModelSpecification spec)
    {
        string fileName = Path.GetFileName(filePath);
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return Incompatible(filePath, fileName, "Model file does not exist");

        try
        {
            using var options = new SessionOptions
            {
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_DISABLE_ALL,
                IntraOpNumThreads = 1,
                InterOpNumThreads = 1,
                LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_FATAL
            };
            using var session = new InferenceSession(filePath, options);

            var meta = session.ModelMetadata.CustomMetadataMap;
            if (meta.TryGetValue("task", out string? task) &&
                !string.IsNullOrWhiteSpace(task) &&
                !string.Equals(task.Trim(), "detect", StringComparison.OrdinalIgnoreCase))
            {
                return Incompatible(filePath, fileName, $"Unsupported task: {task}");
            }

            if (session.InputMetadata.Count == 0 || session.OutputMetadata.Count == 0)
                return Incompatible(filePath, fileName, "Missing input or output tensor");

            var inputMeta = session.InputMetadata.Values.First();
            int[] inDims = inputMeta.Dimensions;
            if (!inputMeta.IsTensor || inputMeta.ElementType != typeof(float) ||
                inDims.Length != 4 || (inDims[1] > 0 && inDims[1] != 3))
            {
                return Incompatible(filePath, fileName, "Input tensor is not 4D float RGB (NCHW)");
            }

            int inputH = inDims[2] > 0 ? inDims[2] : 0;
            int inputW = inDims[3] > 0 ? inDims[3] : 0;
            if ((inputH <= 0 || inputW <= 0) && meta.TryGetValue("imgsz", out string? imgszStr))
            {
                var nums = IntTokenRegex.Matches(imgszStr)
                    .Select(m => int.TryParse(m.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0)
                    .Where(v => v > 0)
                    .ToArray();
                if (nums.Length >= 2)
                {
                    if (inputH <= 0) inputH = nums[0];
                    if (inputW <= 0) inputW = nums[1];
                }
                else if (nums.Length == 1)
                {
                    if (inputH <= 0) inputH = nums[0];
                    if (inputW <= 0) inputW = nums[0];
                }
            }
            if (inputH <= 0) inputH = spec.InputSize;
            if (inputW <= 0) inputW = spec.InputSize;
            if (inputW is < 32 or > 2048 || inputH is < 32 or > 2048)
                return Incompatible(filePath, fileName, $"Unsupported input dimensions: {inputW}x{inputH}");

            var outputMeta = session.OutputMetadata.Values.First();
            int[] outDims = outputMeta.Dimensions;
            if (!outputMeta.IsTensor || outputMeta.ElementType != typeof(float) || outDims.Length != 3)
                return Incompatible(filePath, fileName, "Output tensor is not 3D float YOLO detection format");

            var rawNameMap = meta.TryGetValue("names", out string? namesStr)
                ? ParseClassNames(namesStr)
                : new Dictionary<int, string>();

            int rawClassCount = InferClassCount(outDims, rawNameMap.Count, spec.Classes.Length);
            if (rawClassCount <= 0 || rawClassCount > 512)
                return Incompatible(filePath, fileName, "Unable to infer output class count");

            var rawClassNames = new string[rawClassCount];
            for (int i = 0; i < rawClassCount; i++)
                rawClassNames[i] = rawNameMap.TryGetValue(i, out string? n) ? n : string.Empty;

            int[] classMap = BuildCanonicalClassMap(spec, rawClassNames, rawNameMap.Count > 0);
            if (!IsMappingCompatible(spec.Key, classMap))
                return Incompatible(filePath, fileName, "Class definitions do not match target detector");

            return new YOLOModelInspectionResult(
                filePath,
                fileName,
                IsCompatible: true,
                IncompatibleReason: null,
                InputWidth: inputW,
                InputHeight: inputH,
                RawClassCount: rawClassCount,
                ClassToCanonicalMap: classMap,
                RawClassNames: rawClassNames);
        }
        catch (Exception ex)
        {
            return Incompatible(filePath, fileName, $"Failed to inspect ONNX model: {ex.Message}");
        }
    }

    internal static Dictionary<int, string> ParseClassNames(string? raw)
    {
        var result = new Dictionary<int, string>();
        if (string.IsNullOrWhiteSpace(raw))
            return result;

        foreach (Match match in DictEntryRegex.Matches(raw))
        {
            if (!int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) || id < 0)
                continue;
            string name = match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value;
            result[id] = name.Trim();
        }

        return result;
    }

    private static int InferClassCount(int[] outDims, int metadataNameCount, int defaultClassCount)
    {
        int d1 = outDims[1];
        int d2 = outDims[2];

        if (d1 > 4 && d2 > 4)
        {
            int channels = Math.Min(d1, d2);
            int inferred = channels - 4;
            if (inferred > 0)
                return inferred;
        }
        else if (d1 > 4 && d2 <= 0)
        {
            return d1 - 4;
        }
        else if (d2 > 4 && d1 <= 0)
        {
            return d2 - 4;
        }

        return metadataNameCount > 0 ? metadataNameCount : defaultClassCount;
    }

    internal static int[] BuildCanonicalClassMap(ModelSpecification spec, IReadOnlyList<string> rawClassNames, bool hasMetadataNames)
    {
        int count = rawClassNames.Count;
        int[] map = new int[count];
        Array.Fill(map, -1);

        if (!hasMetadataNames)
        {
            if (count == spec.Classes.Length)
            {
                for (int i = 0; i < count; i++)
                    map[i] = i;
            }
            return map;
        }

        bool isFishing = string.Equals(spec.Key, "fishing", StringComparison.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            string rawName = rawClassNames[i];
            if (string.IsNullOrWhiteSpace(rawName))
                continue;

            int exact = FindExactSpecMatch(spec, rawName);
            if (exact >= 0)
            {
                map[i] = exact;
                continue;
            }

            if (isFishing)
                map[i] = MapFishingClassName(rawName, spec);
        }

        return map;
    }

    private static int FindExactSpecMatch(ModelSpecification spec, string rawName)
    {
        string norm = NormalizeToken(rawName);
        for (int i = 0; i < spec.Classes.Length; i++)
        {
            if (string.Equals(NormalizeToken(spec.Classes[i]), norm, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    internal static int MapFishingClassName(string rawName, ModelSpecification spec)
    {
        string norm = NormalizeToken(rawName);
        if (string.IsNullOrEmpty(norm))
            return -1;

        string? canonicalKey = null;

        if (norm.Contains("solid", StringComparison.Ordinal) || norm.Contains("实线", StringComparison.Ordinal))
            canonicalKey = "aim_ring_solid";
        else if (norm.Contains("dashed", StringComparison.Ordinal) || norm.Contains("虚线", StringComparison.Ordinal))
            canonicalKey = "aim_ring_dashed";
        else if (norm.Contains("bobber", StringComparison.Ordinal) ||
            norm.Contains("yupiao", StringComparison.Ordinal) ||
            norm.Contains("float", StringComparison.Ordinal) ||
            norm.Contains("buoy", StringComparison.Ordinal) ||
            norm.Contains("浮漂", StringComparison.Ordinal) ||
            norm.Contains("鱼漂", StringComparison.Ordinal))
            canonicalKey = "bobber";
        else if (norm.Contains("gold", StringComparison.Ordinal) ||
            norm.Contains("rarefish", StringComparison.Ordinal) ||
            norm.Contains("金色", StringComparison.Ordinal) ||
            norm.Contains("金鱼", StringComparison.Ordinal))
            canonicalKey = "golden_shadow";
        else if (norm.Contains("school", StringComparison.Ordinal) ||
            norm.Contains("five", StringComparison.Ordinal) ||
            norm.Contains("group", StringComparison.Ordinal) ||
            norm.Contains("鱼群", StringComparison.Ordinal))
            canonicalKey = "five_school";
        else if (norm.Contains("single", StringComparison.Ordinal) ||
            norm.Contains("shadow", StringComparison.Ordinal) ||
            norm.Contains("fish", StringComparison.Ordinal) ||
            norm.Contains("鱼影", StringComparison.Ordinal) ||
            norm == "鱼")
            canonicalKey = "single_shadow";

        if (canonicalKey is null)
            return -1;

        for (int i = 0; i < spec.Classes.Length; i++)
        {
            if (string.Equals(spec.Classes[i], canonicalKey, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private static bool IsMappingCompatible(string key, int[] classMap)
    {
        if (string.Equals(key, "fishing", StringComparison.OrdinalIgnoreCase))
        {
            // Must detect at least one fish shadow class (0=single_shadow, 1=five_school, 2=golden_shadow).
            return classMap.Any(id => id is 0 or 1 or 2);
        }

        return classMap.Any(id => id >= 0);
    }

    private static string NormalizeToken(string text)
    {
        Span<char> buffer = stackalloc char[Math.Min(text.Length, 128)];
        int len = 0;
        foreach (char ch in text)
        {
            if (len >= buffer.Length) break;
            if (char.IsLetterOrDigit(ch))
                buffer[len++] = char.ToLowerInvariant(ch);
        }
        return new string(buffer[..len]);
    }

    private static YOLOModelInspectionResult Incompatible(string filePath, string fileName, string reason) =>
        new(filePath, fileName, false, reason, 0, 0, 0, Array.Empty<int>(), Array.Empty<string>());
}
