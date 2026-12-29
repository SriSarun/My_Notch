namespace MyNotch;

using System.Reflection;
using System.Text.Json;

/// <summary>
/// Startup trace written by the app itself to %LOCALAPPDATA%\MyNotch\logs\startup.log (the same
/// file the logon wrapper and the publish/update scripts append to), so the launched exe path,
/// build/version stamp and the result of the initial settings/events/holidays load are recorded
/// for every boot. Failures here never affect the app.
/// </summary>
static class StartupDiagnostics
{
    static string LogDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyNotch", "logs");
    static string LogPath => Path.Combine(LogDirectory, "startup.log");
    static string VersionPath => Path.Combine(
        Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? AppContext.BaseDirectory, "version.json");

    public static string AppVersion =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    public static void Log(string message)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  [app] {message}";
        try
        {
            Directory.CreateDirectory(LogDirectory);
            if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 200 * 1024)
            {
                string[] keep = File.ReadAllLines(LogPath);
                int skip = Math.Max(0, keep.Length - 400);
                File.WriteAllLines(LogPath, keep.Skip(skip));
            }
            File.AppendAllText(LogPath, line + Environment.NewLine, new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Trace.TraceError($"Could not write startup log: {ex}");
        }
    }

    /// <summary>Reads the build stamp written next to the exe by publish-mynotch.ps1 / update-mynotch.ps1.</summary>
    public static (string Version, string BuiltUtc) ReadBuildStamp()
    {
        try
        {
            if (File.Exists(VersionPath))
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(VersionPath));
                string version = doc.RootElement.TryGetProperty("version", out JsonElement v) ? v.GetString() ?? "" : "";
                string built = doc.RootElement.TryGetProperty("builtUtc", out JsonElement b) ? b.GetString() ?? ""
                    : doc.RootElement.TryGetProperty("updatedUtc", out JsonElement u) ? u.GetString() ?? "" : "";
                if (version.Length > 0) return (version, built);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            Trace.TraceError($"Could not read version.json: {ex}");
        }
        return ("unknown", "");
    }

    public static void LogStartup()
    {
        string? exe = Environment.ProcessPath;
        (string version, string built) = ReadBuildStamp();
        string exeWrite = "";
        try
        {
            if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
                exeWrite = File.GetLastWriteTimeUtc(exe).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.TraceError(ex.Message); }

        Log($"----- MyNotch app startup (pid {Environment.ProcessId}, user {Environment.UserName}) -----");
        Log($"ExePath=\"{exe}\"");
        Log($"AssemblyVersion={AppVersion} BuildVersion=\"{version}\" BuiltUtc=\"{built}\" ExeWriteUtc=\"{exeWrite}\"");
        Log($"BaseDirectory=\"{AppContext.BaseDirectory}\"");
    }
}
