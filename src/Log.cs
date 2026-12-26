using System.IO;

namespace Reostat;

/// <summary>Small log beside the exe, so a display switch that went wrong can be traced afterwards.</summary>
internal static class Log
{
    private const long MaxBytes = 512 * 1024;
    private static readonly object Gate = new();
    private static readonly string FilePath = Path.Combine(AppContext.BaseDirectory, "reostat.log");

    public static void Write(string message)
    {
        lock (Gate)
        {
            try
            {
                var file = new FileInfo(FilePath);
                if (file.Exists && file.Length > MaxBytes) File.Move(FilePath, FilePath + ".old", true);
                File.AppendAllText(FilePath, $"{DateTime.Now:MM-dd HH:mm:ss.fff}  {message}{Environment.NewLine}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
