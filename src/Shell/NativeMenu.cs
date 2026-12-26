using System.Runtime.InteropServices;
using static Reostat.Shell.ShellNative;

namespace Reostat.Shell;

internal sealed class NativeMenu
{
    // Windows offers dark menus to desktop programs only through these two unnamed functions.
    [DllImport("uxtheme.dll", EntryPoint = "#135")] private static extern int SetPreferredAppMode(int mode);
    [DllImport("uxtheme.dll", EntryPoint = "#136")] private static extern void FlushMenuThemes();

    public static void UseDark()
    {
        const int forceDark = 2;
        try
        {
            SetPreferredAppMode(forceDark);
            FlushMenuThemes();
        }
        catch (EntryPointNotFoundException) { }
    }

    private readonly IntPtr _menu = CreatePopupMenu();
    private readonly List<Action> _actions = new();

    public bool IsEmpty => _actions.Count == 0;

    public void Add(string text, bool ticked, Action action)
    {
        _actions.Add(action);
        AppendMenu(_menu, MF_STRING | (ticked ? MF_CHECKED : 0), (UIntPtr)(uint)_actions.Count, text.Replace("&", "&&"));
    }

    public void AddSeparator() => AppendMenu(_menu, MF_SEPARATOR, 0, null);

    public void Show(IntPtr owner, int x, int y)
    {
        // Without foreground focus the menu would stay open when the user clicks elsewhere.
        SetForegroundWindow(owner);
        int chosen = TrackPopupMenuEx(_menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, x, y, owner, IntPtr.Zero);
        PostMessage(owner, WM_NULL, 0, 0);
        DestroyMenu(_menu);
        if (chosen > 0) _actions[chosen - 1]();
    }
}
