using System;
using System.Drawing;
using System.Threading.Tasks;
using BetterPetitPlanet.Core.Config;
using Vanara.PInvoke;

namespace BetterPetitPlanet.GameTask.Music.Service;

public sealed partial class KeyInputTransports : IMusicInputTransport
{
    private readonly InstrumentCoordinateService _coordinateService;
    private readonly IConfigService? _configService;
    private readonly IMusicKeyboardNative _keyboardNative;

    public KeyInputTransports(InstrumentCoordinateService? coordinateService = null, IConfigService? configService = null,
        IMusicKeyboardNative? keyboardNative = null)
    {
        _coordinateService = coordinateService ?? new InstrumentCoordinateService();
        _configService = configService;
        _keyboardNative = keyboardNative ?? new MusicKeyboardNative(new InputOwner("MusicPlayback"));
    }

    public int ReleaseOwnedKeys() => _keyboardNative.ReleaseOwnedKeys() + HardwareInputSimulator.ReleaseOwnedKeys(_mouseOwner);
    public InputLeaseReceipt? GetReceipt(long leaseId) => _keyboardNative.GetReceipt(leaseId) ?? HardwareInputSimulator.GetReceipt(_mouseOwner, leaseId);
    public void AcknowledgeReceipt(long leaseId)
    { _keyboardNative.AcknowledgeReceipt(leaseId); HardwareInputSimulator.AcknowledgeReceipt(_mouseOwner, leaseId); }
    public void RestartRelease(long leaseId)
    { _keyboardNative.RestartRelease(leaseId); HardwareInputSimulator.RestartRelease(_mouseOwner, leaseId); }
    public void ConfigureReleasePolicy(MusicPlaybackOptions options)
    {
        _keyboardNative.ConfigureReleasePolicy(options);
        HardwareInputSimulator.ConfigureReleasePolicy(_mouseOwner, options.ReleaseRetryAttempts, options.ReleaseRetryIntervalMs);
    }
    public void FreezeAdmission() { _keyboardNative.FreezeAdmission(); _mouseOwner.CloseAdmission(); }

    public void SendKey(string keyName, int holdDurationMs, IntPtr targetHwnd, MusicInputMode inputMode)
    {
        if (string.IsNullOrWhiteSpace(keyName))
        {
            return;
        }

        if (inputMode == MusicInputMode.Mouse && targetHwnd != IntPtr.Zero)
        {
            User32.GetClientRect(targetHwnd, out var clientRect);
            int cw = clientRect.Width;
            int ch = clientRect.Height;

            if (_coordinateService.TryGetNoteCoordinate(keyName, cw, ch, out int cx, out int cy))
            {
                bool restoreMouse = _configService?.Config.Music.RestoreMouseAfterClick ?? false;
                _ = SendMouseClickAsync(targetHwnd, cx, cy, holdDurationMs, restoreMouse);
                return;
            }
        }

        // 默认与回退：前台 SendInput 键盘按键
        _ = HardwareInputSimulator.SendKeyPressAsync(keyName, holdDurationMs);
    }

    /// <summary>
    /// 发送鼠标音符点击：将光标移动至目标音符并点击。
    /// 若 restoreMouse 为 true，则在点击后将光标瞬移回原位；若为 false（默认），光标停留在游戏内连续演奏。
    /// </summary>
    public static async Task SendMouseClickAsync(IntPtr targetHwnd, int clientX, int clientY, int holdDurationMs, bool restoreMouse)
    {
        var owner = new InputOwner("LegacyMouseClick");
        var route = CreateMouseSender(targetHwnd, clientX, clientY, restoreMouse);
        if (route == null) return;
        var down = HardwareInputSimulator.SubmitRoutedBatch(owner, [new(0, 1, true, Device: "mouse")], route.Value.Sender, route.Value.Route);
        if (down.SubmittedCount != 1) return;
        long lease = down.Receipts![0].LeaseId;
        try { await Task.Delay(Math.Max(holdDurationMs, 40)).ConfigureAwait(false); }
        finally
        {
            HardwareInputSimulator.SubmitRoutedBatch(owner, [new(0, 1, false, LeaseId: lease, Device: "mouse")], route.Value.Sender, route.Value.Route);
            HardwareInputSimulator.RetireOwner(owner);
        }
    }
}
