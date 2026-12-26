using System.Diagnostics;

namespace Reostat.Displays;

/// <summary>Another brightness program that keeps writing its own level makes every change here look broken.</summary>
internal static class Rival
{
    private const string TwinkleTray = "Twinkle Tray";

    public static bool Running
    {
        get
        {
            Process[] found = Process.GetProcessesByName(TwinkleTray);
            foreach (Process p in found) p.Dispose();
            return found.Length > 0;
        }
    }

    public static string Describe(int level) => Running
        ? $"{TwinkleTray} 正在把亮度改回 {level}%，退出它就能调节"
        : $"亮度被显示器或其他程序改回 {level}%";
}
