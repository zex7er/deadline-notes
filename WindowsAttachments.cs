using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace DeadlineNotes;

/// <summary>Exposes stored document copies to the Windows file association and Open With APIs.</summary>
internal static partial class WindowsAttachments
{
    private const int NoAssociation = 1155;
    private const int Cancelled = 1223;
    private const uint ExecuteAfterChoice = 0x00000004;
    private static readonly HashSet<string> ExecutableTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".appinstaller", ".application", ".appref-ms", ".appx", ".appxbundle", ".bat", ".chm", ".cmd", ".com", ".cpl", ".diagcab", ".dll",
        ".exe", ".gadget", ".hta", ".inf", ".ins", ".isp", ".jar", ".js", ".jse", ".lnk", ".msc", ".msi",
        ".msix", ".msixbundle", ".msp", ".mst", ".ocx", ".pif", ".ps1", ".ps1xml", ".psc1", ".psd1", ".psm1",
        ".reg", ".rdp", ".scf", ".scr", ".sct", ".search-ms", ".settingcontent-ms", ".shb", ".shs", ".sys", ".url", ".vb", ".vbe", ".vbs", ".website",
        ".ws", ".wsc", ".wsf", ".wsh"
    };

    internal static string PrepareCopy(string source, string workingDirectory, Attachment attachment)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = string.Concat(Path.GetFileName(attachment.Name).Select(character =>
            invalid.Contains(character) ? '_' : character)).Trim().TrimEnd('.', ' ');
        var extension = Path.GetExtension(name);
        if (ExecutableTypes.Contains(extension))
            throw new InvalidDataException("Скрипты, ярлыки и исполняемые файлы можно сохранить отдельно, но они не запускаются из заметки.");
        if (name.Length == 0) name = "Вложение";
        if (ReservedWindowsName().IsMatch(name)) name = "_" + name;
        var directory = Path.Combine(workingDirectory, "opened", attachment.Id.ToString("N"));
        Directory.CreateDirectory(directory);
        var copy = Path.Combine(directory, name);
        if (File.Exists(copy))
        {
            if ((File.GetAttributes(copy) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Рабочая копия вложения недоступна.");
            return copy;
        }

        var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.Copy(source, temporary);
            // Imported blobs do not retain alternate streams. Mark the shell copy so Windows can apply its usual download protections.
            if (string.Equals(new DriveInfo(Path.GetPathRoot(temporary)!).DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                File.WriteAllText(temporary + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
            File.Move(temporary, copy, overwrite: false);
            return copy;
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    internal static bool Open(string path, IntPtr owner,
        Action<string>? launch = null, Func<string, IntPtr, bool>? chooser = null)
    {
        try
        {
            (launch ?? Launch)(path);
            return true;
        }
        catch (Win32Exception error) when (error.NativeErrorCode == NoAssociation)
        {
            return (chooser ?? Choose)(path, owner);
        }
        catch (Win32Exception error) when (error.NativeErrorCode == Cancelled) { return false; }
    }

    private static void Launch(string path)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = path, UseShellExecute = true, ErrorDialog = false,
            WorkingDirectory = Path.GetDirectoryName(path)!
        });
    }

    private static bool Choose(string path, IntPtr owner)
    {
        var options = new OpenAsInfo { File = path, Flags = ExecuteAfterChoice };
        var result = SHOpenWithDialog(owner, ref options);
        if (result == unchecked((int)0x800704C7) || result == unchecked((int)0x80004004)) return false;
        if (result < 0) Marshal.ThrowExceptionForHR(result);
        return true;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenAsInfo
    {
        [MarshalAs(UnmanagedType.LPWStr)] internal string File;
        [MarshalAs(UnmanagedType.LPWStr)] internal string? Class;
        internal uint Flags;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHOpenWithDialog(IntPtr parent, ref OpenAsInfo options);

    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])([.]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReservedWindowsName();
}
