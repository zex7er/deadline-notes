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

    // Only formats with a clear local viewing workflow are passed to ShellExecute.
    private static readonly HashSet<string> Viewable = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".log", ".pdf", ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp",
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".tif", ".tiff",
        ".mp3", ".wav", ".mp4", ".mov", ".mkv", ".dwg", ".dxf", ".rvt", ".ifc"
    };

    // Refuse UNC, mapped network drives, cloud placeholders and directory junctions before reading data.
    internal static void CheckLocal(string path, bool destination = false)
    {
        const string message = "Выберите локальный файл без сетевых путей, облачных ссылок и перенаправлений.";
        if (!Path.IsPathFullyQualified(path) || !Path.IsPathRooted(path) || path.Length < 3 ||
            !char.IsAsciiLetter(path[0]) || path[1] != ':' || path.AsSpan(2).Contains(':'))
            throw new InvalidDataException(message);
        var full = Path.GetFullPath(path);
        var drive = new DriveInfo(Path.GetPathRoot(full)!);
        if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new InvalidDataException(message);
        var current = drive.RootDirectory.FullName;
        foreach (var part in full[current.Length..].Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (FileNotFoundException) when (destination && current == full) { return; }
            const FileAttributes recall = (FileAttributes)(0x40000 | 0x400000);
            if ((attributes & (FileAttributes.Offline | FileAttributes.ReparsePoint | recall)) != 0)
                throw new InvalidDataException(message);
        }
    }

    private static void Mark(string path)
    {
        if (string.Equals(new DriveInfo(Path.GetPathRoot(path)!).DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
    }

    // Mark before publishing, so a failed copy never replaces the user's existing file.
    internal static void Export(string source, string destination, string store)
    {
        CheckLocal(destination, true);
        var target = Path.GetFullPath(destination);
        if (target.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(store)) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Сохраните файл вне служебной папки заметок.");
        var temp = Path.Combine(Path.GetDirectoryName(target)!, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.Copy(source, temp);
            Mark(temp);
            File.Move(temp, target, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    // Preserve independent edits. A locked file leaves the original for a later retry.
    internal static void CleanupUnchanged(string store, Guid id, string source)
    {
        var folder = Path.Combine(store, "opened", id.ToString("N"));
        if (!Directory.Exists(folder)) return;
        try { CheckLocal(folder); }
        catch (InvalidDataException) { return; }
        using var original = File.OpenRead(source);
        var hash = System.Security.Cryptography.SHA256.HashData(original);
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
            using var copy = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Delete);
            if (copy.Length == original.Length && hash.AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(copy)))
                File.Delete(file);
        }
        if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }

    internal static string PrepareCopy(string source, string workingDirectory, Attachment attachment)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = string.Concat(Path.GetFileName(attachment.Name).Select(character =>
            invalid.Contains(character) ? '_' : character)).Trim().TrimEnd('.', ' ');
        var extension = Path.GetExtension(name);
        if (ExecutableTypes.Contains(extension) || !Viewable.Contains(extension))
            throw new InvalidDataException("Для этого типа доступно только сохранение. Проверьте происхождение файла перед открытием.");
        if (name.Length == 0) name = "Вложение";
        if (ReservedWindowsName().IsMatch(name)) name = "_" + name;
        var root = Path.Combine(workingDirectory, "opened");
        CheckLocal(root, true);
        Directory.CreateDirectory(root);
        var directory = Path.Combine(root, attachment.Id.ToString("N"));
        CheckLocal(directory, true);
        Directory.CreateDirectory(directory);
        var copy = Path.Combine(directory, name);
        if (File.Exists(copy))
        {
            if ((File.GetAttributes(copy) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Рабочая копия вложения недоступна.");
            CheckLocal(copy);
            Mark(copy);
            return copy;
        }

        var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.Copy(source, temporary);
            // Imported blobs do not retain alternate streams. Mark the shell copy so Windows can apply its usual download protections.
            Mark(temporary);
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
