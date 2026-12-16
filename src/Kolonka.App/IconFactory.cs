using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace Kolonka.App;

/// <summary>Draws the tray/window icon (a plain speaker with sound waves) at runtime: no bitmap assets, nothing derived from AirPlay or Apple artwork.</summary>
internal static class IconFactory
{
    /// <param name="lightGlyph">White glyph (for dark taskbars) instead of near-black.</param>
    /// <param name="streaming">Adds a small green activity dot.</param>
    public static Icon CreateTrayIcon(bool lightGlyph, bool streaming)
    {
        int size = Math.Max(16, System.Windows.Forms.SystemInformation.SmallIconSize.Width);
        using var bmp = Draw(size, lightGlyph ? Color.White : Color.FromArgb(32, 32, 32), streaming);
        IntPtr h = bmp.GetHicon();
        try { return (Icon)Icon.FromHandle(h).Clone(); }
        finally { Native.DestroyIcon(h); }
    }

    public static BitmapSource CreateWindowIcon()
    {
        using var bmp = Draw(64, Color.FromArgb(10, 108, 255), false);
        IntPtr h = bmp.GetHicon();
        try { var src = Imaging.CreateBitmapSourceFromHIcon(h, System.Windows.Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()); src.Freeze(); return src; }
        finally { Native.DestroyIcon(h); }
    }

    private static Bitmap Draw(int size, Color glyph, bool dot)
    {
        var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);
        g.ScaleTransform(size / 32f, size / 32f);
        using var brush = new SolidBrush(glyph);
        g.FillPolygon(brush, new PointF[] { new(3, 12), new(9, 12), new(17, 5), new(17, 27), new(9, 20), new(3, 20) });
        using var pen = new Pen(glyph, 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawArc(pen, 11, 10, 12, 12, -50, 100);
        g.DrawArc(pen, 6, 5, 22, 22, -50, 100);
        if (dot)
        {
            using var green = new SolidBrush(Color.FromArgb(46, 204, 113));
            g.FillEllipse(green, 20, 20, 12, 12);
        }
        return bmp;
    }
}
