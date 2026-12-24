using Microsoft.Win32;

namespace APIRelay.Desktop.Services;

internal sealed class StartupService(string? dataDirectory = null)
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string EntryName = "APIRelay";

    public void SetEnabled(bool enabled)
    {
        if (!enabled)
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(EntryName, throwOnMissingValue: false);
            return;
        }

        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
            throw new InvalidOperationException("The APIRelay executable could not be located.");

        var command = $"\"{executable}\"";
        if (dataDirectory != null)
        {
            // A trailing backslash must be doubled before the closing command-line quote.
            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
            if (directory.EndsWith('\\')) directory += "\\";
            command += $" --data-directory \"{directory}\"";
        }
        if (command.Length > 260)
            throw new InvalidOperationException("The startup command exceeds the Windows limit of 260 characters.");

        using var runKey = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
            ?? throw new IOException("The Windows startup registry key could not be opened.");
        runKey.SetValue(EntryName, command, RegistryValueKind.String);
    }
}
