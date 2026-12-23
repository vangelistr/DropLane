using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace DropLane;

/// <summary>The picture File Explorer shows for a file. Covers videos and any photo format Windows has a codec for.</summary>
public static class ShellThumbnail
{
    private static readonly SemaphoreSlim OneAtATime = new(2, 2); // reading a frame from a large video is heavy

    public static byte[]? Get(string path)
    {
        OneAtATime.Wait();
        object? item = null;
        nint bitmap = 0;
        try
        {
            var id = typeof(IShellItemImageFactory).GUID;
            if (SHCreateItemFromParsingName(path, 0, id, out item) != 0 || item is not IShellItemImageFactory factory) return null;
            const int biggerIsFine = 1, thumbnailOnly = 8;
            if (factory.GetImage(new Size2 { X = 256, Y = 256 }, biggerIsFine | thumbnailOnly, out bitmap) != 0) return null;
            var jpg = new JpegBitmapEncoder { QualityLevel = 80 };
            jpg.Frames.Add(BitmapFrame.Create(Imaging.CreateBitmapSourceFromHBitmap(bitmap, 0, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions())));
            using var o = new MemoryStream();
            jpg.Save(o);
            return o.ToArray();
        }
        catch (Exception e) when (e is COMException or InvalidCastException or ArgumentException or NotSupportedException or IOException) { return null; }
        finally
        {
            if (bitmap != 0) DeleteObject(bitmap);
            if (item != null) Marshal.FinalReleaseComObject(item);
            OneAtATime.Release();
        }
    }

    private struct Size2 { public int X, Y; }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(Size2 size, int flags, out nint bitmap);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, nint context, in Guid id, [MarshalAs(UnmanagedType.IUnknown)] out object? item);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint handle);
}
