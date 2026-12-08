using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;

namespace BetterPetitPlanet.Core.PetitMaker;

/// <summary>
/// Abstraction over WebView2 JSON messaging so <see cref="BppPetitMakerBridge"/> can be
/// verified in headless unit tests without an active HWND or WebView2 runtime.
/// </summary>
public interface IPetitMakerWebMessageTransport : IDisposable
{
    event EventHandler<string>? RawMessageReceived;
    void PostWebMessageAsJson(string json);
}

/// <summary>
/// Production transport wrapping <see cref="CoreWebView2"/>.
/// </summary>
public sealed class CoreWebView2MessageTransport : IPetitMakerWebMessageTransport
{
    private readonly CoreWebView2 _coreWebView2;
    private bool _disposed;

    public event EventHandler<string>? RawMessageReceived;

    public CoreWebView2MessageTransport(CoreWebView2 coreWebView2)
    {
        _coreWebView2 = coreWebView2 ?? throw new ArgumentNullException(nameof(coreWebView2));
        _coreWebView2.WebMessageReceived += OnWebMessageReceived;
    }

    public void PostWebMessageAsJson(string json)
    {
        if (_disposed) return;
        _coreWebView2.PostWebMessageAsJson(json);
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_disposed) return;
        string raw = e.WebMessageAsJson;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            RawMessageReceived?.Invoke(this, raw);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _coreWebView2.WebMessageReceived -= OnWebMessageReceived;
    }
}

/// <summary>
/// Bidirectional strongly-typed JSON bridge between BetterPetitPlanet (WPF) and PetitMaker (WebView2).
/// Queues outbound messages until <c>pm:ready</c> is received, then flushes them in FIFO order.
/// </summary>
public sealed class BppPetitMakerBridge : IDisposable
{
    private readonly object _gate = new();
    private readonly Queue<string> _pendingOutbound = new();
    private readonly HashSet<string> _missingAssets = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger? _logger;

    private IPetitMakerWebMessageTransport? _transport;
    private TaskCompletionSource<PmSaveExportedPayload>? _pendingExportTcs;
    private bool _isReady;
    private bool _disposed;

    public bool IsAttached
    {
        get { lock (_gate) return _transport is not null; }
    }

    public bool IsReady
    {
        get { lock (_gate) return _isReady; }
    }

    public PmReadyPayload? LastReadyPayload { get; private set; }

    public IReadOnlyCollection<string> MissingAssets
    {
        get
        {
            lock (_gate)
                return [.. _missingAssets];
        }
    }

    public event EventHandler<PmReadyPayload>? Ready;
    public event EventHandler<PmSaveExportedPayload>? SaveExported;
    public event EventHandler<PmMissingAssetsPayload>? MissingAssetsReported;
    public event EventHandler<PmErrorPayload>? RemoteErrorReceived;
    public event EventHandler<string>? ProtocolError;

    public BppPetitMakerBridge(ILogger? logger = null)
    {
        _logger = logger;
    }

    public void Attach(CoreWebView2 coreWebView2) =>
        Attach(new CoreWebView2MessageTransport(coreWebView2));

    public void Attach(IPetitMakerWebMessageTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        Detach();

        lock (_gate)
        {
            _transport = transport;
            _isReady = false;
            _missingAssets.Clear();
            _transport.RawMessageReceived += OnRawMessageReceived;
        }
    }

    public void Detach()
    {
        IPetitMakerWebMessageTransport? oldTransport;
        TaskCompletionSource<PmSaveExportedPayload>? pendingExport;

        lock (_gate)
        {
            oldTransport = _transport;
            _transport = null;
            _isReady = false;
            pendingExport = _pendingExportTcs;
            _pendingExportTcs = null;
        }

        if (oldTransport is not null)
        {
            oldTransport.RawMessageReceived -= OnRawMessageReceived;
            oldTransport.Dispose();
        }

        pendingExport?.TrySetCanceled();
    }

    public void SendLoadSaveFile(string saveJson, string? viewMode = null, bool centerCamera = true, string? source = null)
    {
        if (string.IsNullOrWhiteSpace(saveJson))
            throw new ArgumentException("Save JSON cannot be empty.", nameof(saveJson));

        var payload = new BppLoadSaveFilePayload
        {
            SaveJson = saveJson,
            ViewMode = string.IsNullOrWhiteSpace(viewMode) ? null : PetitMakerBridgeCodec.NormalizeViewMode(viewMode),
            CenterCamera = centerCamera,
            Source = source,
        };

        EnqueueOrPost(PetitMakerBridgeCodec.Serialize(PetitMakerBridgeMessageTypes.LoadSaveFile, payload));
    }

    public void SendSetViewMode(string viewMode, BppLayerVisibilityOptions? layers = null)
    {
        var payload = new BppSetViewModePayload
        {
            Mode = PetitMakerBridgeCodec.NormalizeViewMode(viewMode),
            Layers = layers,
        };

        EnqueueOrPost(PetitMakerBridgeCodec.Serialize(PetitMakerBridgeMessageTypes.SetViewMode, payload));
    }

    public void SendSetTheme(bool isDark)
    {
        var payload = PetitMakerBridgeCodec.CreateThemePayload(isDark);
        EnqueueOrPost(PetitMakerBridgeCodec.Serialize(PetitMakerBridgeMessageTypes.SetTheme, payload));
    }

    public void SendResetCamera(bool animate = true)
    {
        var payload = new BppResetCameraPayload { Animate = animate };
        EnqueueOrPost(PetitMakerBridgeCodec.Serialize(PetitMakerBridgeMessageTypes.ResetCamera, payload));
    }

    public void SendRequestSaveExport(string? reason = null, string? requestId = null)
    {
        var payload = new BppRequestSaveExportPayload { Reason = reason };
        EnqueueOrPost(PetitMakerBridgeCodec.Serialize(PetitMakerBridgeMessageTypes.RequestSaveExport, payload, requestId));
    }

    /// <summary>
    /// Requests the current edited v3 SaveFile JSON from PetitMaker and awaits <c>pm:saveExported</c>.
    /// </summary>
    public async Task<PmSaveExportedPayload> RequestSaveExportAsync(
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var tcs = new TaskCompletionSource<PmSaveExportedPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        string requestId = Guid.NewGuid().ToString("N")[..12];

        lock (_gate)
        {
            _pendingExportTcs?.TrySetCanceled();
            _pendingExportTcs = tcs;
        }

        SendRequestSaveExport("user_export", requestId);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(5));
        using var reg = linkedCts.Token.Register(() => tcs.TrySetCanceled(linkedCts.Token));

        return await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Feeds an incoming raw JSON string directly into the bridge parser (useful for tests or custom hosts).
    /// </summary>
    public void HandleIncomingJson(string rawJson)
    {
        if (!PetitMakerBridgeCodec.TryParseEnvelope(rawJson, out var envelope, out var error) || envelope is null)
        {
            _logger?.LogWarning("[PetitMakerBridge] Invalid message: {Error}", error);
            ProtocolError?.Invoke(this, error ?? "Invalid bridge message.");
            return;
        }

        switch (envelope.Type)
        {
            case PetitMakerBridgeMessageTypes.Ready:
            {
                var payload = PetitMakerBridgeCodec.DeserializePayload<PmReadyPayload>(envelope) ?? new PmReadyPayload();
                List<string> toFlush;
                IPetitMakerWebMessageTransport? transport;

                lock (_gate)
                {
                    _isReady = true;
                    LastReadyPayload = payload;
                    transport = _transport;
                    toFlush = [.. _pendingOutbound];
                    _pendingOutbound.Clear();
                }

                if (transport is not null)
                {
                    foreach (string msg in toFlush)
                        transport.PostWebMessageAsJson(msg);
                }

                _logger?.LogInformation("[PetitMakerBridge] Ready (version={Version}, edition={Edition}, mode={Mode})",
                    payload.Version, payload.Edition, payload.ViewMode);
                Ready?.Invoke(this, payload);
                break;
            }

            case PetitMakerBridgeMessageTypes.SaveExported:
            {
                var payload = PetitMakerBridgeCodec.DeserializePayload<PmSaveExportedPayload>(envelope);
                if (payload is null || string.IsNullOrWhiteSpace(payload.SaveJson))
                {
                    ProtocolError?.Invoke(this, "pm:saveExported payload missing saveJson.");
                    return;
                }

                TaskCompletionSource<PmSaveExportedPayload>? pending;
                lock (_gate)
                {
                    pending = _pendingExportTcs;
                    _pendingExportTcs = null;
                }

                pending?.TrySetResult(payload);
                SaveExported?.Invoke(this, payload);
                break;
            }

            case PetitMakerBridgeMessageTypes.MissingAssets:
            {
                var payload = PetitMakerBridgeCodec.DeserializePayload<PmMissingAssetsPayload>(envelope)
                              ?? new PmMissingAssetsPayload();

                lock (_gate)
                {
                    if (payload.Assets is not null)
                    {
                        foreach (string asset in payload.Assets)
                        {
                            if (!string.IsNullOrWhiteSpace(asset))
                                _missingAssets.Add(asset.Trim());
                        }
                    }
                    payload.TotalMissing = Math.Max(payload.TotalMissing, _missingAssets.Count);
                }

                _logger?.LogInformation("[PetitMakerBridge] Missing assets reported: count={Count}", payload.TotalMissing);
                MissingAssetsReported?.Invoke(this, payload);
                break;
            }

            case PetitMakerBridgeMessageTypes.Error:
            {
                var payload = PetitMakerBridgeCodec.DeserializePayload<PmErrorPayload>(envelope)
                              ?? new PmErrorPayload { Code = "remote_error", Message = "Unknown PetitMaker error." };

                TaskCompletionSource<PmSaveExportedPayload>? pending;
                lock (_gate)
                {
                    pending = _pendingExportTcs;
                    _pendingExportTcs = null;
                }

                pending?.TrySetException(new InvalidOperationException(payload.Message));
                _logger?.LogWarning("[PetitMakerBridge] Remote error ({Code}): {Message}", payload.Code, payload.Message);
                RemoteErrorReceived?.Invoke(this, payload);
                break;
            }

            default:
                _logger?.LogDebug("[PetitMakerBridge] Ignored unknown message type: {Type}", envelope.Type);
                break;
        }
    }

    private void OnRawMessageReceived(object? sender, string rawJson) => HandleIncomingJson(rawJson);

    private void EnqueueOrPost(string serializedJson)
    {
        IPetitMakerWebMessageTransport? transport = null;
        lock (_gate)
        {
            if (_disposed) return;

            if (_transport is not null && _isReady)
            {
                transport = _transport;
            }
            else
            {
                // Keep queue bounded if UI fires repeated toggles before ready.
                if (_pendingOutbound.Count >= 32)
                    _pendingOutbound.Dequeue();
                _pendingOutbound.Enqueue(serializedJson);
                return;
            }
        }

        transport.PostWebMessageAsJson(serializedJson);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _pendingOutbound.Clear();
        }
        Detach();
    }
}
