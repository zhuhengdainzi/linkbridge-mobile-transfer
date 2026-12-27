using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.RegularExpressions;

namespace LinkBridge.Windows;

/// <summary>Owns only the current user's LinkBridge.lnk, never user data or other shortcuts.
/// Call on the Windows UI (STA) thread after a successful startup or verified download.</summary>
internal static class DesktopShortcutService
{
    internal const string Name = "LinkBridge.lnk";
    private const string Marker = "LinkBridge - managed shortcut v";

    internal sealed record LinkInfo(string TargetPath, string Description, string Arguments);

    internal static bool TryPointTo(string? executable, Version version, out string? error)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(executable))
                throw new InvalidOperationException("无法确定程序位置");
            PointTo(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), executable, version);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            return false;
        }
    }

    /// <summary>Write to a new .lnk, validate it, then atomically replace the managed shortcut.
    /// A failed save leaves the previous link untouched. Never downgrade an existing newer link.</summary>
    internal static void PointTo(string desktop, string executable, Version version)
    {
        if (string.IsNullOrWhiteSpace(desktop) || !Directory.Exists(desktop))
            throw new DirectoryNotFoundException("没有找到当前用户的桌面目录");
        executable = Path.GetFullPath(executable);
        if (!File.Exists(executable) || !Path.GetExtension(executable).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new FileNotFoundException("快捷方式的程序文件不存在", executable);
        string shortcut = Path.Combine(desktop, Name);
        if (File.Exists(shortcut))
        {
            var old = Read(shortcut);
            if (!old.Description.StartsWith(Marker, StringComparison.Ordinal) && !IsLinkBridgeExecutable(old.TargetPath))
                throw new IOException("桌面已有同名的非 LinkBridge 快捷方式，已保留原文件");
            if (File.Exists(old.TargetPath))
            {
                var previous = ReadVersion(old);
                if (previous is not null && Normalize(previous) >= Normalize(version)) return;
                if (string.Equals(old.TargetPath, executable, StringComparison.OrdinalIgnoreCase) &&
                    old.Arguments.Length == 0 && old.Description == Marker + Normalize(version)) return;
            }
        }

        string temporary = Path.Combine(desktop, ".LinkBridge-" + Guid.NewGuid().ToString("N") + ".lnk");
        try
        {
            Write(temporary, executable, Marker + Normalize(version));
            var check = Read(temporary);
            if (!string.Equals(check.TargetPath, executable, StringComparison.OrdinalIgnoreCase) ||
                check.Arguments.Length != 0 || check.Description != Marker + Normalize(version))
                throw new IOException("快捷方式保存后校验失败");
            File.Move(temporary, shortcut, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
        }
    }

    private static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(version.Build, 0));

    private static Version? ReadVersion(LinkInfo link)
    {
        if (link.Description.StartsWith(Marker, StringComparison.Ordinal) &&
            Version.TryParse(link.Description[Marker.Length..], out var recorded)) return recorded;
        try
        {
            var info = FileVersionInfo.GetVersionInfo(link.TargetPath);
            return info.FileMajorPart >= 0 && !string.IsNullOrWhiteSpace(info.FileVersion)
                ? new Version(info.FileMajorPart, info.FileMinorPart, Math.Max(info.FileBuildPart, 0)) : null;
        }
        catch { return null; }
    }

    private static bool IsLinkBridgeExecutable(string path)
    {
        var name = Path.GetFileName(path) ?? "";
        return name.Equals("LinkBridge.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("LinkBridge.Windows.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("LinkBridge-Windows-x64.exe", StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(name, @"^LinkBridge-Windows-x64-v\d+\.\d+\.\d+\.exe$", RegexOptions.IgnoreCase);
    }

    // The scripting WScript.Shell shortcut writer can convert the filename to
    // the active ANSI codepage. Use native Unicode IShellLinkW + IPersistFile.
    private static IShellLinkW CreateShellLink() =>
        (IShellLinkW)Activator.CreateInstance(Type.GetTypeFromCLSID(
            new Guid("00021401-0000-0000-C000-000000000046")) ??
            throw new InvalidOperationException("系统不支持快捷方式"))!;

    internal static LinkInfo Read(string shortcut)
    {
        var link = CreateShellLink();
        try
        {
            ((IPersistFile)link).Load(shortcut, 0);
            var target = new StringBuilder(32768);
            var description = new StringBuilder(1024);
            var arguments = new StringBuilder(32768);
            link.GetPath(target, target.Capacity, IntPtr.Zero, 4); // SLGP_RAWPATH
            link.GetDescription(description, description.Capacity);
            link.GetArguments(arguments, arguments.Capacity);
            return new LinkInfo(Environment.ExpandEnvironmentVariables(target.ToString()), description.ToString(), arguments.ToString());
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    private static void Write(string shortcut, string executable, string description)
    {
        var link = CreateShellLink();
        try
        {
            link.SetPath(executable);
            link.SetWorkingDirectory(Path.GetDirectoryName(executable)!);
            link.SetIconLocation(executable, 0);
            link.SetDescription(description);
            link.SetArguments("");
            ((IPersistFile)link).Save(shortcut, true);
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    // Exact IShellLinkW vtable order from shobjidl_core.h. HRESULT failures
    // become exceptions; Unicode paths are explicitly marshalled, including
    // the persistence filename handled by the framework's IPersistFile.
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"),
        InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int cch,
            IntPtr findData, uint flags);
        void GetIDList(out IntPtr pidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder directory, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out ushort hotkey);
        void SetHotkey(ushort hotkey);
        void GetShowCmd(out int showCmd);
        void SetShowCmd(int showCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder iconPath, int cch, out int iconIndex);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int iconIndex);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr hwnd, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }
}
