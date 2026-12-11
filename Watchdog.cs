using System.Diagnostics;

namespace CaptureZoo;

// Self-watchdog: the main instance spawns a child copy of itself with
// --watchdog <pid>. The child polls the main process every 15 seconds and
// restarts it when it disappears or stops responding. A deliberate tray
// Exit writes a stop flag so the watchdog exits without restarting.
internal static class Watchdog
{
    private static string DirectoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CaptureZoo");
    private static string LogPath => Path.Combine(DirectoryPath, "watchdog.log");
    private static string StopFlagPath => Path.Combine(DirectoryPath, "watchdog-stop.txt");

    private static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch { }
    }

    internal static void Start()
    {
        try
        {
            if (File.Exists(StopFlagPath)) File.Delete(StopFlagPath);
            var exe = Environment.ProcessPath;
            if (exe is null) return;
            Process.Start(new ProcessStartInfo(exe, $"--watchdog {Environment.ProcessId}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            Log($"watchdog started for pid {Environment.ProcessId}");
        }
        catch (Exception error)
        {
            AppLog.Error(error);
        }
    }

    internal static void RequestStop()
    {
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            File.WriteAllText(StopFlagPath, Environment.ProcessId.ToString());
        }
        catch { }
    }

    private static bool StopRequested(int pid)
    {
        try
        {
            return File.Exists(StopFlagPath)
                && File.ReadAllText(StopFlagPath).Trim() == pid.ToString();
        }
        catch { return false; }
    }

    private static void Restart(string reason)
    {
        Log($"restarting Capture: {reason}");
        try
        {
            var exe = Environment.ProcessPath;
            if (exe is not null) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            Log($"restart failed: {error.Message}");
        }
    }

    internal static void Run(int pid)
    {
        Log($"watchdog watching pid {pid}");
        var notResponding = 0;
        while (true)
        {
            Thread.Sleep(15000);
            if (StopRequested(pid))
            {
                try { File.Delete(StopFlagPath); } catch { }
                Log($"watchdog stop requested for pid {pid}, exiting");
                return;
            }
            Process? process;
            try { process = Process.GetProcessById(pid); }
            catch { process = null; }
            if (process is null || process.HasExited)
            {
                Restart($"pid {pid} exited");
                return;
            }
            bool responding;
            try { responding = process.Responding; }
            catch { responding = true; }
            if (responding)
            {
                notResponding = 0;
                continue;
            }
            notResponding++;
            Log($"pid {pid} not responding ({notResponding})");
            if (notResponding < 2) continue;
            try { process.Kill(); process.WaitForExit(5000); } catch { }
            Restart($"pid {pid} hung");
            return;
        }
    }
}
