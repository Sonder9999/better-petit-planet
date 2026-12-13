using System;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;

namespace BetterPetitPlanet.Core.ChildSession;

internal sealed class MouseCursorCapture : IDisposable
{
    private bool _locked;

    public MouseCursorCapture(Rectangle bounds)
    {
        if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
            throw new InvalidOperationException("分身画面不可见");
        // A single pixel prevents RDP from also translating absolute cursor movement.
        int x = bounds.Left + bounds.Width / 2, y = bounds.Top + bounds.Height / 2;
        var center = new Rect(x, y, x + 1, y + 1);
        if (!ClipCursor(ref center)) throw new Win32Exception(Marshal.GetLastWin32Error());
        _locked = true;
        System.Windows.Forms.Cursor.Hide();
    }

    public void Dispose()
    {
        if (!_locked) return;
        _locked = false;
        if (!ReleaseClip(0)) Serilog.Log.Error("释放鼠标失败 (Win32={Code})", Marshal.GetLastWin32Error());
        System.Windows.Forms.Cursor.Show();
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Rect(int Left, int Top, int Right, int Bottom);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ClipCursor(ref Rect rect);
    [DllImport("user32.dll", EntryPoint = "ClipCursor", SetLastError = true)]
    private static extern bool ReleaseClip(nint empty);
}
