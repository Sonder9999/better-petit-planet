using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Markup;
using BetterPetitPlanet.Core;
using BetterPetitPlanet.Core.Localization;

namespace BetterPetitPlanet.App.Infrastructure;

public sealed class UILocalization(ILocalizationService service, AppPathResolver paths)
{
    private readonly ResourceDictionary _strings = new();
    private Dictionary<string, string>? _defaultStrings;
    private AppDataSnapshot? _snapshot;

    public static IReadOnlyList<string> SupportedLanguages { get; } = ["zh-Hans", "en-US", "ja-JP"];
    public CultureInfo Culture => service.UICulture;
    public XmlLanguage Language => XmlLanguage.GetLanguage(Culture.IetfLanguageTag);

    public event EventHandler<EventArgs>? Changed;

    internal void Attach(Application app)
    {
        if (!app.Resources.MergedDictionaries.Contains(_strings))
            app.Resources.MergedDictionaries.Add(_strings);
        Refresh();
    }

    public void Refresh()
    {
        var keys = DefaultStrings.Keys;
        _strings.Clear();
        foreach (string key in keys)
            _strings[key] = Get(key);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private Dictionary<string, string> DefaultStrings
    {
        get
        {
            var snapshot = paths.GetDataSnapshot();
            if (_defaultStrings is not null && ReferenceEquals(_snapshot, snapshot))
                return _defaultStrings;
            using var stream = File.OpenRead(snapshot.AssetPath("Locales/zh-Hans.json"));
            _defaultStrings = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
                ?? throw new InvalidDataException("Update.InvalidDataPack");
            _snapshot = snapshot;
            return _defaultStrings;
        }
    }

    internal bool MatchesDefault(string key, string value) =>
        DefaultStrings.TryGetValue(key, out string? original) && original == value;

    internal string GetIfDefault(string key, string value) => MatchesDefault(key, value) ? Get(key) : value;

    public string Get(string key) => service.GetString(key);
    public string Get(string key, params (string Name, object? Value)[] values) =>
        service.GetString(key, values.ToDictionary(value => value.Name, value => value.Value));

    internal string Get(LocalizedMessage message) =>
        message.Key is null ? string.Empty : Get(message.Key, message.Values);

    public LocalizedChoice<T> Choice<T>(T value, string key, string? sourceLabel = null) =>
        new(value, key, sourceLabel, this);

    public IReadOnlyList<LocalizedChoice<T>> Choices<T>(IEnumerable<T> values, string prefix) =>
        values.Select(value => Choice(value, prefix + value)).ToArray();
}

internal readonly record struct LocalizedMessage(string Key, params (string Name, object? Value)[] Values);

public sealed class LocalizedChoice<T> : ObservableObject
{
    private readonly UILocalization _localization;
    private readonly string _key;
    private readonly string? _sourceLabel;

    internal LocalizedChoice(T value, string key, string? sourceLabel, UILocalization localization)
    {
        Value = value;
        _key = key;
        _sourceLabel = sourceLabel;
        _localization = localization;
        WeakEventManager<UILocalization, EventArgs>.AddHandler(localization, nameof(UILocalization.Changed), OnLocaleChanged);
    }

    public T Value { get; }
    public string Label => _sourceLabel is null
        ? _localization.Get(_key)
        : _localization.GetIfDefault(_key, _sourceLabel);
    private void OnLocaleChanged(object? sender, EventArgs e) => OnPropertyChanged(nameof(Label));
}
