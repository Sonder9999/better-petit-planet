using System.Collections.Immutable;
using System.Drawing;
using BetterPetitPlanet.Capture;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Config;

namespace BetterPetitPlanet.Perception;

public sealed record CollectibleEntry(string Name, CaptureFrameInfo Frame);

public sealed class CollectibleOCRTracker(IOCREngine ocr, IConfigService config, AppPathResolver paths, TimeProvider clock)
{
    private static readonly TimeSpan ReadInterval = TimeSpan.FromMilliseconds(150);
    private readonly object _gate = new();
    private readonly OCRLanguageData _languages = new(paths);
    private readonly LatestVisionWorker _worker = new();
    private readonly SlotState[] _slots = [new(), new()];
    private readonly List<CollectibleEntry> _entries = [];
    private long _lastFrame = -1;
    private long _generation = -1;
    private string? _locale;
    private bool _bothVisible;

    public ImmutableArray<CollectibleEntry> Entries
    {
        get { lock (_gate) return _entries.ToImmutableArray(); }
    }

    public CollectibleEntry? LatestEntry
    {
        get { lock (_gate) return _entries.Count == 0 ? null : _entries[^1]; }
    }

    public void Reset()
    {
        lock (_gate)
        {
            ResetSlots();
            _entries.Clear();
        }
    }

    /// <summary>Copies only settled text ROIs, then runs the newest queued OCR on a separate worker.</summary>
    public async Task<ImmutableArray<CollectibleEntry>> ObserveAsync(
        CaptureFrameRef frame, PerceptionSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (snapshot.Status != PerceptionFrameStatus.Valid || snapshot.Frame != frame.Info ||
            !snapshot.CollectiblePopup.IsValid || snapshot.CollectiblePopup.Value.Slots.IsDefaultOrEmpty)
            return [];

        var settings = config.Config;
        string locale = settings.GetActiveClientProfile().ClientLocale ?? "common";
        List<ReadRequest> requests;
        lock (_gate)
        {
            if (snapshot.FrameSeq <= _lastFrame)
                return [];
            if (_generation != snapshot.Frame.Generation || _locale != locale)
            {
                ResetSlots();
                _generation = snapshot.Frame.Generation;
                _locale = locale;
            }
            _lastFrame = snapshot.FrameSeq;
            requests = UpdateSlots(snapshot);
        }
        if (requests.Count == 0)
            return [];

        var copies = new List<(ReadRequest Request, CaptureFrame Image)>();
        foreach (var request in requests)
        {
            var bounds = request.Bounds;
            var size = new Size(Math.Min(640, bounds.Width), Math.Min(128, bounds.Height));
            if (frame.CaptureROI(bounds, size) is { } image)
                copies.Add((request, image));
        }
        if (copies.Count == 0)
            return [];

        return await _worker.Run(snapshot.FrameSeq, Read, ImmutableArray<CollectibleEntry>.Empty)
            .WaitAsync(cancellationToken).ConfigureAwait(false);

        ImmutableArray<CollectibleEntry> Read()
        {
            var language = _languages.ForLocale(locale);
            var found = ImmutableArray.CreateBuilder<CollectibleEntry>();
            foreach (var (request, image) in copies)
            {
                if (cancellationToken.IsCancellationRequested)
                    break;
                string name = language.NormalizeCollectible(ocr.Recognize(image, locale, settings.General.DirectMLDeviceId));
                lock (_gate)
                {
                    var slot = _slots[request.SlotIndex];
                    if (cancellationToken.IsCancellationRequested || slot.Version != request.Version || slot.Counted ||
                        clock.GetElapsedTime(slot.LastVisible, clock.GetTimestamp()) > ReadInterval)
                        continue;
                    bool valid = name.EnumerateRunes().Any(System.Text.Rune.IsLetter) &&
                        (language.CollectibleNames.Count == 0 || language.CollectibleNames.Contains(name));
                    if (valid && slot.Candidate == name)
                    {
                        slot.Counted = true;
                        var entry = new CollectibleEntry(name, image.Info);
                        _entries.Add(entry);
                        found.Add(entry);
                    }
                    slot.Candidate = valid ? name : null;
                }
            }
            return found.ToImmutable();
        }
    }

    private List<ReadRequest> UpdateSlots(PerceptionSnapshot snapshot)
    {
        var rows = snapshot.CollectiblePopup.Value.Slots;
        var top = rows.FirstOrDefault(row => row.SlotIndex == 0).TextBounds;
        var bottom = rows.FirstOrDefault(row => row.SlotIndex == 1).TextBounds;
        var requests = new List<ReadRequest>(2);
        long now = snapshot.Frame.CapturedTimestamp;
        double scale = snapshot.Frame.ClientScreenRect.Height / 1080.0;

        if (_bothVisible && !top.IsEmpty && bottom.IsEmpty &&
            Math.Abs(_slots[1].Bounds.Width - top.Width) <= 6 * scale)
        {
            var previous = _slots[1];
            _slots[0].Reset();
            _slots[0].Candidate = previous.Candidate;
            _slots[0].Counted = previous.Counted;
            _slots[0].LastRead = previous.LastRead;
            _slots[0].Bounds = top;
            _slots[0].LastVisible = now;
            _slots[0].Visible = true;
        }
        _bothVisible = !top.IsEmpty && !bottom.IsEmpty;
        Update(0, top);
        Update(1, bottom);
        return requests;

        void Update(int index, Rectangle bounds)
        {
            var slot = _slots[index];
            if (bounds.IsEmpty)
            {
                if (slot.Visible)
                    slot.Version++;
                slot.Visible = false;
                return;
            }
            bool samePopup = !slot.Bounds.IsEmpty && Math.Abs(bounds.X - slot.Bounds.X) <= 6 * scale &&
                Math.Abs(bounds.Y - slot.Bounds.Y) <= 4 * scale && Math.Abs(bounds.Width - slot.Bounds.Width) <= 6 * scale &&
                Math.Abs(bounds.Height - slot.Bounds.Height) <= 4 * scale;
            bool settled = slot.Visible && samePopup;
            if (!samePopup || (!slot.Visible && clock.GetElapsedTime(slot.LastVisible, now) > ReadInterval))
                slot.Reset();
            slot.Bounds = bounds;
            slot.LastVisible = now;
            slot.Visible = true;
            if (!settled || slot.Counted ||
                slot.LastRead is { } last && clock.GetElapsedTime(last, now) < ReadInterval)
                return;

            slot.LastRead = now;
            requests.Add(new(index, slot.Version, bounds));
        }
    }

    private void ResetSlots()
    {
        _bothVisible = false;
        foreach (var slot in _slots)
            slot.Reset();
    }

    private sealed class SlotState
    {
        public long Version;
        public long LastVisible;
        public long? LastRead;
        public string? Candidate;
        public Rectangle Bounds;
        public bool Counted;
        public bool Visible;

        public void Reset()
        {
            Version++;
            LastVisible = 0;
            LastRead = null;
            Candidate = null;
            Bounds = default;
            Counted = false;
            Visible = false;
        }
    }

    private sealed record ReadRequest(int SlotIndex, long Version, Rectangle Bounds);
}
