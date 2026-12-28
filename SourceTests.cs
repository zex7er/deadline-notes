namespace DeadlineNotes;

internal static class SourceTests
{
    internal static void Run()
    {
        var gesture = new PasteGesture();
        gesture.Record(123, 10);
        gesture.Record(456, 30);
        if (gesture.Take(35) != 0 || gesture.Take(36) != 0) throw new Exception("Overlapping paste accepted.");
        gesture.Record(789, 40);
        if (gesture.Take(45) != 789 || gesture.Take(46) != 0) throw new Exception("Gesture reused.");
        gesture.Record(999, 100);
        if (gesture.Take(6000) != 0) throw new Exception("Expired paste accepted.");
        foreach (var path in new[] { @"\\server\share\x", @"\\?\UNC\server\share\x", @"\\?\C:\file",
            @"\\.\C:\file", @"C:\file:stream", @"C:\a\..\b", "file://server/test", "C:relative", "//server/test" })
        {
            try { using var file = LocalSource.Open(path); throw new Exception("Invalid path accepted."); }
            catch (InvalidDataException) { }
        }
        foreach (var device in new[] { @"\Device\Mup\server\share", @"\Device\LanmanRedirector\X:", @"\Device\WebDavRedirector",
            @"\??\UNC\server\share", @"\Device\HarddiskVolume2\folder", @"\??\C:\folder" })
            if (LocalSource.IsDisk(device)) throw new Exception("Redirector accepted.");
        if (!LocalSource.IsDisk(@"\Device\HarddiskVolume12")) throw new Exception("Local volume refused.");
        if (PicturePreview.Fits(5000, 4000) || PicturePreview.Fits(0, 1) || PicturePreview.Fits(65535, 1))
            throw new Exception("Dimensions accepted.");
        using var gif = new MemoryStream();
        using (var tiny = new Bitmap(2, 2)) tiny.Save(gif, System.Drawing.Imaging.ImageFormat.Gif);
        if (!PicturePreview.StaticRaster(gif, "image/gif")) throw new Exception("Static GIF rejected.");
        gif.Position = gif.Length - 1;
        gif.WriteByte(0x2C);
        gif.WriteByte(0x3B);
        if (PicturePreview.StaticRaster(gif, "image/gif")) throw new Exception("Second GIF frame accepted.");
        var fileName = Path.Combine(Path.GetTempPath(), $"deadline-raster-{Guid.NewGuid():N}.png");
        try
        {
            using var bitmap = new Bitmap(800, 400);
            using var png = ClipboardSource.Encode(bitmap);
            File.WriteAllBytes(fileName, png.ToArray());
            var alias = fileName + ".link";
            try
            {
                File.CreateSymbolicLink(alias, fileName);
                try { using var wrong = LocalSource.Open(alias); throw new Exception("Symbolic link accepted."); }
                catch (InvalidDataException) { Console.WriteLine("Reparse point denied."); }
                finally { File.Delete(alias); }
            }
            catch (UnauthorizedAccessException) { Console.WriteLine("Symbolic link test unavailable."); }
            catch (IOException error) when ((error.HResult & 65535) == 1314) { Console.WriteLine("Symbolic link privilege unavailable."); }
            using var local = LocalSource.Open(fileName);
            if (local.Length != png.Length) throw new Exception("Local read mismatch.");
            var file = new Attachment(Guid.NewGuid(), "test.png", png.Length, "image/png");
            using var preview = PicturePreview.Render(fileName, file, 340, default).GetAwaiter().GetResult();
            using var thumbnail = Image.FromStream(preview ?? throw new Exception("Missing thumbnail."));
            if (thumbnail.Size != new Size(340, 170)) throw new Exception("Unexpected thumbnail.");
            using var invalid = PicturePreview.Render(fileName, file with { ImageType = "image/webp" }, 340, default).GetAwaiter().GetResult();
            if (invalid != null) throw new Exception("Mismatched type accepted.");
        }
        finally { File.Delete(fileName); }
        Console.WriteLine("Local import, denied path and device classes, screenshot encoding and bounded thumbnail passed.");
    }
}
