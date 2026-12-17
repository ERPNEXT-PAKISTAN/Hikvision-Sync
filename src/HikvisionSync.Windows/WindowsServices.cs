using System.Security.Cryptography;
using System.Text;
using HikvisionSync.Core;
using Microsoft.Win32;
using System.Diagnostics;

namespace HikvisionSync.Windows;

public sealed class WindowsDpapiCredentialStore : ICredentialStore
{
    public Task<string> ProtectAsync(string plaintext)
    {
        var bytes = ProtectedData.Protect(
            Encoding.UTF8.GetBytes(plaintext),
            null,
            DataProtectionScope.CurrentUser);
        return Task.FromResult(Convert.ToBase64String(bytes));
    }

    public Task<string> UnprotectAsync(string protectedText)
    {
        var bytes = ProtectedData.Unprotect(
            Convert.FromBase64String(protectedText),
            null,
            DataProtectionScope.CurrentUser);
        return Task.FromResult(Encoding.UTF8.GetString(bytes));
    }
}

public sealed class WindowsStartup : IWindowsStartup
{
    private const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

    public bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, false);
        return key?.GetValue("HikvisionSyncManager") is not null;
    }

    public void SetEnabled(bool enabled)
    {
        try
        {
            if (enabled)
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = $"/Create /SC ONLOGON /TN \"HikvisionSyncManager\" /TR \"\\\"{Environment.ProcessPath}\\\" --background\" /RL LIMITED /F",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var process = Process.Start(startInfo);
                process?.WaitForExit(10000);
                if (process?.ExitCode == 0)
                    return;
            }
            else
            {
                var delete = Process.Start(new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = "/Delete /TN \"HikvisionSyncManager\" /F",
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                delete?.WaitForExit(10000);
            }
        }
        catch
        {
        }

        using var key = Registry.CurrentUser.CreateSubKey(RunKey, true);
        if (enabled)
            key.SetValue("HikvisionSyncManager",
                $"\"{Environment.ProcessPath}\" --background",
                RegistryValueKind.String);
        else
            key.DeleteValue("HikvisionSyncManager", false);
    }
}
