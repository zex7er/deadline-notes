using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DeadlineNotes;

/// <summary>Open a local volume directly. Never follow a changed directory junction between validation and read.</summary>
internal static class LocalSource
{
    internal const string Refusal = "Выберите локальный файл без сетевых путей, облачных ссылок и перенаправлений.";

    private const string DiskPrefix = @"\Device\HarddiskVolume";
    internal static bool IsDisk(string target) =>
        target.StartsWith(DiskPrefix, StringComparison.OrdinalIgnoreCase) &&
        target.Length > DiskPrefix.Length && target[DiskPrefix.Length..].All(char.IsAsciiDigit);

    internal static string Volume(string path)
    {
        if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.AsSpan(2).ContainsAny('/', ':', '\0') || path[3..].Split('\\').Any(part =>
                part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ')))
            throw new InvalidDataException(Refusal);
        var target = new StringBuilder(1024);
        if (QueryDosDevice(path[..2], target, target.Capacity) == 0 || !IsDisk(target.ToString()))
            throw new InvalidDataException(Refusal);
        return target.ToString();
    }

    internal static FileStream Open(string path)
    {
        var device = Volume(path);
        var name = device + path[2..];
        if (name.Length > 32766) throw new InvalidDataException(Refusal);
        var unicode = new UnicodeName { Length = (ushort)(2 * name.Length), MaximumLength = (ushort)(2 * name.Length + 2) };
        unicode.Buffer = Marshal.StringToHGlobalUni(name);
        try
        {
            var attributes = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(),
                Flags = 0x40 | 0x1000, // OBJ_CASE_INSENSITIVE | OBJ_DONT_REPARSE
                Name = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeName>())
            };
            try
            {
                Marshal.StructureToPtr(unicode, attributes.Name, false);
                // FILE_GENERIC_READ, FILE_SHARE_READ, synchronous non-directory, FILE_OPEN_NO_RECALL.
                var status = NtOpenFile(out var handle, 0x120089, ref attributes, out _, 1, 0x20 | 0x40 | 0x400000);
                try
                {
                    if (status != 0 || handle.IsInvalid ||
                        !GetFileInformationByHandleEx(handle, 0, out var info, Marshal.SizeOf<BasicInfo>()) ||
                        (info.Attributes & (FileAttributes.Offline | FileAttributes.ReparsePoint | (FileAttributes)0x440000)) != 0)
                        throw new InvalidDataException(Refusal);
                    return new FileStream(handle, FileAccess.Read);
                }
                catch { handle.Dispose(); throw; }
            }
            finally { Marshal.FreeHGlobal(attributes.Name); }
        }
        finally { Marshal.FreeHGlobal(unicode.Buffer); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct UnicodeName { internal ushort Length, MaximumLength; internal IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)] private struct ObjectAttributes
    {
        internal int Length;
        internal IntPtr Root, Name;
        internal uint Flags;
        internal IntPtr Security, Quality;
    }
    [StructLayout(LayoutKind.Sequential)] private struct IoStatus { internal IntPtr Status, Information; }
    [StructLayout(LayoutKind.Sequential)] private struct BasicInfo
    {
        internal long Creation, Access, Write, Change;
        internal FileAttributes Attributes;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint QueryDosDevice(string drive, StringBuilder target, int length);
    [DllImport("ntdll.dll")]
    private static extern int NtOpenFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes,
        out IoStatus result, uint share, uint options);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out BasicInfo info, int size);
}
