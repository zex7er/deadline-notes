using System.Windows.Media.Imaging;
using static System.Buffers.Binary.BinaryPrimitives;
using System.Runtime.InteropServices;

namespace DeadlineNotes;

/// <summary>Read frame metadata before pixels. Serialize decoding to avoid simultaneous allocations for a full card.</summary>
internal static class PicturePreview
{
    private static readonly SemaphoreSlim Decoder = new(1);
    internal static bool Fits(int width, int height) =>
        width is > 0 and <= 16384 && height is > 0 and <= 16384 && (long)width * height <= 16_000_000;

    // WIC may enumerate every frame before decoding the first. Reject animations before invoking a codec.
    internal static bool StaticRaster(Stream input, string type)
    {
        input.Position = 0;
        Span<byte> header = stackalloc byte[30];
        var read = input.ReadAtLeast(header, header.Length, false);
        if (NoteStore.DetectImage(header[..read]) != type || read < header.Length) return false;
        if (type == "image/webp")
        {
            var code = header[12..16];
            return code.SequenceEqual("VP8 "u8) || code.SequenceEqual("VP8L"u8) ||
                (code.SequenceEqual("VP8X"u8) && (header[20] & 2) == 0);
        }
        if (type == "image/png")
        {
            if (!header[12..16].SequenceEqual("IHDR"u8) || !Fits(ReadInt32BigEndian(header[16..]), ReadInt32BigEndian(header[20..])))
                return false;
            input.Position = 8;
            for (int i = 0; i < 1024 && input.Position + 8 <= input.Length; i++)
            {
                input.ReadExactly(header[..8]);
                if (header[4..8].SequenceEqual("acTL"u8)) return false;
                if (header[4..8].SequenceEqual("IDAT"u8)) return true;
                input.Position += 4L + ReadUInt32BigEndian(header);
            }
            return false;
        }
        if (type != "image/gif") return type == "image/jpeg";
        if (!Fits(ReadUInt16LittleEndian(header[6..]), ReadUInt16LittleEndian(header[8..]))) return false;
        static int Palette(byte flags) => (flags & 128) == 0 ? 0 : 6 << (flags & 7);
        input.Position = 13 + Palette(header[10]);
        bool found = false;
        int blocks = 0;
        while (input.Position < input.Length && ++blocks <= 100_000)
        {
            switch (input.ReadByte())
            {
                case 0x3B: return found;
                case 0x21: input.Position++; break;
                case 0x2C:
                    if (found) return false;
                    found = true;
                    input.ReadExactly(header[..9]);
                    if (!Fits(ReadUInt16LittleEndian(header[4..]), ReadUInt16LittleEndian(header[6..]))) return false;
                    input.Position += Palette(header[8]) + 1;
                    break;
                default: return false;
            }
            while (true)
            {
                int length = input.ReadByte();
                if (length < 0 || ++blocks > 100_000) return false;
                if (length == 0) break;
                input.Position += length;
            }
        }
        return false;
    }

    internal static async Task<MemoryStream?> Render(string path, Attachment file, int maxEdge, CancellationToken token)
    {
        await Decoder.WaitAsync(token);
        try
        {
            return await Task.Run(() =>
            {
                using var input = LocalSource.Open(path);
                if (input.Length != file.Size || input.Length > NoteStore.FileLimit) return null;
                if (file.ImageType == null || !StaticRaster(input, file.ImageType)) return null;
                input.Position = 0;
                // WIC loads the first frame lazily. Neither original compressed data nor animations reach WebView2.
                var frame = BitmapFrame.Create(input, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
                    BitmapCacheOption.None);
                int width = frame.PixelWidth, height = frame.PixelHeight;
                if (!Fits(width, height)) return null;
                token.ThrowIfCancellationRequested();
                BitmapSource scaled = frame;
                if (Math.Max(width, height) > maxEdge)
                {
                    double ratio = (double)maxEdge / Math.Max(width, height);
                    scaled = new TransformedBitmap(frame, new System.Windows.Media.ScaleTransform(
                        Math.Max(1, Math.Round(width * ratio)) / width, Math.Max(1, Math.Round(height * ratio)) / height));
                }
                // Encode pixel data only. Do not copy EXIF, profiles or embedded previews.
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(scaled, System.Windows.Media.PixelFormats.Bgra32, null, 0)));
                var output = new MemoryStream();
                try { encoder.Save(output); output.Position = 0; return output; }
                catch { output.Dispose(); throw; }
            }, token);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
            or FormatException or InvalidOperationException or NotSupportedException or ExternalException or OverflowException or OutOfMemoryException)
        { return null; }
        finally { Decoder.Release(); }
    }
}
