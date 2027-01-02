using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace CleanShare.Desktop;

internal sealed class ShareSettings
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "HuaweiShareIndependentLocal";

    public string DisplayName { get; set; } = DefaultDisplayName();
    public string ReceiveDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "HuaweiShareLocal");
    public bool ReceivingEnabled { get; set; } = true;
    public bool PreserveSubdirectories { get; set; } = true;
    public bool StartWithWindows { get; set; } = false;

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "HuaweiShareLocal", "settings.json");

    public static string DefaultDisplayName()
    {
        string raw = new string(ComputerName()
            .Where(c => !char.IsControl(c) && (char.IsLetterOrDigit(c) || c is '-' or '_')).ToArray());
        if (string.IsNullOrWhiteSpace(raw)) raw = "HuaweiShare-PC";
        return ClampUtf8(raw, 15);
    }

    private static string ComputerName()
    {
        try
        {
            string host = Dns.GetHostName();
            if (!string.IsNullOrWhiteSpace(host) && !host.Contains('.')) return host;
        }
        catch (SocketException) { }
        return Environment.MachineName;
    }

    public static string ClampUtf8(string input, int maxBytes)
    {
        string cleaned = new string(input.Trim().Where(c => !char.IsControl(c)).ToArray());
        if (string.IsNullOrEmpty(cleaned)) return "HuaweiShare-PC";
        var sb = new StringBuilder();
        int bytes = 0;
        foreach (Rune ch in cleaned.EnumerateRunes())
        {
            int len = ch.Utf8SequenceLength;
            if (bytes + len > maxBytes) break;
            sb.Append(ch.ToString());
            bytes += len;
        }
        return sb.Length > 0 ? sb.ToString() : "HuaweiShare-PC";
    }

    public static ShareSettings Load(string? path = null)
    {
        string target = path ?? DefaultPath;
        try
        {
            if (!File.Exists(target)) return new ShareSettings();
            var loaded = JsonSerializer.Deserialize<ShareSettings>(File.ReadAllText(target, Encoding.UTF8)) ?? new ShareSettings();
            loaded.DisplayName = ClampUtf8(loaded.DisplayName, 15);
            if (string.IsNullOrWhiteSpace(loaded.ReceiveDirectory))
                loaded.ReceiveDirectory = new ShareSettings().ReceiveDirectory;
            return loaded;
        }
        catch
        {
            return new ShareSettings();
        }
    }

    public void Save(string? path = null)
    {
        DisplayName = ClampUtf8(DisplayName, 15);
        string target = path ?? DefaultPath;
        string? dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = target + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
        }
    }

    public static void ApplyStartupRegistration(bool enabled, string exePath)
    {
        if (Environment.IsPrivilegedProcess)
        {
            // Elevated (requireAdministrator) apps are skipped by HKCU\...\Run at logon;
            // register an interactive highest-privilege logon scheduled task instead.
            using var runKey = Registry.CurrentUser.CreateSubKey(RunKeyPath);
            runKey.DeleteValue(RunValueName, throwOnMissingValue: false);
            string args = enabled
                ? $"/Create /F /TN \"{RunValueName}\" /SC ONLOGON /RL HIGHEST /TR \"\\\"{exePath}\\\" --tray\""
                : $"/Delete /F /TN \"{RunValueName}\"";
            RunSchtasks(args);
            return;
        }
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
        if (enabled)
            key.SetValue(RunValueName, $"\"{exePath}\" --tray");
        else
            key.DeleteValue(RunValueName, throwOnMissingValue: false);
    }

    public static bool IsStartupRegistered()
    {
        if (RunSchtasks($"/Query /TN \"{RunValueName}\"") == 0)
            return true;
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(RunValueName) is string value && !string.IsNullOrWhiteSpace(value);
    }

    private static int RunSchtasks(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p == null) return -1;
            p.WaitForExit(4000);
            return p.HasExited ? p.ExitCode : -1;
        }
        catch { return -1; }
    }
}

internal static class DesktopEntry
{
    internal static string Path
    {
        get
        {
            string? launcher = Environment.GetEnvironmentVariable("HUAWEISHARE_LOCAL_LAUNCHER");
            if (!string.IsNullOrWhiteSpace(launcher) && System.IO.Path.IsPathFullyQualified(launcher)
                && File.Exists(launcher) && FileVersionInfo.GetVersionInfo(launcher).ProductName == "HuaweiShare")
                return launcher;
            return Environment.ProcessPath ?? System.IO.Path.Combine(AppContext.BaseDirectory, "HuaweiShare.exe");
        }
    }
}
