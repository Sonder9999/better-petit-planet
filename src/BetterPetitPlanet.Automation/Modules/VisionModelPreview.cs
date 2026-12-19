using System.Collections.Immutable;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Perception;

namespace BetterPetitPlanet.Automation.Modules;

public readonly record struct VisionClassCount(string ClassKey, int Count);

public sealed record VisionModelCount(string ModelKey, SignalStatus Status, ImmutableArray<VisionClassCount> Classes)
{
    public int Total => Classes.Sum(item => item.Count);
}

internal sealed record VisionModelPreview(ImmutableArray<VisionModelCount> Models, ImmutableArray<VisionOverlayBox> Boxes)
{
    public const int MaxWidth = 960;

    public static async Task<VisionModelPreview> ReadAsync(YOLOModelManager yolo, ImmutableArray<string> keys, CaptureFrame image,
        CancellationToken stop)
    {
        var observations = await Task.WhenAll(keys.Select(key => yolo.DetectPreviewAsync(key, image, stop))).ConfigureAwait(false);
        var models = ImmutableArray.CreateBuilder<VisionModelCount>(keys.Length);
        var boxes = ImmutableArray.CreateBuilder<VisionOverlayBox>();
        for (int i = 0; i < keys.Length; i++)
        {
            string key = keys[i];
            var observation = observations[i];
            if (observation.Status != SignalStatus.Valid || observation.Frame != image.Info)
            {
                models.Add(new(key, SignalStatus.Unavailable, []));
                continue;
            }
            var counts = observation.Detections.GroupBy(item => item.ClassKey, StringComparer.Ordinal)
                .OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => new VisionClassCount(group.Key, group.Count())).ToImmutableArray();
            models.Add(new(key, SignalStatus.Valid, counts));
            foreach (var item in observation.Detections)
                boxes.Add(new(VisionOverlayKind.Model, item.ClassKey, item.ClientBounds, item.Confidence));
        }

        return new(models.MoveToImmutable(), boxes.ToImmutable());
    }
}
