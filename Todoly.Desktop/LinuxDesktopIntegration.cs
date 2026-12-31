using System;
using System.IO;
using System.Reflection;
using System.Text;

namespace Todoly.Desktop;

internal static class LinuxDesktopIntegration
{
    private const string AppId = "todoly";
    internal const string WindowClass = "todoly";
    private const string DesktopFileName = AppId + ".desktop";
    private const string SvgResourceName = "Todoly.Desktop.todoly-icon.svg";
    private const string PngResourceName = "Todoly.Desktop.icon.png";

    public static void EnsureInstalled()
    {
        if (!OperatingSystem.IsLinux())
            return;

        try
        {
            var dataHome = GetDataHome();
            if (string.IsNullOrWhiteSpace(dataHome))
                return;

            InstallIcon(Assembly.GetExecutingAssembly(), SvgResourceName,
                Path.Combine(dataHome, "icons", "hicolor", "scalable", "apps", AppId + ".svg"));
            var iconPath = Path.Combine(dataHome, "icons", "hicolor", "256x256", "apps", AppId + ".png");
            InstallIcon(Assembly.GetExecutingAssembly(), PngResourceName, iconPath);

            var executable = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executable))
                return;

            var desktopEntry = BuildDesktopEntry(Path.GetFullPath(executable), iconPath);
            WriteIfChanged(Path.Combine(dataHome, "applications", DesktopFileName), desktopEntry);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          NotSupportedException or InvalidOperationException)
        {
            // The app must still start if the desktop entry cannot be written.
        }
    }

    private static string? GetDataHome()
    {
        var xdgDataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (!string.IsNullOrWhiteSpace(xdgDataHome) && Path.IsPathFullyQualified(xdgDataHome))
            return xdgDataHome;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(home) ? null : Path.Combine(home, ".local", "share");
    }

    private static void InstallIcon(Assembly assembly, string resourceName, string destinationPath)
    {
        using var stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
            return;

        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        WriteIfChanged(destinationPath, buffer.ToArray());
    }

    private static string BuildDesktopEntry(string executable, string iconPath)
    {
        var builder = new StringBuilder();
        builder.Append("[Desktop Entry]\n");
        builder.Append("Type=Application\n");
        builder.Append("Version=1.0\n");
        builder.Append("Name=Todoly\n");
        builder.Append("Comment=Offline-first to-do app\n");
        builder.Append("Exec=").Append(QuoteDesktopArgument(executable)).Append('\n');
        // Use an absolute file path so the icon does not depend on the icon theme cache.
        builder.Append("Icon=").Append(EscapeStringValue(iconPath)).Append('\n');
        builder.Append("Terminal=false\n");
        builder.Append("Categories=Utility;\n");
        builder.Append("StartupWMClass=").Append(WindowClass).Append('\n');
        builder.Append("StartupNotify=true\n");
        return builder.ToString();
    }

    private static string QuoteDesktopArgument(string argument)
    {
        // Literal percent signs would be read as field codes.
        var value = argument.Replace("%", "%%", StringComparison.Ordinal);
        var quoted = "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("$", "\\$", StringComparison.Ordinal)
            .Replace("`", "\\`", StringComparison.Ordinal) + "\"";
        return EscapeStringValue(quoted);
    }

    private static string EscapeStringValue(string value)
    {
        return value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal);
    }

    private static void WriteIfChanged(string path, string content)
    {
        WriteIfChanged(path, Encoding.UTF8.GetBytes(content));
    }

    private static void WriteIfChanged(string path, byte[] content)
    {
        if (File.Exists(path))
        {
            var existing = File.ReadAllBytes(path);
            if (existing.AsSpan().SequenceEqual(content))
                return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }
}
