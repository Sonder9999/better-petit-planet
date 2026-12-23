using System.Collections.Immutable;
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
    IReadOnlyList<string> RawClassNames,
    ImmutableHashSet<string>? MappedClasses = null)
{
    public int MappedClassCount => ClassToCanonicalMap.Count(id => id >= 0);

    public bool SupportsClass(string canonicalClassKey) =>
        !string.IsNullOrWhiteSpace(canonicalClassKey) &&
        MappedClasses is not null &&
        MappedClasses.Contains(canonicalClassKey);
}

/// <summary>
/// Data-driven inspector for ONNX YOLO detection models. Validates tensor shapes, task metadata,
/// and dynamically maps raw model class indices to canonical class keys declared in <see cref="ModelSpecification"/>.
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
            if (!IsMappingCompatible(spec, classMap))
                return Incompatible(filePath, fileName, "Class definitions do not match target detector");

            var mappedSet = CollectMappedClasses(spec, classMap);
            return new YOLOModelInspectionResult(
                filePath,
                fileName,
                IsCompatible: true,
                IncompatibleReason: null,
                InputWidth: inputW,
                InputHeight: inputH,
                RawClassCount: rawClassCount,
                ClassToCanonicalMap: classMap,
                RawClassNames: rawClassNames,
                MappedClasses: mappedSet);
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

        var aliasRules = BuildOrderedAliasRules(spec);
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

            map[i] = MatchByAlias(rawName, aliasRules);
        }

        return map;
    }

    internal static bool IsMappingCompatible(ModelSpecification spec, int[] classMap)
    {
        if (!spec.RequiredAnyClasses.IsDefaultOrEmpty)
        {
            var requiredIndices = new HashSet<int>();
            foreach (string requiredKey in spec.RequiredAnyClasses)
            {
                int idx = FindExactSpecMatch(spec, requiredKey);
                if (idx >= 0)
                    requiredIndices.Add(idx);
            }
            if (requiredIndices.Count > 0)
                return classMap.Any(id => requiredIndices.Contains(id));
        }

        return classMap.Any(id => id >= 0);
    }

    private static ImmutableHashSet<string> CollectMappedClasses(ModelSpecification spec, int[] classMap)
    {
        var builder = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
        foreach (int id in classMap)
        {
            if (id >= 0 && id < spec.Classes.Length)
                builder.Add(spec.Classes[id]);
        }
        return builder.ToImmutable();
    }

    private static List<(string NormalizedAlias, int CanonicalIndex)> BuildOrderedAliasRules(ModelSpecification spec)
    {
        var rules = new List<(string NormalizedAlias, int CanonicalIndex)>();
        if (spec.ClassAliases is null || spec.ClassAliases.Count == 0)
            return rules;

        foreach (var (canonicalKey, aliases) in spec.ClassAliases)
        {
            int idx = FindExactSpecMatch(spec, canonicalKey);
            if (idx < 0 || aliases.IsDefaultOrEmpty)
                continue;
            foreach (string alias in aliases)
            {
                string normalized = NormalizeToken(alias);
                if (!string.IsNullOrEmpty(normalized))
                    rules.Add((normalized, idx));
            }
        }

        // Match longer, more specific aliases before shorter substrings (e.g. "rarefish" before "fish").
        rules.Sort((a, b) => b.NormalizedAlias.Length.CompareTo(a.NormalizedAlias.Length));
        return rules;
    }

    private static int MatchByAlias(string rawName, List<(string NormalizedAlias, int CanonicalIndex)> aliasRules)
    {
        if (aliasRules.Count == 0)
            return -1;

        string norm = NormalizeToken(rawName);
        if (string.IsNullOrEmpty(norm))
            return -1;

        foreach (var (alias, index) in aliasRules)
        {
            if (string.Equals(norm, alias, StringComparison.Ordinal))
                return index;
        }

        foreach (var (alias, index) in aliasRules)
        {
            if (alias.Length >= 2 && norm.Contains(alias, StringComparison.Ordinal))
                return index;
        }

        return -1;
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
        new(filePath, fileName, false, reason, 0, 0, 0, Array.Empty<int>(), Array.Empty<string>(), ImmutableHashSet<string>.Empty);
}
