using System.Runtime.InteropServices;
using SkiaSharp;
using Svg.Skia;

namespace SenseBridge.BrandGen;

/// <summary>SVG → pixels (Svg.Skia) and pixels → PNG / ICO.</summary>
internal static class Render
{
    /// <summary>Renders an SVG document to straight-alpha BGRA pixels of <paramref name="width"/>×<paramref name="height"/>.</summary>
    public static byte[] Bgra(string svg, int width, int height)
    {
        using var sk = new SKSvg();
        var picture = sk.FromSvg(svg) ?? throw new InvalidOperationException("SVG did not render");
        var r = picture.CullRect;
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(width / r.Width, height / r.Height);
        canvas.DrawPicture(picture);
        canvas.Flush();

        var straight = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        var pixels = new byte[width * height * 4];
        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            using var image = surface.Snapshot();
            if (!image.ReadPixels(straight, handle.AddrOfPinnedObject(), width * 4, 0, 0))
                throw new InvalidOperationException("ReadPixels failed");
        }
        finally
        {
            handle.Free();
        }
        return pixels;
    }

    public static byte[] Png(string svg, int width, int height)
    {
        var pixels = Bgra(svg, width, height);
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(info);
        Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>
    /// Writes a Windows .ico. Sizes below 256 are stored as 32-bit DIBs (best compatibility, incl. the tray);
    /// 256 is stored as PNG, as Windows expects.
    /// </summary>
    public static void Ico(string path, IEnumerable<(int Size, string Svg)> images)
    {
        var entries = images.OrderBy(i => i.Size).Select(i => (i.Size, Data: i.Size >= 256 ? Png(i.Svg, i.Size, i.Size) : Dib(i.Svg, i.Size))).ToList();
        using var fs = File.Create(path);
        using var w = new BinaryWriter(fs);
        w.Write((ushort)0);
        w.Write((ushort)1);
        w.Write((ushort)entries.Count);
        var offset = 6 + 16 * entries.Count;
        foreach (var (size, data) in entries)
        {
            w.Write((byte)(size >= 256 ? 0 : size));
            w.Write((byte)(size >= 256 ? 0 : size));
            w.Write((byte)0);
            w.Write((byte)0);
            w.Write((ushort)1);
            w.Write((ushort)32);
            w.Write(data.Length);
            w.Write(offset);
            offset += data.Length;
        }
        foreach (var (_, data) in entries) w.Write(data);
    }

    private static byte[] Dib(string svg, int size)
    {
        var pixels = Bgra(svg, size, size);
        var maskRow = (size + 31) / 32 * 4;
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(40);                 // BITMAPINFOHEADER.biSize
        w.Write(size);               // biWidth
        w.Write(size * 2);           // biHeight: XOR + AND masks
        w.Write((ushort)1);          // biPlanes
        w.Write((ushort)32);         // biBitCount
        w.Write(0);                  // BI_RGB
        w.Write(size * size * 4 + maskRow * size);
        w.Write(0);
        w.Write(0);
        w.Write(0);
        w.Write(0);
        for (var y = size - 1; y >= 0; y--) w.Write(pixels, y * size * 4, size * 4); // bottom-up
        w.Write(new byte[maskRow * size]);                                         // AND mask: alpha decides
        return ms.ToArray();
    }
}
