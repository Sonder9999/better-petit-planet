using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System;
using System.Text;
using BetterPetitPlanet.Core.Config;
using System.Windows.Forms;
using Microsoft.Win32;

namespace BetterPetitPlanet.Core.ChildSession;

[ComVisible(true)]
[Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6")]
[InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IMsTscAxEventsSink
{
    [DispId(1)]
    void OnConnecting();

    [DispId(2)]
    void OnConnected();

    [DispId(3)]
    void OnLoginComplete();

    [DispId(4)]
    void OnDisconnected(int reason);

    [DispId(10)]
    void OnFatalError(int errorCode);

    [DispId(11)]
    void OnWarning(int warningCode);

    [DispId(22)]
    void OnLogonError(int errorCode);

    [DispId(27)]
    void OnStatusInfo(uint statusCode);

    [DispId(28)]
    void OnServiceMessageReceived([MarshalAs(UnmanagedType.BStr)] string message);
}

internal sealed class RdpActiveXHost : AxHost
{
    private static readonly Guid EventsInterfaceId = new("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6");
    private static readonly string[] ProgIds =
    [
        "MsTscAx.MsRdpClient10NotSafeForScripting",
        "MsTscAx.MsRdpClient9NotSafeForScripting",
        "MsTscAx.MsRdpClient8NotSafeForScripting"
    ];

    private static readonly string[] ClassIds =
    [
        "A0C63C30-F08D-4AB4-907C-34905D770C7D",
        "8B918B82-7985-4C24-89DF-C33AD2BBFBCD",
        "A3BC03A0-041D-42E3-AD22-882B7865C9C5"
    ];

    private IConnectionPoint? eventConnectionPoint;
    private int eventCookie;
    private bool eventsAttached;
    private RdpEventSink? eventSink;

    public RdpActiveXHost() : base(ResolveControlClassId())
    {
        Dock = DockStyle.Fill;
    }

    public event EventHandler<RdpActiveXEventArgs>? DiagnosticEvent;

    public int ConnectedState => IsHandleCreated && GetOcx() is { } control
        ? Convert.ToInt32(GetProperty(control, "Connected")) : 0;

    public void SetWatchMode(bool watch)
    {
        if (!IsHandleCreated) return;
        EnableWindow(Handle, !watch);
        var input = FindInputWindow();
        if (input != 0) EnableWindow(input, !watch);
    }

    public bool FocusInput()
    {
        var input = FindInputWindow();
        if (input == 0) return Focus();
        SetFocus(input);
        return GetFocus() == input;
    }

    private nint FindInputWindow()
    {
        nint input = 0;
        EnumChildWindows(Handle, (window, _) =>
        {
            var title = new StringBuilder(64);
            GetWindowText(window, title, title.Capacity);
            if (title.ToString() != "Input Capture Window") return true;
            input = window;
            return false;
        }, 0);
        return input;
    }

    private delegate bool EnumCallback(nint hwnd, nint data);
    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(nint hwnd, EnumCallback callback, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint hwnd, StringBuilder buffer, int length);
    [DllImport("user32.dll")]
    private static extern bool EnableWindow(nint hwnd, bool enabled);
    [DllImport("user32.dll")]
    private static extern nint SetFocus(nint hwnd);
    [DllImport("user32.dll")]
    private static extern nint GetFocus();

    public void ConnectToChildSession(ChildSessionConfig config)
    {
        CreateControl();
        var control = GetOcx() ?? throw new InvalidOperationException("RDP 控件尚未初始化。");
        AttachEvents(control);
        if (control is not IMsRdpExtendedSettings extendedSettings)
            throw new InvalidOperationException("当前 RDP 控件不支持 Windows 子会话。");

        SetProperty(control, "Server", "localhost");
        SetProperty(control, "DesktopWidth", Math.Clamp(config.DesktopWidth, 640, 8192));
        SetProperty(control, "DesktopHeight", Math.Clamp(config.DesktopHeight, 480, 8192));
        SetProperty(control, "ColorDepth", 32);

        var secured = GetProperty(control, "SecuredSettings2")
            ?? throw new InvalidOperationException("RDP 未返回 SecuredSettings2");
        try
        {
            // Keep RDP audio redirected to this process and mute via WASAPI so toggling mute never reconnects.
            SetProperty(secured, "AudioRedirectionMode", 0);
            SetProperty(secured, "KeyboardHookMode", config.SendSystemShortcutsToRemote ? 1 : 0);
        }
        finally { Marshal.ReleaseComObject(secured); }

        var advanced = GetProperty(control, "AdvancedSettings7")
            ?? throw new InvalidOperationException("RDP 未返回 AdvancedSettings7");
        try
        {
            SetProperty(advanced, "RDPPort", ChildSessionRuntime.GetConfiguredRdpPort());
            SetProperty(advanced, "EnableCredSspSupport", true);
            SetProperty(advanced, "SmartSizing", config.SmartSizingEnabled);
            SetProperty(advanced, "RedirectClipboard", false);
        }
        finally { Marshal.ReleaseComObject(advanced); }

        SetWatchMode(config.WatchModeEnabled);
        object enableChildSession = true;
        extendedSettings.SetProperty("ConnectToChildSession", ref enableChildSession);
        Invoke(control, "Connect");
    }

    public void Disconnect()
    {
        var control = GetOcx();
        if (control is null)
            return;
        if (ConnectedState != 0)
            Invoke(control, "Disconnect");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            DetachEvents();
        base.Dispose(disposing);
    }

    private void AttachEvents(object control)
    {
        if (eventsAttached)
            return;

        if (control is not IConnectionPointContainer connectionPointContainer)
            throw new InvalidOperationException("RDP 控件不支持连接事件通知。");

        var interfaceId = EventsInterfaceId;
        IConnectionPoint? connectionPoint;
        try
        {
            connectionPointContainer.FindConnectionPoint(ref interfaceId, out connectionPoint);
        }
        catch (COMException error)
        {
            throw CreateEventConnectionException("查找事件接口", error);
        }

        if (connectionPoint is null)
            throw new InvalidOperationException("RDP 控件未提供连接事件接口。");

        var sink = new RdpEventSink(this);
        int cookie;
        try
        {
            connectionPoint.Advise(sink, out cookie);
        }
        catch (COMException error)
        {
            Marshal.ReleaseComObject(connectionPoint);
            throw CreateEventConnectionException("注册事件接收器", error);
        }

        eventConnectionPoint = connectionPoint;
        eventSink = sink;
        eventCookie = cookie;
        eventsAttached = true;
    }

    private static InvalidOperationException CreateEventConnectionException(
        string stage,
        COMException error) =>
        new($"RDP ActiveX 在{stage}时失败：{error.Message} (HRESULT=0x{unchecked((uint)error.ErrorCode):X8})", error);

    private void DetachEvents()
    {
        var connectionPoint = eventConnectionPoint;
        var cookie = eventCookie;
        var wasAttached = eventsAttached;
        eventConnectionPoint = null;
        eventSink = null;
        eventCookie = 0;
        eventsAttached = false;
        if (connectionPoint is null || !wasAttached)
            return;

        try
        {
            connectionPoint.Unadvise(cookie);
        }
        catch (COMException ex) { Serilog.Log.Debug(ex, "RDP 事件已断开"); }
        finally { Marshal.ReleaseComObject(connectionPoint); }
    }

    private void OnDisconnected(int reason)
    {
        var control = GetOcx();
        var description = control is null ? null : GetDisconnectDescription(control, reason);
        PublishEvent("OnDisconnected", FormatCode(reason), description, isTerminalFailure: true);
    }

    private void OnFatalError(int errorCode) =>
        PublishEvent("OnFatalError", FormatCode(errorCode), null, isTerminalFailure: true);

    private void OnStatusInfo(uint statusCode)
    {
        var control = GetOcx();
        var description = control is null ? null : GetStatusText(control, statusCode);
        PublishEvent("OnStatusInfo", FormatCode(statusCode), description, isTerminalFailure: false);
    }

    private void OnLogonError(int errorCode)
    {
        var (description, isTerminalFailure) = DescribeLogonError(errorCode);
        PublishEvent("OnLogonError", FormatCode(errorCode), description, isTerminalFailure);
    }

    private void OnWarning(int warningCode) =>
        PublishEvent("OnWarning", FormatCode(warningCode), null, isTerminalFailure: false);

    private void OnServiceMessageReceived(string message) =>
        PublishEvent("OnServiceMessageReceived", null, message, isTerminalFailure: false);

    private void PublishEvent(string name, string? code, string? description, bool isTerminalFailure) =>
        DiagnosticEvent?.Invoke(this, new RdpActiveXEventArgs(name, code, description, isTerminalFailure));

    private static string? GetDisconnectDescription(object control, int reason)
    {
        uint extendedReason = 0;
        try
        {
            extendedReason = Convert.ToUInt32(GetProperty(control, "ExtendedDisconnectReason"));
        }
        catch (Exception ex) { Serilog.Log.Debug(ex, "读取 RDP 断开详情失败"); }

        if (reason == 2 && extendedReason == 0)
            return "远端用户请求断开连接（RDP 断开原因代码，不是 Win32 错误）";

        try
        {
            var description = control.GetType().InvokeMember(
                "GetErrorDescription",
                BindingFlags.InvokeMethod,
                null,
                control,
                [reason, unchecked((int)extendedReason)]) as string;
            if (!string.IsNullOrWhiteSpace(description))
                return $"{description} (ExtendedDisconnectReason={extendedReason})";
        }
        catch (Exception ex) { Serilog.Log.Debug(ex, "读取 RDP 断开详情失败"); }

        return extendedReason == 0 ? null : $"ExtendedDisconnectReason={extendedReason}";
    }

    private static (string? Description, bool IsTerminalFailure) DescribeLogonError(int errorCode)
    {
        var description = errorCode switch
        {
            -7 => "Windows 正在显示“断开连接被拒绝”提示。",
            -6 => "Windows 正在显示“没有登录权限”提示。",
            -5 => "Windows 正在显示会话冲突提示。",
            -4 => "Windows 正在显示重新连接提示。",
            -3 => "Windows 正在结束登录。",
            -2 => "Windows 正在继续登录。",
            -1 => "用户访问被拒绝。",
            0 => "登录凭据无效。",
            1 => "密码已过期，需要更新。",
            2 => "登录或登录后发生错误。",
            3 => "远程桌面客户端正在显示登录提示。",
            unchecked((int)0xC000006E) => "用户帐户受到限制。",
            unchecked((int)0xC000006D) => "用户名或身份验证信息无效。",
            unchecked((int)0xC0000224) => "密码已过期，需要更新。",
            _ => null
        };
        var isTerminalFailure = errorCode is not (-2 or -4 or -5 or -6 or -7 or 3);
        return (description, isTerminalFailure);
    }

    private static string FormatCode(int code) =>
        $"{code} (0x{unchecked((uint)code):X8})";

    private static string FormatCode(uint code) =>
        $"{code} (0x{code:X8})";

    private static string? GetStatusText(object control, uint statusCode)
    {
        try
        {
            return control.GetType().InvokeMember(
                "GetStatusText",
                BindingFlags.InvokeMethod,
                null,
                control,
                [unchecked((int)statusCode)]) as string;
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "读取 RDP 状态失败");
            return null;
        }
    }

    private static string ResolveControlClassId()
    {
        foreach (var progId in ProgIds)
        {
            var controlType = Type.GetTypeFromProgID(progId);
            if (controlType is not null)
                return controlType.GUID.ToString("B");
        }

        foreach (var classId in ClassIds)
        {
            using var classKey = Registry.ClassesRoot.OpenSubKey($@"CLSID\{{{classId}}}");
            using var controlKey = classKey?.OpenSubKey("Control");
            using var serverKey = classKey?.OpenSubKey("InprocServer32");
            if (controlKey is not null &&
                serverKey?.GetValue(null) is string serverPath &&
                File.Exists(serverPath))
            {
                return $"{{{classId}}}";
            }
        }

        throw new InvalidOperationException("未找到 Microsoft Remote Desktop ActiveX 控件。");
    }

    private static object? GetProperty(object control, string name) =>
        control.GetType().InvokeMember(name, BindingFlags.GetProperty, null, control, null);

    private static void SetProperty(object control, string name, object value) =>
        control.GetType().InvokeMember(name, BindingFlags.SetProperty, null, control, [value]);

    private static void Invoke(object control, string name) =>
        control.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, control, null);

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    private sealed class RdpEventSink(RdpActiveXHost host) : IMsTscAxEventsSink
    {
        public void OnConnecting() =>
            host.PublishEvent("OnConnecting", null, null, isTerminalFailure: false);

        public void OnConnected() =>
            host.PublishEvent("OnConnected", null, null, isTerminalFailure: false);

        public void OnLoginComplete() =>
            host.PublishEvent("OnLoginComplete", null, null, isTerminalFailure: false);

        public void OnDisconnected(int reason) => host.OnDisconnected(reason);

        public void OnFatalError(int errorCode) => host.OnFatalError(errorCode);

        public void OnWarning(int warningCode) => host.OnWarning(warningCode);

        public void OnStatusInfo(uint statusCode) => host.OnStatusInfo(statusCode);

        public void OnLogonError(int errorCode) => host.OnLogonError(errorCode);

        public void OnServiceMessageReceived(string message) =>
            host.OnServiceMessageReceived(message);
    }

    [ComImport]
    [Guid("302D8188-0052-4807-806A-362B628F9AC5")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMsRdpExtendedSettings
    {
        void SetProperty(
            [In, MarshalAs(UnmanagedType.BStr)] string name,
            [In, MarshalAs(UnmanagedType.Struct)] ref object value);

        [return: MarshalAs(UnmanagedType.Struct)]
        object GetProperty([In, MarshalAs(UnmanagedType.BStr)] string name);
    }
}

internal sealed class RdpActiveXEventArgs(
    string name,
    string? code,
    string? description,
    bool isTerminalFailure) : EventArgs
{
    public string Name { get; } = name;

    public string? Code { get; } = code;

    public bool IsTerminalFailure { get; } = isTerminalFailure;

    public string ToDiagnosticText()
    {
        var codeText = Code is null ? "" : $" code={Code}";
        var descriptionText = string.IsNullOrWhiteSpace(description) ? "" : $"：{description}";
        return $"{Name}{codeText}{descriptionText}";
    }
}
