using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.PetitMaker;
using BetterPetitPlanet.GameTask.MapScanner;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BetterPetitPlanet.Test.MapScanner;

public sealed class PetitMakerBridgeAndAssetTests
{
    private sealed class InMemoryWebMessageTransport : IPetitMakerWebMessageTransport
    {
        public List<string> SentMessages { get; } = [];
        public bool Disposed { get; private set; }

        public event EventHandler<string>? RawMessageReceived;

        public void PostWebMessageAsJson(string json) => SentMessages.Add(json);

        public void SimulateIncoming(string json) => RawMessageReceived?.Invoke(this, json);

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public void BridgeCodec_RoundTripsOutboundAndInboundMessages()
    {
        string saveJson = PetitMakerExporter.CreateSampleFarmlandSaveJson("TestIsland");
        string outbound = PetitMakerBridgeCodec.Serialize(
            PetitMakerBridgeMessageTypes.LoadSaveFile,
            new BppLoadSaveFilePayload
            {
                SaveJson = saveJson,
                ViewMode = "3d",
                CenterCamera = true,
                Source = "unit_test",
            },
            requestId: "req-01");

        Assert.True(PetitMakerBridgeCodec.TryParseEnvelope(outbound, out var env, out var error));
        Assert.Null(error);
        Assert.NotNull(env);
        Assert.Equal(PetitMakerBridgeMessageTypes.LoadSaveFile, env!.Type);
        Assert.Equal("req-01", env.RequestId);

        var parsed = PetitMakerBridgeCodec.DeserializePayload<BppLoadSaveFilePayload>(env);
        Assert.NotNull(parsed);
        Assert.Equal(saveJson, parsed!.SaveJson);
        Assert.Equal("3d", parsed.ViewMode);
        Assert.True(parsed.CenterCamera);
        Assert.Equal("unit_test", parsed.Source);
    }

    [Fact]
    public async Task Bridge_QueuesMessagesBeforeReady_FlushesInOrder_AndHandlesExportRoundTrip()
    {
        using var bridge = new BppPetitMakerBridge();
        var transport = new InMemoryWebMessageTransport();
        bridge.Attach(transport);

        PmReadyPayload? readyEvent = null;
        PmMissingAssetsPayload? missingEvent = null;
        bridge.Ready += (_, p) => readyEvent = p;
        bridge.MissingAssetsReported += (_, p) => missingEvent = p;

        string sampleJson = PetitMakerExporter.CreateSampleFarmlandSaveJson();
        bridge.SendSetTheme(isDark: false);
        bridge.SendSetViewMode("3D 网格", new BppLayerVisibilityOptions { Elevation = true, Farmland = true });
        bridge.SendLoadSaveFile(sampleJson, "3d");

        // Messages must be buffered until pm:ready arrives.
        Assert.Empty(transport.SentMessages);
        Assert.False(bridge.IsReady);

        // Simulate pm:ready from PetitMaker.
        string readyJson = PetitMakerBridgeCodec.Serialize(
            PetitMakerBridgeMessageTypes.Ready,
            new PmReadyPayload { Version = "2.2.1219", Edition = "lite", ViewMode = "2d" });
        transport.SimulateIncoming(readyJson);

        Assert.True(bridge.IsReady);
        Assert.NotNull(readyEvent);
        Assert.Equal("2.2.1219", readyEvent!.Version);
        Assert.Equal(3, transport.SentMessages.Count);

        Assert.Equal(PetitMakerBridgeMessageTypes.SetTheme, JObject.Parse(transport.SentMessages[0]).Value<string>("type"));
        Assert.Equal(PetitMakerBridgeMessageTypes.SetViewMode, JObject.Parse(transport.SentMessages[1]).Value<string>("type"));
        Assert.Equal(PetitMakerBridgeMessageTypes.LoadSaveFile, JObject.Parse(transport.SentMessages[2]).Value<string>("type"));

        // Simulate missing assets report (non-blocking).
        string missingJson = PetitMakerBridgeCodec.Serialize(
            PetitMakerBridgeMessageTypes.MissingAssets,
            new PmMissingAssetsPayload
            {
                Assets = ["icons/path-tilled-soil.png", "surfaces/path-tilled-soil.webp", "icons/path-tilled-soil.png"],
                TotalMissing = 2,
                FallbackActive = true,
            });
        transport.SimulateIncoming(missingJson);

        Assert.NotNull(missingEvent);
        Assert.Equal(2, bridge.MissingAssets.Count);

        // Verify RequestSaveExportAsync round-trip.
        var exportTask = bridge.RequestSaveExportAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(4, transport.SentMessages.Count);
        Assert.Equal(PetitMakerBridgeMessageTypes.RequestSaveExport, JObject.Parse(transport.SentMessages[3]).Value<string>("type"));

        string exportedJson = PetitMakerBridgeCodec.Serialize(
            PetitMakerBridgeMessageTypes.SaveExported,
            new PmSaveExportedPayload
            {
                SaveJson = sampleJson,
                TemplateId = "custom-test",
                PlanetName = "Edited Island",
                Version = 3,
                ObjectCount = 42,
            });
        transport.SimulateIncoming(exportedJson);

        var exported = await exportTask;
        Assert.Equal("Edited Island", exported.PlanetName);
        Assert.Equal(42, exported.ObjectCount);
        Assert.Equal(sampleJson, exported.SaveJson);
    }

    [Fact]
    public void Bridge_MalformedIncomingJson_RaisesProtocolErrorWithoutThrowing()
    {
        using var bridge = new BppPetitMakerBridge();
        string? capturedError = null;
        bridge.ProtocolError += (_, err) => capturedError = err;

        bridge.HandleIncomingJson("{not-valid-json");
        Assert.NotNull(capturedError);
        Assert.Contains("Malformed", capturedError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AssetResolver_ResolvesPathsInspectsAvailability_AndBlocksTraversal()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "bpp_pm_asset_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);

        try
        {
            var resolver = new PetitMakerAssetResolver(tempRoot, _ => null);

            // Initially neither dist nor assets exist.
            var initial = resolver.Inspect();
            Assert.False(initial.IsDistReady);
            Assert.Equal(PetitMakerAssetAvailability.Missing, initial.AssetsAvailability);
            Assert.Equal(0, initial.AssetFileCount);

            // Create dist/index.html and empty assets dir.
            Directory.CreateDirectory(resolver.GetDistDirectory());
            File.WriteAllText(Path.Combine(resolver.GetDistDirectory(), "index.html"), "<!doctype html>");
            Directory.CreateDirectory(resolver.GetAssetsDirectory());

            var afterDist = resolver.Inspect();
            Assert.True(afterDist.IsDistReady);
            Assert.Equal(PetitMakerAssetAvailability.Empty, afterDist.AssetsAvailability);

            // Drop a real texture asset and verify automatic detection.
            string surfacesDir = Path.Combine(resolver.GetAssetsDirectory(), "surfaces");
            Directory.CreateDirectory(surfacesDir);
            File.WriteAllBytes(Path.Combine(surfacesDir, "path-tilled-soil.webp"), [0x52, 0x49, 0x46, 0x46]);

            var afterAsset = resolver.Inspect();
            Assert.Equal(PetitMakerAssetAvailability.Available, afterAsset.AssetsAvailability);
            Assert.Equal(1, afterAsset.AssetFileCount);

            // Safe relative resolution & virtual host URL.
            string? resolvedFile = resolver.TryResolveAssetFile("surfaces/path-tilled-soil.webp");
            Assert.NotNull(resolvedFile);
            Assert.True(File.Exists(resolvedFile));
            Assert.Equal(
                "https://petitmaker-assets.local/surfaces/path-tilled-soil.webp",
                resolver.TryBuildAssetUrl("surfaces/path-tilled-soil.webp"));

            // Traversal and absolute paths must be rejected.
            Assert.Null(resolver.TryResolveAssetFile("../secret.json"));
            Assert.Null(resolver.TryResolveAssetFile("surfaces/../../secret.json"));
            Assert.Null(resolver.TryResolveAssetFile("C:\\Windows\\system.ini"));
            Assert.Null(resolver.TryBuildAssetUrl("https://evil.example/a.png"));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void HostConfiguration_ResolvesOfflineVirtualHostAndDevFallback()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "bpp_pm_host_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);

        try
        {
            var resolver = new PetitMakerAssetResolver(tempRoot, _ => null);

            // Missing dist -> Unavailable
            var missing = PetitMakerHostConfiguration.ResolveLaunchTarget(resolver, preferDevServer: false, _ => null);
            Assert.Equal(PetitMakerHostLaunchMode.Unavailable, missing.Mode);
            Assert.Null(missing.EntryUri);

            // Explicit dev mode -> localhost:5173
            var dev = PetitMakerHostConfiguration.ResolveLaunchTarget(resolver, preferDevServer: true, _ => null);
            Assert.Equal(PetitMakerHostLaunchMode.DevServer, dev.Mode);
            Assert.NotNull(dev.EntryUri);
            Assert.StartsWith("http://localhost:5173", dev.EntryUri!.AbsoluteUri);
            Assert.Contains("embed=bpp", dev.EntryUri.Query);

            // Build dist/index.html -> Offline virtual host
            Directory.CreateDirectory(resolver.GetDistDirectory());
            File.WriteAllText(Path.Combine(resolver.GetDistDirectory(), "index.html"), "<html></html>");

            var offline = PetitMakerHostConfiguration.ResolveLaunchTarget(resolver, preferDevServer: false, _ => null);
            Assert.Equal(PetitMakerHostLaunchMode.OfflineVirtualHost, offline.Mode);
            Assert.NotNull(offline.EntryUri);
            Assert.Equal("petitmaker.local", offline.EntryUri!.Host);
            Assert.Contains("embed=bpp", offline.EntryUri.Query);

            // Env override takes precedence over offline dist
            var envDev = PetitMakerHostConfiguration.ResolveLaunchTarget(
                resolver,
                preferDevServer: false,
                key => key == PetitMakerHostConfiguration.DevUrlEnvVar ? "http://127.0.0.1:5173" : null);
            Assert.Equal(PetitMakerHostLaunchMode.DevServer, envDev.Mode);
            Assert.Equal("127.0.0.1", envDev.EntryUri!.Host);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void PetitMakerExporter_SampleFarmlandSaveAndValidation_MatchV3Contract()
    {
        string json = PetitMakerExporter.CreateSampleFarmlandSaveJson("Farmland42");

        Assert.True(PetitMakerExporter.TryValidateSaveFileJson(json, out var summary, out var error));
        Assert.Null(error);
        Assert.NotNull(summary);
        Assert.Equal(3, summary!.Version);
        Assert.Equal("Farmland42", summary.PlanetName);
        Assert.Equal(32, summary.Width);
        Assert.Equal(32, summary.Height);
        Assert.Equal(42, summary.FarmlandCount);
        Assert.Equal(42, summary.ObjectCount);
        Assert.StartsWith("custom-", summary.TemplateId);

        // Reject invalid version
        Assert.False(PetitMakerExporter.TryValidateSaveFileJson("{\"version\":2,\"templateId\":\"x\",\"cells\":\"_\",\"objects\":[]}", out _, out var verErr));
        Assert.NotNull(verErr);
    }

    [Fact]
    public void HostService_FindsLatestValidScanSaveAndPersistsExports()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "bpp_pm_svc_test_" + Guid.NewGuid().ToString("N")[..8]);
        string scanDir = Path.Combine(tempRoot, "data", "map_scanner", "output");
        Directory.CreateDirectory(scanDir);

        try
        {
            var svc = new PetitMakerHostService(baseDirectory: tempRoot);
            Assert.False(svc.TryLoadLatestScanSave().Found);

            string sampleJson = PetitMakerExporter.CreateSampleFarmlandSaveJson("LatestScan");
            string scanFile = Path.Combine(scanDir, "petitmaker_save_v3.json");
            File.WriteAllText(scanFile, sampleJson);

            var loaded = svc.TryLoadLatestScanSave();
            Assert.True(loaded.Found);
            Assert.Equal(scanFile, loaded.FilePath);
            Assert.Equal("LatestScan", loaded.Summary?.PlanetName);

            string exportedPath = svc.SaveExportedJson(sampleJson);
            Assert.True(File.Exists(exportedPath));
            Assert.True(PetitMakerExporter.TryValidateSaveFileJson(File.ReadAllText(exportedPath), out _, out _));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }
}
