using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace CaptureZoo;

/// <summary>
/// 画面に見えないメッセージ専用ウィンドウ(HWND_MESSAGE)を1つ作り、
/// Win32 の RegisterHotKey でOSレベルのグローバルホットキーを受け取る。
/// 通常の Form を使わないのは、タスクバー/Alt+Tabに何も表示させたくないため。
/// </summary>
internal sealed class HotkeyWindow : NativeWindow, IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const int HWND_MESSAGE = -3;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private int _id;
    private Keys _key;
    private readonly uint _modifiers;
    private bool _failedBefore;
    internal bool IsRegistered {get;private set;}
    internal int LastError {get;private set;}
    internal Keys Key => _key;
    internal DateTime? RegisteredAt {get;private set;}
    internal DateTime? LastReceivedAt {get;private set;}
    internal int PressCount {get;private set;}
    internal int ReregisterCount {get;private set;}

    public event Action? HotkeyPressed;

    /// <param name="id">このプロセス内で一意なホットキーID</param>
    /// <param name="key">割り当てるキー(例: Keys.F10)</param>
    /// <param name="modifiers">MOD_ALT=1, MOD_CONTROL=2, MOD_SHIFT=4, MOD_WIN=8 の組み合わせ。0なら単独キー。</param>
    public HotkeyWindow(int id, Keys key, uint modifiers = 0)
    {
        _id = id;
        _key = key;
        _modifiers = modifiers;
        CreateHandle(new CreateParams { Parent = (IntPtr)HWND_MESSAGE });
        TryRegister();
    }

    /// <summary>
    /// 未登録なら登録を試みる。起動時に失敗したホットキーの自己回復用に、
    /// TrayApplicationContext のタイマーから定期的に呼ばれる。
    /// </summary>
    public bool TryRegister()
    {
        if (IsRegistered) return true;
        IsRegistered = RegisterHotKey(Handle, _id, _modifiers | 0x4000, (uint)_key);
        if (IsRegistered)
        {
            RegisteredAt = DateTime.Now;
            LastError = 0;
            if (_failedBefore) AppLog.Info($"RegisterHotKey recovered for {_key} (id {_id}).");
            return true;
        }
        _failedBefore = true;
        LastError = Marshal.GetLastWin32Error();
        // よくある原因: 他のアプリがすでに同じキーを登録している (1409)、
        // または対話型セッションで実行されていない (1459)。
        AppLog.Error(new InvalidOperationException(
            $"RegisterHotKey に失敗しました (Win32 error {LastError})。" +
            "他のアプリが同じキーを使っている可能性があります。"));
        return false;
    }

    /// <summary>
    /// 登録済みでも解除して登録し直す。後から設置された低レベルキーボード
    /// フックに飲まれている状態や、スリープ復帰・ロック解除後のサイレント
    /// 失効から自動復帰するための定期再登録(B対策)。
    /// </summary>
    public bool Reregister(string reason)
    {
        if (IsRegistered) UnregisterHotKey(Handle, _id);
        IsRegistered = false;
        ReregisterCount++;
        var ok = TryRegister();
        AppLog.Info($"Hotkey {_key} reregister ({reason}) #{ReregisterCount}: {(ok ? "ok" : $"FAILED error {LastError}")}, presses={PressCount}, last={(LastReceivedAt?.ToString("HH:mm:ss") ?? "never")}.");
        return ok;
    }

    public bool TryChangeKey(Keys key)
    {
        if (key < Keys.F1 || key > Keys.F12) return false;
        // 窓ごとに衝突しないID帯を使う(旧: 1<->2切替でOCR窓(id 10)が1へ移り衝突し得た)
        var nextId = _id < 100 ? _id + 100 : _id - 100;
        if (!RegisterHotKey(Handle, nextId, 0x4000, (uint)key)) return false;
        UnregisterHotKey(Handle, _id);
        _id = nextId;
        _key = key;
        IsRegistered=true;
        RegisteredAt = DateTime.Now;
        LastError = 0;
        return true;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == _id)
        {
            PressCount++;
            LastReceivedAt = DateTime.Now;
            AppLog.Info($"Hotkey {_key} received (#{PressCount}).");
            HotkeyPressed?.Invoke();
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        UnregisterHotKey(Handle, _id);
        DestroyHandle();
    }
}
