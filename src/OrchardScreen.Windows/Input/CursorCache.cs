using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Input;
using OrchardScreen.Client;
using WinRT;

namespace OrchardScreen.Windows.Input;

internal sealed class CursorCache : IDisposable
{
    private readonly Dictionary<uint, (CursorShape Shape, float Scale, InputCursor Cursor)> entries = [];

    public InputCursor Get(CursorShape shape, float scale)
    {
        if (entries.TryGetValue(shape.Id, out var entry) && ReferenceEquals(entry.Shape, shape) && entry.Scale == scale)
            return entry.Cursor;
        var cursor = Create(shape, scale);
        entries[shape.Id] = (shape, scale, cursor);
        entry.Cursor?.Dispose();
        return cursor;
    }

    // Mac cursor geometry is in points. A native HCURSOR needs physical pixels,
    // independent of the zoom applied to the remote desktop.
    internal static (Rectangle Geometry, byte[] Bgra) Rasterize(CursorShape shape, float scale)
    {
        // Empty images use a transparent native cursor. A null ProtectedCursor
        // can inherit the arrow from an ancestor.
        if (shape.Bgra.IsEmpty) return (new(0, 0, 1, 1), new byte[4]);

        var r = shape.Geometry;
        var pixels = shape.Bgra.ToArray();
        // Premultiply before filtering so transparent pixels don't tint the edges.
        for (int i = 0; i < pixels.Length; i += 4)
            for (int c = i; c < i + 3; c++)
                pixels[c] = (byte)((pixels[c] * pixels[i + 3] + 127) / 255);

        int Scaled(int value) => (int)Math.Round(value * scale, MidpointRounding.AwayFromZero);
        int w = Scaled(r.Width), h = Scaled(r.Height);
        // Keep unusually large server-supplied images within the decoder's pixel budget.
        if (scale <= 1 || (long)w * h > (4 << 20)) return (r, pixels);
        var geometry = new Rectangle(Scaled(r.X), Scaled(r.Y), w, h);
        var result = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            var (y0, y1, fy) = Sample(y, r.Height, h);
            for (int x = 0; x < w; x++)
            {
                var (x0, x1, fx) = Sample(x, r.Width, w);
                for (int c = 0; c < 4; c++)
                {
                    double Row(int row) => double.Lerp(pixels[(row * r.Width + x0) * 4 + c],
                        pixels[(row * r.Width + x1) * 4 + c], fx);
                    result[(y * w + x) * 4 + c] = (byte)Math.Round(double.Lerp(Row(y0), Row(y1), fy));
                }
            }
        }
        return (geometry, result);

        static (int First, int Second, double Weight) Sample(int index, int source, int target)
        {
            double position = Math.Clamp((index + 0.5) * source / target - 0.5, 0, source - 1);
            int first = (int)position;
            return (first, Math.Min(first + 1, source - 1), position - first);
        }
    }

    private static unsafe InputCursor Create(CursorShape shape, float scale)
    {
        var (r, pixels) = Rasterize(shape, scale);
        int w = r.Width, h = r.Height;
        BitmapHeader header = new() { Size = 40, Width = w, Height = -h, Planes = 1, Bits = 32 };
        nint color = CreateDIBSection(0, ref header, 0, out var bits, 0, 0);
        if (color == 0) throw new Win32Exception();
        nint mask = 0, cursor = 0;
        try
        {
            pixels.CopyTo(new Span<byte>((void*)bits, checked(w * h * 4)));
            int stride = ((w + 15) / 16) * 2;
            var andMask = new byte[stride * h];
            for (int i = 0; i < w * h; i++)
                if (pixels[i * 4 + 3] == 0) andMask[i / w * stride + i % w / 8] |= (byte)(0x80 >> i % w % 8);
            mask = CreateBitmap(w, h, 1, 1, andMask);
            if (mask == 0) throw new Win32Exception();
            IconInfo info = new() { X = (uint)Math.Clamp(r.X, 0, w - 1), Y = (uint)Math.Clamp(r.Y, 0, h - 1),
                Mask = mask, Color = color };
            cursor = CreateIconIndirect(ref info);
            if (cursor == 0) throw new Win32Exception();
            using var factory = ActivationFactory.Get("Microsoft.UI.Input.InputCursor",
                new Guid("ac6f5065-90c4-46ce-beb7-05e138e54117"));
            nint self = factory.ThisPtr;
            // IInputCursorStaticsInterop inherits IInspectable (six ABI slots).
            var create = (delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)(*(nint**)self)[6];
            nint result = 0;
            Marshal.ThrowExceptionForHR(create(self, cursor, &result));
            try { return MarshalInspectable<InputCursor>.FromAbi(result); }
            finally { Marshal.Release(result); }
        }
        finally
        {
            if (cursor != 0) DestroyCursor(cursor); // CreateFromHCursor copies custom cursors
            if (mask != 0) DeleteObject(mask);
            DeleteObject(color);
        }
    }

    internal static Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap Overlay(CursorShape shape)
    {
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.WriteableBitmap(shape.Geometry.Width, shape.Geometry.Height);
        using var pixels = bitmap.PixelBuffer.AsStream();
        pixels.Write(Rasterize(shape, 1).Bgra);
        bitmap.Invalidate();
        return bitmap;
    }

    public void Dispose()
    {
        foreach (var entry in entries.Values) entry.Cursor.Dispose();
        entries.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageSize;
        public int XPels, YPels;
        public uint Colors, Important;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo { public int IsIcon; public uint X, Y; public nint Mask, Color; }
    [DllImport("gdi32", SetLastError = true)] private static extern nint CreateDIBSection(nint dc, ref BitmapHeader header, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32", SetLastError = true)] private static extern nint CreateBitmap(int width, int height, uint planes, uint bits, byte[] data);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint obj);
    [DllImport("user32", SetLastError = true)] private static extern nint CreateIconIndirect(ref IconInfo info);
    [DllImport("user32")] private static extern bool DestroyCursor(nint cursor);
}
