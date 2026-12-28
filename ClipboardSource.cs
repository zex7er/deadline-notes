using System.Runtime.InteropServices;
using System.Drawing.Imaging;

namespace DeadlineNotes;

/// <summary>Accept physical file lists or an in-memory bitmap. Never request virtual file streams from the shell.</summary>
internal static class ClipboardSource
{
    [DllImport("user32.dll")] internal static extern uint GetClipboardSequenceNumber();

    internal static void RequireUnchanged(uint expected)
    {
        if (expected == 0 || expected != GetClipboardSequenceNumber())
            throw new InvalidDataException("Буфер обмена изменился. Повторите вставку.");
    }

    internal static string[] Paths()
    {
        if (!IsClipboardFormatAvailable(15)) return []; // CF_HDROP
        var paths = Clipboard.GetFileDropList().Cast<string>().ToArray();
        if (paths.Length == 0) throw new InvalidDataException(LocalSource.Refusal);
        return paths;
    }

    internal static Bitmap Snapshot(IntPtr owner)
    {
        if (!OpenClipboard(owner)) throw new InvalidDataException("Буфер обмена занят.");
        try
        {
            if (IsClipboardFormatAvailable(15) || IsClipboardFormatAvailable(RegisterClipboardFormat("FileGroupDescriptorW")) ||
                IsClipboardFormatAvailable(RegisterClipboardFormat("FileGroupDescriptor")) || !IsClipboardFormatAvailable(2))
                throw new InvalidDataException(LocalSource.Refusal);
            var handle = GetClipboardData(2); // CF_BITMAP
            if (handle == IntPtr.Zero || GetObjectW(handle, Marshal.SizeOf<BitmapInfo>(), out var data) == 0 ||
                !PicturePreview.Fits(data.Width, data.Height))
                throw new InvalidDataException("Невозможно вставить изображение. Проверьте размер и формат.");
            return Image.FromHbitmap(handle);
        }
        finally { CloseClipboard(); }
    }

    // Stop the encoder before the stream can grow beyond the clipboard budget.
    private sealed class ScreenshotBuffer : MemoryStream
    {
        private void Check(long count)
        {
            if (count < 0 || Position > NoteStore.TransferLimit - count)
                throw new InvalidDataException("Скриншот больше 12 МБ.");
            if (Position + count > Capacity)
                Capacity = Math.Min(NoteStore.TransferLimit, Math.Max(Capacity * 2, (int)(Position + count)));
        }
        public override void Write(byte[] buffer, int offset, int count) { Check(count); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Check(buffer.Length); base.Write(buffer); }
        public override void WriteByte(byte value) { Check(1); base.WriteByte(value); }
        public override void SetLength(long value)
        {
            if (value > NoteStore.TransferLimit) throw new InvalidDataException("Скриншот больше 12 МБ.");
            base.SetLength(value);
        }
    }

    internal static MemoryStream Encode(Bitmap bitmap)
    {
        var bytes = new ScreenshotBuffer();
        try
        {
            bitmap.Save(bytes, ImageFormat.Png);
            if (bytes.Length > NoteStore.TransferLimit) throw new InvalidDataException("Скриншот больше 12 МБ.");
            bytes.Position = 0;
            return bytes;
        }
        catch { bytes.Dispose(); throw; }
    }

    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfo
    {
        internal int Type, Width, Height, Stride;
        internal ushort Planes, Depth;
        internal IntPtr Bits;
    }
    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string format);
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("gdi32.dll")] private static extern int GetObjectW(IntPtr handle, int size, out BitmapInfo data);
}

/// <summary>Never assign the contents of a later shortcut to an earlier pending paste.</summary>
internal sealed class PasteGesture
{
    private uint _sequence;
    private long _time;
    private bool _pending;

    internal void Record(uint sequence, long time)
    {
        // Reject overlapping gestures if WebView2 has not dispatched the earlier paste yet.
        _sequence = _pending && time - _time <= 5000 ? 0 : sequence;
        _time = time;
        _pending = true;
    }

    internal uint Take(long time)
    {
        var result = _pending && time - _time <= 5000 ? _sequence : 0;
        _pending = false;
        return result;
    }
}
