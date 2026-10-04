using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;

namespace Server.Custom.Pathing
{
    /// <summary>
    /// A radar-style picture of part of the world, with routes and problem spots drawn on.
    ///
    /// Here because coordinates are not a diagnosis. "Wedged at (1927, 1059) with all
    /// eight directions open" reads the same whether the walker is on a river bank, at
    /// the foot of a cliff or outside a locked gate, and each of those wants a different
    /// fix. Colours come from the client's radarcol.mul, so the picture matches what the
    /// in-game radar map shows.
    /// </summary>
    public sealed class MapImage : IDisposable
    {
        public static string Folder = System.IO.Path.Combine("Logs", "Pathing", "maps");

        /// <summary>Above this span, render land only, straight from the map file.</summary>
        public const int DetailMaxSpan = 400;

        private static int[] m_Palette;

        public readonly Map Map;
        public readonly int X1, Y1, X2, Y2;

        /// <summary>Exactly one of these is non-zero.</summary>
        public readonly int PixelsPerTile, TilesPerPixel;

        private readonly Bitmap m_Bitmap;
        private Graphics m_Graphics;
        private readonly Font m_Font = new Font("Consolas", 9f, FontStyle.Bold);
        private readonly List<string> m_Notes = new List<string>();

        private MapImage(Map map, int x1, int y1, int x2, int y2, int ppt, int tpp)
        {
            Map = map;
            X1 = x1;
            Y1 = y1;
            X2 = x2;
            Y2 = y2;
            PixelsPerTile = ppt;
            TilesPerPixel = tpp;

            var w = ppt > 0 ? (x2 - x1) * ppt : (x2 - x1 + tpp - 1) / tpp;
            var h = ppt > 0 ? (y2 - y1) * ppt : (y2 - y1 + tpp - 1) / tpp;

            m_Bitmap = new Bitmap(Math.Max(1, w), Math.Max(1, h), PixelFormat.Format32bppArgb);
        }

        public int Width { get { return m_Bitmap.Width; } }
        public int Height { get { return m_Bitmap.Height; } }

        // -- construction ---------------------------------------------------------

        public static MapImage Around(Map map, Point3D centre, int radius, int pixelsPerTile)
        {
            return Area(map, centre.X - radius, centre.Y - radius, centre.X + radius + 1, centre.Y + radius + 1,
                (radius * 2 + 1) * Math.Max(1, pixelsPerTile));
        }

        /// <summary>Picks detail or overview so the image is at most about maxPixels on a side.</summary>
        public static MapImage Area(Map map, int x1, int y1, int x2, int y2, int maxPixels)
        {
            x1 = Math.Max(0, x1);
            y1 = Math.Max(0, y1);
            x2 = Math.Min(map.Width, x2);
            y2 = Math.Min(map.Height, y2);

            var span = Math.Max(1, Math.Max(x2 - x1, y2 - y1));

            if (span <= DetailMaxSpan)
            {
                return Detail(map, x1, y1, x2, y2, Math.Max(1, Math.Min(12, maxPixels / span)));
            }

            return Overview(map, x1, y1, x2, y2, Math.Max(1, (span + maxPixels - 1) / maxPixels));
        }

        /// <summary>Land and statics, through TileMatrix. Small areas only.</summary>
        private static MapImage Detail(Map map, int x1, int y1, int x2, int y2, int ppt)
        {
            var img = new MapImage(map, x1, y1, x2, y2, ppt, 0);
            var w = img.Width;
            var px = new int[w * img.Height];

            for (var ty = y1; ty < y2; ty++)
            {
                for (var tx = x1; tx < x2; tx++)
                {
                    var land = map.Tiles.GetLandTile(tx, ty);
                    var color = Palette(land.ID & TileData.MaxLandValue);
                    var top = Int32.MinValue;

                    foreach (var s in map.Tiles.GetStaticTiles(tx, ty))
                    {
                        var t = s.Z + s.Height;

                        if (t >= top)
                        {
                            top = t;
                            color = Palette(0x4000 + (s.ID & TileData.MaxItemValue));
                        }
                    }

                    // Hill shading on bare ground. Without it mountains and flat grass
                    // are the same green, and "cannot climb that" is the thing to see.
                    if (top == Int32.MinValue && tx > 0 && ty > 0)
                    {
                        color = Shade(color, (land.Z - map.Tiles.GetLandTile(tx - 1, ty - 1).Z) * 5);
                    }

                    var ox = (tx - x1) * ppt;
                    var oy = (ty - y1) * ppt;

                    for (var dy = 0; dy < ppt; dy++)
                    {
                        var row = (oy + dy) * w;

                        for (var dx = 0; dx < ppt; dx++)
                        {
                            px[row + ox + dx] = color;
                        }
                    }
                }
            }

            img.Blit(px);

            return img;
        }

        /// <summary>Land only, sampled one tile per pixel-step, straight from the map file.</summary>
        private static MapImage Overview(Map map, int x1, int y1, int x2, int y2, int tpp)
        {
            var img = new MapImage(map, x1, y1, x2, y2, 0, tpp);
            var w = img.Width;
            var h = img.Height;
            var px = new int[w * h];

            var ids = new short[64];
            var zs = new sbyte[64];

            using (var reader = new LandReader(map))
            {
                for (var bx = x1 >> 3; bx <= (x2 - 1) >> 3; bx++)
                {
                    for (var by = y1 >> 3; by <= (y2 - 1) >> 3; by++)
                    {
                        if (!reader.Read(bx, by, ids, zs))
                        {
                            continue;
                        }

                        for (var i = 0; i < 64; i++)
                        {
                            var tx = (bx << 3) + (i & 0x7);
                            var ty = (by << 3) + (i >> 3);

                            if (tx < x1 || ty < y1 || tx >= x2 || ty >= y2 ||
                                (tx - x1) % tpp != 0 || (ty - y1) % tpp != 0)
                            {
                                continue;
                            }

                            var color = Palette(ids[i] & TileData.MaxLandValue);

                            if ((i & 0x7) > 0 && (i >> 3) > 0)
                            {
                                color = Shade(color, (zs[i] - zs[i - 9]) * 5);
                            }

                            var ox = (tx - x1) / tpp;
                            var oy = (ty - y1) / tpp;

                            if (ox < w && oy < h)
                            {
                                px[(oy * w) + ox] = color;
                            }
                        }
                    }
                }
            }

            img.Blit(px);

            return img;
        }

        /// <summary>
        /// Land only, magnified: whole pixels per tile, straight from the map file.
        ///
        /// <see cref="Detail"/> is the other way to get more than one pixel a tile, and it
        /// cannot do a facet: it walks statics through TileMatrix, which pins the block it
        /// touches, so twenty million tiles of it would pin the world. This gives up the
        /// statics and keeps the magnification, which is the trade a poster wants -- the
        /// land is context, and the thing being read is drawn on top.
        /// </summary>
        public static MapImage Land(Map map, int x1, int y1, int x2, int y2, int pixelsPerTile)
        {
            x1 = Math.Max(0, x1);
            y1 = Math.Max(0, y1);
            x2 = Math.Min(map.Width, x2);
            y2 = Math.Min(map.Height, y2);

            var ppt = Math.Max(1, pixelsPerTile);
            var img = new MapImage(map, x1, y1, x2, y2, ppt, 0);
            var w = img.Width;
            var h = img.Height;
            var px = new int[w * h];

            var ids = new short[64];
            var zs = new sbyte[64];

            using (var reader = new LandReader(map))
            {
                for (var bx = x1 >> 3; bx <= (x2 - 1) >> 3; bx++)
                {
                    for (var by = y1 >> 3; by <= (y2 - 1) >> 3; by++)
                    {
                        if (!reader.Read(bx, by, ids, zs))
                        {
                            continue;
                        }

                        for (var i = 0; i < 64; i++)
                        {
                            var tx = (bx << 3) + (i & 0x7);
                            var ty = (by << 3) + (i >> 3);

                            if (tx < x1 || ty < y1 || tx >= x2 || ty >= y2)
                            {
                                continue;
                            }

                            var color = Palette(ids[i] & TileData.MaxLandValue);

                            if ((i & 0x7) > 0 && (i >> 3) > 0)
                            {
                                color = Shade(color, (zs[i] - zs[i - 9]) * 5);
                            }

                            var ox = (tx - x1) * ppt;
                            var oy = (ty - y1) * ppt;

                            for (var dy = 0; dy < ppt; dy++)
                            {
                                var row = (oy + dy) * w;

                                for (var dx = 0; dx < ppt; dx++)
                                {
                                    px[row + ox + dx] = color;
                                }
                            }
                        }
                    }
                }
            }

            img.Blit(px);

            return img;
        }

        private void Blit(int[] px)
        {
            var data = m_Bitmap.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.WriteOnly,
                PixelFormat.Format32bppArgb);

            try
            {
                Marshal.Copy(px, 0, data.Scan0, px.Length);
            }
            finally
            {
                m_Bitmap.UnlockBits(data);
            }

            m_Graphics = Graphics.FromImage(m_Bitmap);
            m_Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            m_Graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        }

        // -- drawing --------------------------------------------------------------

        public PointF ToPixel(int x, int y)
        {
            return PixelsPerTile > 0
                ? new PointF((x - X1 + 0.5f) * PixelsPerTile, (y - Y1 + 0.5f) * PixelsPerTile)
                : new PointF((x - X1) / (float)TilesPerPixel, (y - Y1) / (float)TilesPerPixel);
        }

        public bool Contains(int x, int y, int margin)
        {
            return x >= X1 - margin && y >= Y1 - margin && x < X2 + margin && y < Y2 + margin;
        }

        /// <summary>
        /// A polyline through world tiles. Breaks the line wherever consecutive points are
        /// not neighbours, so a teleport or a gap in the data shows as a gap.
        /// </summary>
        public void Path(IList<Point3D> points, Color color, float width)
        {
            if (points == null || points.Count == 0)
            {
                return;
            }

            using (var pen = new Pen(color, width) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                var run = new List<PointF>();
                var last = new PointF(-99999, -99999);

                for (var i = 0; i < points.Count; i++)
                {
                    if (i > 0 && Math.Max(Math.Abs(points[i].X - points[i - 1].X), Math.Abs(points[i].Y - points[i - 1].Y)) > 8)
                    {
                        Flush(run, pen);
                    }

                    var q = ToPixel(points[i].X, points[i].Y);

                    if (run.Count > 0 && Math.Abs(q.X - last.X) < 1f && Math.Abs(q.Y - last.Y) < 1f)
                    {
                        continue;
                    }

                    run.Add(q);
                    last = q;
                }

                Flush(run, pen);
            }
        }

        private void Flush(List<PointF> run, Pen pen)
        {
            if (run.Count >= 2)
            {
                m_Graphics.DrawLines(pen, run.ToArray());
            }

            run.Clear();
        }

        public void Segment(Point3D a, Point3D b, Color color, float width)
        {
            using (var pen = new Pen(color, width))
            {
                m_Graphics.DrawLine(pen, ToPixel(a.X, a.Y), ToPixel(b.X, b.Y));
            }
        }

        public void Dot(Point3D p, Color color, float radius)
        {
            var q = ToPixel(p.X, p.Y);

            using (var fill = new SolidBrush(color))
            {
                m_Graphics.FillEllipse(fill, q.X - radius, q.Y - radius, radius * 2, radius * 2);
            }
        }

        /// <summary>
        /// Blend a colour over every pixel, chosen per world tile: ARGB, alpha 0 for none.
        /// For whole-map coverage, where drawing a million shapes would take minutes.
        /// </summary>
        public void Tint(Func<int, int, int> argbAt)
        {
            m_Graphics.Flush();

            var data = m_Bitmap.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.ReadWrite,
                PixelFormat.Format32bppArgb);

            try
            {
                var px = new int[Width * Height];
                Marshal.Copy(data.Scan0, px, 0, px.Length);

                for (var py = 0; py < Height; py++)
                {
                    for (var qx = 0; qx < Width; qx++)
                    {
                        var tx = PixelsPerTile > 0 ? X1 + (qx / PixelsPerTile) : X1 + (qx * TilesPerPixel);
                        var ty = PixelsPerTile > 0 ? Y1 + (py / PixelsPerTile) : Y1 + (py * TilesPerPixel);

                        var c = argbAt(tx, ty);
                        var a = (c >> 24) & 0xFF;

                        if (a == 0)
                        {
                            continue;
                        }

                        var i = (py * Width) + qx;
                        var d = px[i];

                        var r = ((((c >> 16) & 0xFF) * a) + (((d >> 16) & 0xFF) * (255 - a))) / 255;
                        var g = ((((c >> 8) & 0xFF) * a) + (((d >> 8) & 0xFF) * (255 - a))) / 255;
                        var b = (((c & 0xFF) * a) + ((d & 0xFF) * (255 - a))) / 255;

                        px[i] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
                    }
                }

                Marshal.Copy(px, 0, data.Scan0, px.Length);
            }
            finally
            {
                m_Bitmap.UnlockBits(data);
            }
        }

        public void Mark(Point3D p, Color color, string label)
        {
            var q = ToPixel(p.X, p.Y);
            var r = Math.Max(4f, PixelsPerTile * 0.8f);

            using (var fill = new SolidBrush(color))
            using (var edge = new Pen(Color.Black, 1.5f))
            {
                m_Graphics.FillEllipse(fill, q.X - r, q.Y - r, r * 2, r * 2);
                m_Graphics.DrawEllipse(edge, q.X - r, q.Y - r, r * 2, r * 2);
            }

            if (!String.IsNullOrEmpty(label))
            {
                Text(q.X + r + 2, q.Y - 7, label, color);
            }
        }

        public void Cross(Point3D p, Color color, string label)
        {
            var q = ToPixel(p.X, p.Y);
            var r = Math.Max(5f, PixelsPerTile * 1.2f);

            using (var pen = new Pen(color, 2.5f))
            {
                m_Graphics.DrawLine(pen, q.X - r, q.Y - r, q.X + r, q.Y + r);
                m_Graphics.DrawLine(pen, q.X - r, q.Y + r, q.X + r, q.Y - r);
            }

            if (!String.IsNullOrEmpty(label))
            {
                Text(q.X + r + 2, q.Y - 7, label, color);
            }
        }

        public void Text(float x, float y, string text, Color color)
        {
            using (var shadow = new SolidBrush(Color.FromArgb(220, 0, 0, 0)))
            using (var brush = new SolidBrush(color))
            {
                m_Graphics.DrawString(text, m_Font, shadow, x + 1, y + 1);
                m_Graphics.DrawString(text, m_Font, brush, x, y);
            }
        }

        /// <summary>
        /// Hands the surface to a caller drawing something this class has no name for.
        /// The coordinate translation is still <see cref="ToPixel"/>'s job.
        /// </summary>
        public void Draw(Action<Graphics> paint)
        {
            paint(m_Graphics);
        }

        /// <summary>A line for the caption box in the top left corner.</summary>
        public void Note(string text)
        {
            m_Notes.Add(text);
        }

        /// <summary>Writes Logs/Pathing/maps/&lt;name&gt;.png and returns the full path.</summary>
        public string Save(string name)
        {
            return Save(name, Folder);
        }

        /// <summary>Writes &lt;folder&gt;/&lt;name&gt;.png, under the shard directory, and returns the full path.</summary>
        public string Save(string name, string folder)
        {
            var scale = PixelsPerTile > 0
                ? String.Format("{0} px/tile", PixelsPerTile)
                : String.Format("{0} tiles/px", TilesPerPixel);

            m_Notes.Add(String.Format("{0} ({1},{2})-({3},{4}), {5}", Map, X1, Y1, X2, Y2, scale));

            var lineHeight = m_Font.GetHeight(m_Graphics) + 1;
            var boxWidth = 0f;

            foreach (var note in m_Notes)
            {
                boxWidth = Math.Max(boxWidth, m_Graphics.MeasureString(note, m_Font).Width);
            }

            using (var back = new SolidBrush(Color.FromArgb(170, 0, 0, 0)))
            {
                m_Graphics.FillRectangle(back, 0, 0, boxWidth + 8, (lineHeight * m_Notes.Count) + 6);
            }

            for (var i = 0; i < m_Notes.Count; i++)
            {
                Text(4, 3 + (i * lineHeight), m_Notes[i], Color.White);
            }

            foreach (var bad in System.IO.Path.GetInvalidFileNameChars())
            {
                name = name.Replace(bad, '_');
            }

            name = name.Replace(' ', '_').Replace(',', '_').Replace('(', '_').Replace(')', '_');

            var dir = System.IO.Path.Combine(Core.BaseDirectory, folder ?? Folder);
            Directory.CreateDirectory(dir);

            var file = System.IO.Path.Combine(dir, name + ".png");
            m_Bitmap.Save(file, ImageFormat.Png);

            return file;
        }

        public void Dispose()
        {
            if (m_Graphics != null)
            {
                m_Graphics.Dispose();
            }

            m_Font.Dispose();
            m_Bitmap.Dispose();
        }

        // -- colour ----------------------------------------------------------------

        private static int Palette(int index)
        {
            if (m_Palette == null)
            {
                LoadPalette();
            }

            return index >= 0 && index < m_Palette.Length ? m_Palette[index] : unchecked((int)0xFFFF00FF);
        }

        private static void LoadPalette()
        {
            var path = Core.FindDataFile("radarcol.mul");

            if (path == null || !File.Exists(path))
            {
                m_Palette = new int[0];
                return;
            }

            var bytes = File.ReadAllBytes(path);
            var palette = new int[bytes.Length / 2];

            for (var i = 0; i < palette.Length; i++)
            {
                var c = bytes[i * 2] | (bytes[(i * 2) + 1] << 8);

                var r = ((c >> 10) & 0x1F) * 255 / 31;
                var g = ((c >> 5) & 0x1F) * 255 / 31;
                var b = (c & 0x1F) * 255 / 31;

                palette[i] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
            }

            m_Palette = palette;
        }

        private static int Shade(int argb, int delta)
        {
            delta = Math.Max(-70, Math.Min(70, delta));

            var r = Math.Max(0, Math.Min(255, ((argb >> 16) & 0xFF) + delta));
            var g = Math.Max(0, Math.Min(255, ((argb >> 8) & 0xFF) + delta));
            var b = Math.Max(0, Math.Min(255, (argb & 0xFF) + delta));

            return unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
        }
    }
}
