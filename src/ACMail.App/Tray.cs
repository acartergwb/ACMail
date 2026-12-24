using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace ACMail.App;

/// <summary>
/// The icon by the clock, and the notifications that come from it. Written against Windows
/// directly, since WPF has neither and the Windows Forms version can't show a silent one.
/// </summary>
internal sealed class Tray : IDisposable
{
    private const int Callback = 0x8001, LeftUp = 0x202, RightUp = 0x205, NotificationClicked = 0x405;
    private const uint Add = 0, Modify = 1, Delete = 2;
    private const uint HasMessage = 1, HasIcon = 2, HasTip = 4, HasInfo = 16;
    private const uint OwnPicture = 4, Silent = 16, LargePicture = 32, RespectQuietTime = 128;

    // Never shown. Windows sends clicks on the icon to it.
    private readonly HwndSource _window = new(new HwndSourceParameters("ACMail tray") { WindowStyle = 0, Width = 0, Height = 0 });
    private readonly uint _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly nint _small, _large;
    private string _tip = "ACMail";
    private bool _shown;

    public event Action? Clicked, MenuAsked, NotificationOpened;

    public Tray()
    {
        _ = ExtractIconEx(Environment.ProcessPath!, 0, out _large, out _small, 1);
        _window.AddHook(OnMessage);
    }

    public nint Handle => _window.Handle;

    public bool Visible
    {
        get => _shown;
        set
        {
            if (value == _shown) return;
            _shown = value;
            Send(value ? Add : Delete, HasMessage | HasIcon | HasTip);
        }
    }

    public string Tip { set { if (value == _tip) return; _tip = value; if (_shown) Send(Modify, HasTip); } }

    public void Notify(string title, string text, bool sound)
    {
        if (!_shown) return;
        var data = Data(HasInfo);
        data.InfoTitle = Fit(title, 63);
        data.Info = Fit(text == "" ? " " : text, 255); // Without any text Windows shows nothing.
        data.InfoFlags = OwnPicture | LargePicture | RespectQuietTime | (sound ? 0 : Silent);
        data.BalloonIcon = _large;
        ShellNotifyIcon(Modify, ref data);
    }

    private static string Fit(string text, int room) => text.Length <= room ? text : text[..(room - 3)] + "...";

    private void Send(uint what, uint parts)
    {
        var data = Data(parts);
        ShellNotifyIcon(what, ref data);
    }

    private IconData Data(uint parts) => new() { Size = Marshal.SizeOf<IconData>(), Window = _window.Handle, Id = 1, Flags = parts, CallbackMessage = Callback, Icon = _small, Tip = Fit(_tip, 127), Info = "", InfoTitle = "" };

    private nint OnMessage(nint window, int message, nint wide, nint low, ref bool handled)
    {
        // Explorer restarted, and its icons are gone.
        if (message == _taskbarCreated && _shown) Send(Add, HasMessage | HasIcon | HasTip);
        if (message != Callback) return 0;
        handled = true;
        switch ((int)low)
        {
            case LeftUp: Clicked?.Invoke(); break;
            case RightUp: MenuAsked?.Invoke(); break;
            case NotificationClicked: NotificationOpened?.Invoke(); break;
        }
        return 0;
    }

    public void Dispose()
    {
        Visible = false;
        _window.Dispose();
        DestroyIcon(_small);
        DestroyIcon(_large);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct IconData
    {
        public int Size;
        public nint Window;
        public uint Id, Flags, CallbackMessage;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Item;
        public nint BalloonIcon;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)]
    private static extern bool ShellNotifyIcon(uint message, ref IconData data);
    [DllImport("shell32.dll", EntryPoint = "ExtractIconExW", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, out nint large, out nint small, uint count);
    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);
}
