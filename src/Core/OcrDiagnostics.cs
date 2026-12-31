using System.Diagnostics;
using System.IO;

namespace WTG0.SelectionProbe.Core;

internal static class OcrDiagnostics
{
    private static readonly object Sync = new();
    internal static string? LogPath { get; set; }

    internal static void Write(string message)
    {
        Trace.WriteLine(message);
        if (LogPath is not { } path) return;
        lock (Sync)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (new FileInfo(path) is { Exists: true, Length: > 262144 })
                    File.WriteAllText(path, "");
                File.AppendAllText(path, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Diagnostics cannot prevent capture or recognition.
            }
        }
    }
}
