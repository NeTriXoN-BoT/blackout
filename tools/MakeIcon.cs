using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

// Draws the Blackout icon (a dark monitor with a crescent moon) and writes a multi-size .ico.
public static class MakeIcon
{
    static GraphicsPath Round(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    static Bitmap Draw(int s)
    {
        var bmp = new Bitmap(s, s, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);
            var frame = Color.FromArgb(255, 222, 228, 240);
            var screen = Color.FromArgb(255, 22, 26, 36);
            var moon = Color.FromArgb(255, 138, 180, 255);
            float stroke = Math.Max(1.2f, s / 14f);

            var body = new RectangleF(s * 0.05f, s * 0.10f, s * 0.90f, s * 0.62f);
            using (var path = Round(body, s * 0.08f))
            {
                using (var b = new SolidBrush(screen)) g.FillPath(b, path);
                using (var pen = new Pen(frame, stroke)) g.DrawPath(pen, path);
            }
            // crescent
            float cx = s * 0.47f, cy = s * 0.41f, r = s * 0.19f;
            using (var b = new SolidBrush(moon)) g.FillEllipse(b, cx - r, cy - r, r * 2, r * 2);
            float cx2 = cx + r * 0.55f, cy2 = cy - r * 0.40f, r2 = r * 0.86f;
            using (var b = new SolidBrush(screen)) g.FillEllipse(b, cx2 - r2, cy2 - r2, r2 * 2, r2 * 2);
            // stand
            using (var b = new SolidBrush(frame))
            {
                g.FillRectangle(b, s * 0.43f, s * 0.72f, s * 0.14f, s * 0.12f);
                using (var path = Round(new RectangleF(s * 0.26f, s * 0.83f, s * 0.48f, Math.Max(2f, s * 0.09f)), Math.Max(0.5f, s * 0.04f)))
                    g.FillPath(b, path);
            }
        }
        return bmp;
    }

    static byte[] Dib(Bitmap bmp)
    {
        int s = bmp.Width;
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(40); w.Write(s); w.Write(s * 2); w.Write((short)1); w.Write((short)32);
        w.Write(0); w.Write(0); w.Write(0); w.Write(0); w.Write(0); w.Write(0);
        for (int y = s - 1; y >= 0; y--)
            for (int x = 0; x < s; x++)
            {
                var c = bmp.GetPixel(x, y);
                w.Write(c.B); w.Write(c.G); w.Write(c.R); w.Write(c.A);
            }
        int maskRow = ((s + 31) / 32) * 4;
        w.Write(new byte[maskRow * s]);
        return ms.ToArray();
    }

    public static void Write(string path)
    {
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 256 };
        var images = new List<byte[]>();
        foreach (int s in sizes)
            using (var bmp = Draw(s))
            {
                if (s == 256) { var ms = new MemoryStream(); bmp.Save(ms, ImageFormat.Png); images.Add(ms.ToArray()); }
                else images.Add(Dib(bmp));
            }
        using (var f = new BinaryWriter(File.Create(path)))
        {
            f.Write((short)0); f.Write((short)1); f.Write((short)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                byte dim = (byte)(sizes[i] >= 256 ? 0 : sizes[i]);
                f.Write(dim); f.Write(dim); f.Write((byte)0); f.Write((byte)0);
                f.Write((short)1); f.Write((short)32);
                f.Write(images[i].Length); f.Write(offset);
                offset += images[i].Length;
            }
            foreach (var img in images) f.Write(img);
        }
        using (var bmp = Draw(256)) bmp.Save(Path.ChangeExtension(path, ".png"), ImageFormat.Png);
    }
}
