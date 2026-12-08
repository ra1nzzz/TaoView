param(
    [string]$OutDir = (Join-Path (Split-Path -Parent $PSScriptRoot) "release\extensions"),
    [string]$VerifySheetPath = ""
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$csCode = @'
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

public static class TaoObsidianIconRenderer
{
    private const int Canvas = 1024;
    private const float TileSize = 921.6f; // 90% matching IconCompositor
    private const float Cx = 512f;
    private const float Cy = 501.76f; // -1% upward optical bias above bottom shadow

    private static Bitmap CreateObsidianTile(Color glowColor, bool hasInnerBezel = false)
    {
        var bmp = new Bitmap(Canvas, Canvas, PixelFormat.Format32bppArgb);
        var rect = new Rectangle(0, 0, Canvas, Canvas);
        var data = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        byte[] bgra = new byte[data.Stride * Canvas];

        float halfA = TileSize * 0.5f;
        float shadowCy = Cy + Canvas * 0.028f;
        float shadowDecay = Canvas * 0.038f;
        float rimWidth = TileSize * 0.028f;
        float maxGlowRad = Canvas * 0.42f;
        const float expN = 4.2f;
        float aaWidth = 1.0f / halfA;

        for (int y = 0; y < Canvas; y++)
        {
            float py = y + 0.5f;
            float ny = (py - Cy) / halfA;
            float sy = (py - shadowCy) / halfA;
            float ay = MathF.Pow(MathF.Abs(ny), expN);
            float say = MathF.Pow(MathF.Abs(sy), expN);
            float relTop = Math.Clamp((py - (Cy - halfA)) / TileSize, 0f, 1f);

            float baseR = 39f + (18f - 39f) * relTop;
            float baseG = 44f + (21f - 44f) * relTop;
            float baseB = 61f + (31f - 61f) * relTop;
            float baseA = (242f + (248f - 242f) * relTop) / 255f;
            float sheen = relTop <= 0.34f ? (22f / 255f) * (1f - relTop / 0.34f) : 0f;
            float dyG = (py - Cy) / maxGlowRad;

            int row = y * data.Stride;
            for (int x = 0; x < Canvas; x++)
            {
                float px = x + 0.5f;
                float nx = (px - Cx) / halfA;
                float sx = (px - Cx) / halfA;

                float distNorm = MathF.Pow(MathF.Pow(MathF.Abs(nx), expN) + ay, 1f / expN);
                float cov = Math.Clamp((1f + aaWidth * 0.5f - distNorm) / aaWidth, 0f, 1f);

                float outR = 0f, outG = 0f, outB = 0f, outA = 0f;
                if (cov < 0.999f)
                {
                    float shNorm = MathF.Pow(MathF.Pow(MathF.Abs(sx), expN) + say, 1f / expN);
                    if (shNorm > 0.95f)
                    {
                        float outPx = Math.Max(0f, (shNorm - 1f) * halfA);
                        outA = (80f / 255f) * MathF.Exp(-MathF.Pow(outPx / shadowDecay, 1.45f)) * (1f - cov);
                    }
                }

                if (cov > 0.001f)
                {
                    float r = baseR, g = baseG, b = baseB, a = baseA;

                    // 18% radial brand-hue under-glow
                    float dxG = (px - Cx) / maxGlowRad;
                    float rG = MathF.Sqrt(dxG * dxG + dyG * dyG);
                    if (rG < 1f)
                    {
                        float ga = 0.22f * MathF.Pow(1f - rG, 1.75f);
                        r = r * (1f - ga) + glowColor.R * ga;
                        g = g * (1f - ga) + glowColor.G * ga;
                        b = b * (1f - ga) + glowColor.B * ga;
                    }

                    // Directional top-left specular bevel rim
                    float distInPx = Math.Max(0f, (1f - distNorm) * halfA);
                    if (distInPx < rimWidth * 3.2f)
                    {
                        float dir = Math.Clamp(0.5f - 0.35f * (nx + ny), 0f, 1f);
                        float rimPeak = 0.09f + 0.24f * dir;
                        float decay = MathF.Exp(-MathF.Pow(distInPx / rimWidth, 1.7f));
                        float rimA = Math.Clamp(rimPeak * decay, 0f, 0.36f);
                        float invR = 1f - rimA;
                        r = 255f * rimA + r * invR;
                        g = 255f * rimA + g * invR;
                        b = 255f * rimA + b * invR;
                        a = Math.Clamp(rimA + a * invR, 0f, 1f);
                    }

                    if (sheen > 0.001f)
                    {
                        float invS = 1f - sheen;
                        r = 255f * sheen + r * invS;
                        g = 255f * sheen + g * invS;
                        b = 255f * sheen + b * invS;
                    }

                    float tileA = a * cov;
                    float invT = 1f - tileA;
                    outR = r * tileA + outR * invT;
                    outG = g * tileA + outG * invT;
                    outB = b * tileA + outB * invT;
                    outA = tileA + outA * invT;
                }

                // Store straight ARGB for System.Drawing Graphics overlay
                int p = row + x * 4;
                if (outA > 0.003f)
                {
                    bgra[p] = (byte)Math.Clamp(outB / outA, 0, 255);
                    bgra[p + 1] = (byte)Math.Clamp(outG / outA, 0, 255);
                    bgra[p + 2] = (byte)Math.Clamp(outR / outA, 0, 255);
                    bgra[p + 3] = (byte)Math.Clamp(outA * 255f, 0, 255);
                }
            }
        }

        Marshal.Copy(bgra, 0, data.Scan0, bgra.Length);
        bmp.UnlockBits(data);
        return bmp;
    }

    private static GraphicsPath RoundedRect(float x, float y, float w, float h, float r)
    {
        var path = new GraphicsPath();
        float d = Math.Min(r * 2f, Math.Min(w, h));
        if (d <= 0.5f) { path.AddRectangle(new RectangleF(x, y, w, h)); return path; }
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static Brush Grad(RectangleF r, Color c1, Color c2, float angle = 90f)
        => new LinearGradientBrush(r, c1, c2, angle);

    private static void SaveDownsampled(Bitmap hiRes, string dstPath, int targetSize = 256)
    {
        using var dst = new Bitmap(targetSize, targetSize, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(dst))
        {
            g.Clear(Color.Transparent);
            g.CompositingMode = CompositingMode.SourceOver;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.DrawImage(hiRes, 0, 0, targetSize, targetSize);
        }
        dst.Save(dstPath, ImageFormat.Png);
    }

    public static void RenderIcon(string key, string dstPath)
    {
        Color glow = key switch
        {
            "start" => Color.FromArgb(59, 130, 246),
            "settings" => Color.FromArgb(148, 163, 184),
            "this-pc" => Color.FromArgb(56, 189, 248),
            "recycle-bin-empty" or "recycle-bin-full" => Color.FromArgb(100, 181, 246),
            "folder" => Color.FromArgb(245, 158, 11),
            "downloads" => Color.FromArgb(16, 185, 129),
            "document" => Color.FromArgb(148, 163, 184),
            "network" => Color.FromArgb(14, 165, 233),
            "file-pdf" => Color.FromArgb(239, 68, 68),
            "file-excel" => Color.FromArgb(16, 185, 129),
            "file-word" => Color.FromArgb(59, 130, 246),
            "file-code" => Color.FromArgb(139, 92, 246),
            "file-archive" => Color.FromArgb(245, 158, 11),
            "edge" => Color.FromArgb(14, 165, 233),
            "chrome" => Color.FromArgb(234, 179, 8),
            "terminal" => Color.FromArgb(16, 185, 129),
            "notepad" => Color.FromArgb(251, 146, 60),
            "vscode" => Color.FromArgb(56, 189, 248),
            "wechat" => Color.FromArgb(34, 197, 94),
            "utools" => Color.FromArgb(99, 102, 241),
            "herdr" => Color.FromArgb(236, 72, 153),
            "calculator" => Color.FromArgb(249, 115, 22),
            "calendar" => Color.FromArgb(239, 68, 68),
            "store" => Color.FromArgb(56, 189, 248),
            "mail" => Color.FromArgb(59, 130, 246),
            "music" => Color.FromArgb(244, 63, 94),
            "video-player" => Color.FromArgb(168, 85, 247),
            "photos" => Color.FromArgb(244, 114, 182),
            "camera-snip" => Color.FromArgb(56, 189, 248),
            "security" => Color.FromArgb(14, 165, 233),
            "control-panel" => Color.FromArgb(56, 189, 248),
            "task-manager" => Color.FromArgb(6, 182, 212),
            _ => Color.FromArgb(96, 165, 250)
        };

        using var tile = CreateObsidianTile(glow);
        using (var g = Graphics.FromImage(tile))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            DrawGlyph(g, key);
        }
        SaveDownsampled(tile, dstPath, 256);
    }

    private static void DrawDocBadge(Graphics g, Color c1, Color c2, string badgeMode)
    {
        var bodyRect = new RectangleF(282, 224, 460, 560);
        using var shadow = RoundedRect(290, 240, 460, 560, 56);
        using (var sb = new SolidBrush(Color.FromArgb(90, 0, 0, 0))) g.FillPath(sb, shadow);

        using var card = RoundedRect(bodyRect.X, bodyRect.Y, bodyRect.Width, bodyRect.Height, 56);
        using (var b = Grad(bodyRect, c1, c2, 135f)) g.FillPath(b, card);
        using (var rim = new Pen(Color.FromArgb(90, 255, 255, 255), 4f)) g.DrawPath(rim, card);

        if (badgeMode == "pdf")
        {
            using var p = new Pen(Color.White, 34f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            var gp = new GraphicsPath();
            gp.AddBezier(508, 336, 460, 460, 412, 570, 392, 618);
            gp.AddBezier(392, 618, 468, 576, 560, 548, 634, 568);
            gp.AddBezier(634, 568, 588, 502, 536, 412, 508, 336);
            g.DrawPath(p, gp);
        }
        else if (badgeMode == "excel")
        {
            using var pen = new Pen(Color.FromArgb(240, 255, 255, 255), 22f) { LineJoin = LineJoin.Round };
            using var box = RoundedRect(360, 346, 304, 304, 28);
            g.DrawPath(pen, box);
            g.DrawLine(pen, 512, 346, 512, 650);
            g.DrawLine(pen, 360, 448, 664, 448);
            g.DrawLine(pen, 360, 550, 664, 550);
        }
        else if (badgeMode == "word")
        {
            using var pen = new Pen(Color.White, 30f) { StartCap = LineCap.Round };
            g.DrawLine(pen, 368, 356, 656, 356);
            g.DrawLine(pen, 368, 434, 656, 434);
            g.DrawLine(pen, 368, 512, 656, 512);
            g.DrawLine(pen, 368, 590, 548, 590);
        }
        else if (badgeMode == "code")
        {
            using var pen = new Pen(Color.White, 34f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            g.DrawLines(pen, new[] { new PointF(430, 420), new PointF(348, 502), new PointF(430, 584) });
            g.DrawLines(pen, new[] { new PointF(594, 420), new PointF(676, 502), new PointF(594, 584) });
            g.DrawLine(pen, 536, 392, 488, 612);
        }
        else if (badgeMode == "archive")
        {
            using var pen = new Pen(Color.White, 28f) { StartCap = LineCap.Round };
            g.DrawLine(pen, 512, 232, 512, 610);
            using var toothB = new SolidBrush(Color.White);
            for (int ty = 270; ty <= 520; ty += 56)
            {
                using var t1 = RoundedRect(458, ty, 44, 24, 8);
                using var t2 = RoundedRect(522, ty + 26, 44, 24, 8);
                g.FillPath(toothB, t1);
                g.FillPath(toothB, t2);
            }
            using var pull = RoundedRect(468, 600, 88, 96, 22);
            g.FillPath(toothB, pull);
            using var hole = RoundedRect(492, 636, 40, 34, 10);
            using var hb = new SolidBrush(c2);
            g.FillPath(hb, hole);
        }
    }

    private static void DrawGlyph(Graphics g, string key)
    {
        switch (key)
        {
            case "start":
            {
                float sz = 216f, gap = 36f, sx = Cx - sz - gap * 0.5f, sy = Cy - sz - gap * 0.5f;
                var rects = new[] {
                    new RectangleF(sx, sy, sz, sz),
                    new RectangleF(sx + sz + gap, sy, sz, sz),
                    new RectangleF(sx, sy + sz + gap, sz, sz),
                    new RectangleF(sx + sz + gap, sy + sz + gap, sz, sz)
                };
                for (int i = 0; i < 4; i++)
                {
                    using var p = RoundedRect(rects[i].X, rects[i].Y, sz, sz, 44);
                    Color c1 = i == 0 ? Color.FromArgb(125, 211, 252) : Color.FromArgb(96, 165, 250);
                    Color c2 = i == 3 ? Color.FromArgb(29, 78, 216) : Color.FromArgb(37, 99, 235);
                    using var b = Grad(rects[i], c1, c2, 135f);
                    g.FillPath(b, p);
                }
                break;
            }
            case "settings":
            {
                g.TranslateTransform(Cx, Cy);
                using var gearPath = new GraphicsPath();
                int teeth = 8;
                for (int i = 0; i < teeth; i++)
                {
                    double a = i * Math.PI * 2.0 / teeth;
                    g.RotateTransform((float)(a * 180.0 / Math.PI));
                    using var tooth = RoundedRect(-52, -300, 104, 110, 26);
                    using var tb = Grad(new RectangleF(-52, -300, 104, 600), Color.FromArgb(241, 245, 249), Color.FromArgb(148, 163, 184), 90f);
                    g.FillPath(tb, tooth);
                    g.ResetTransform();
                    g.TranslateTransform(Cx, Cy);
                }
                using (var outer = Grad(new RectangleF(-230, -230, 460, 460), Color.FromArgb(248, 250, 252), Color.FromArgb(148, 163, 184), 135f))
                    g.FillEllipse(outer, -230, -230, 460, 460);
                using (var inner = new SolidBrush(Color.FromArgb(24, 28, 40)))
                    g.FillEllipse(inner, -138, -138, 276, 276);
                using (var ring = new Pen(Color.FromArgb(56, 189, 248), 18f))
                    g.DrawEllipse(ring, -102, -102, 204, 204);
                g.ResetTransform();
                break;
            }
            case "this-pc":
            {
                var scr = new RectangleF(228, 246, 568, 384);
                using var stand = RoundedRect(456, 626, 112, 86, 12);
                using (var sb = Grad(new RectangleF(456, 626, 112, 86), Color.FromArgb(203, 213, 225), Color.FromArgb(100, 116, 139), 90f)) g.FillPath(sb, stand);
                using var baseBar = RoundedRect(366, 700, 292, 42, 21);
                using (var bb = Grad(new RectangleF(366, 700, 292, 42), Color.FromArgb(226, 232, 240), Color.FromArgb(148, 163, 184), 90f)) g.FillPath(bb, baseBar);
                using var frame = RoundedRect(scr.X, scr.Y, scr.Width, scr.Height, 44);
                using (var fb = Grad(scr, Color.FromArgb(226, 232, 240), Color.FromArgb(148, 163, 184), 90f)) g.FillPath(fb, frame);
                var innerScr = new RectangleF(254, 272, 516, 332);
                using var sPath = RoundedRect(innerScr.X, innerScr.Y, innerScr.Width, innerScr.Height, 28);
                using (var scb = Grad(innerScr, Color.FromArgb(56, 189, 248), Color.FromArgb(37, 99, 235), 135f)) g.FillPath(scb, sPath);
                using var card1 = RoundedRect(292, 316, 220, 150, 18);
                using (var c1b = new SolidBrush(Color.FromArgb(140, 255, 255, 255))) g.FillPath(c1b, card1);
                using var card2 = RoundedRect(536, 366, 196, 140, 18);
                using (var c2b = new SolidBrush(Color.FromArgb(100, 255, 255, 255))) g.FillPath(c2b, card2);
                break;
            }
            case "recycle-bin-empty":
            case "recycle-bin-full":
            {
                if (key == "recycle-bin-full")
                {
                    using var p1 = RoundedRect(360, 228, 132, 160, 20);
                    using (var b1 = new SolidBrush(Color.FromArgb(96, 165, 250))) g.FillPath(b1, p1);
                    using var p2 = RoundedRect(468, 204, 140, 180, 20);
                    using (var b2 = new SolidBrush(Color.FromArgb(52, 211, 153))) g.FillPath(b2, p2);
                    using var p3 = RoundedRect(548, 242, 120, 150, 20);
                    using (var b3 = new SolidBrush(Color.FromArgb(251, 191, 36))) g.FillPath(b3, p3);
                }
                var bodyPts = new[] { new PointF(302, 310), new PointF(722, 310), new PointF(666, 756), new PointF(358, 756) };
                using var gp = new GraphicsPath();
                gp.AddPolygon(bodyPts);
                using (var bb = Grad(new RectangleF(302, 310, 420, 446), Color.FromArgb(210, 226, 232, 240), Color.FromArgb(190, 100, 116, 139), 110f))
                    g.FillPath(bb, gp);
                using var rim = RoundedRect(272, 274, 480, 56, 28);
                using (var rb = Grad(new RectangleF(272, 274, 480, 56), Color.FromArgb(241, 245, 249), Color.FromArgb(148, 163, 184), 90f))
                    g.FillPath(rb, rim);
                using var ribPen = new Pen(Color.FromArgb(120, 30, 41, 59), 20f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(ribPen, 416, 386, 430, 696);
                g.DrawLine(ribPen, 512, 386, 512, 696);
                g.DrawLine(ribPen, 608, 386, 594, 696);
                break;
            }
            case "folder":
            {
                using var backTab = RoundedRect(226, 260, 248, 110, 34);
                using (var bt = new SolidBrush(Color.FromArgb(217, 119, 6))) g.FillPath(bt, backTab);
                using var back = RoundedRect(226, 300, 572, 410, 46);
                using (var bk = new SolidBrush(Color.FromArgb(217, 119, 6))) g.FillPath(bk, back);
                var frontR = new RectangleF(226, 342, 572, 396);
                using var front = RoundedRect(frontR.X, frontR.Y, frontR.Width, frontR.Height, 48);
                using (var fb = Grad(frontR, Color.FromArgb(253, 224, 71), Color.FromArgb(234, 140, 20), 115f)) g.FillPath(fb, front);
                using (var hi = new Pen(Color.FromArgb(120, 255, 255, 255), 6f)) g.DrawPath(hi, front);
                break;
            }
            case "downloads":
            {
                using var trayPen = new Pen(Color.FromArgb(226, 232, 240), 42f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                g.DrawLines(trayPen, new[] { new PointF(286, 590), new PointF(286, 720), new PointF(738, 720), new PointF(738, 590) });
                using var arrPen = new Pen(Color.FromArgb(52, 211, 153), 52f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                g.DrawLine(arrPen, 512, 240, 512, 590);
                g.DrawLines(arrPen, new[] { new PointF(364, 462), new PointF(512, 608), new PointF(660, 462) });
                break;
            }
            case "document":
                DrawDocBadge(g, Color.FromArgb(248, 250, 252), Color.FromArgb(203, 213, 225), "word");
                break;
            case "file-pdf":
                DrawDocBadge(g, Color.FromArgb(248, 113, 113), Color.FromArgb(220, 38, 38), "pdf");
                break;
            case "file-excel":
                DrawDocBadge(g, Color.FromArgb(52, 211, 153), Color.FromArgb(5, 150, 105), "excel");
                break;
            case "file-word":
                DrawDocBadge(g, Color.FromArgb(96, 165, 250), Color.FromArgb(37, 99, 235), "word");
                break;
            case "file-code":
                DrawDocBadge(g, Color.FromArgb(167, 139, 250), Color.FromArgb(109, 40, 217), "code");
                break;
            case "file-archive":
                DrawDocBadge(g, Color.FromArgb(251, 191, 36), Color.FromArgb(217, 119, 6), "archive");
                break;
            case "network":
            {
                var r = new RectangleF(248, 238, 528, 528);
                using (var gb = Grad(r, Color.FromArgb(56, 189, 248), Color.FromArgb(29, 78, 216), 135f))
                    g.FillEllipse(gb, r);
                using var gridPen = new Pen(Color.FromArgb(210, 255, 255, 255), 16f);
                g.DrawEllipse(gridPen, r);
                g.DrawEllipse(gridPen, 380, 238, 264, 528);
                g.DrawLine(gridPen, 248, 502, 776, 502);
                g.DrawArc(gridPen, 286, 336, 452, 130, 15, 150);
                g.DrawArc(gridPen, 286, 536, 452, 130, 195, 150);
                break;
            }
            case "edge":
            {
                var r = new RectangleF(242, 232, 540, 540);
                using (var eb = Grad(r, Color.FromArgb(52, 211, 153), Color.FromArgb(29, 78, 216), 125f))
                    g.FillEllipse(eb, r);
                using (var cut = new SolidBrush(Color.FromArgb(22, 26, 39)))
                    g.FillEllipse(cut, 386, 386, 252, 252);
                using var sw = new Pen(Color.FromArgb(56, 189, 248), 94f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawArc(sw, 290, 280, 444, 444, 170, 220);
                break;
            }
            case "chrome":
            {
                var r = new RectangleF(242, 232, 540, 540);
                using (var bRed = new SolidBrush(Color.FromArgb(239, 68, 68))) g.FillPie(bRed, r.X, r.Y, r.Width, r.Height, 210, 120);
                using (var bYel = new SolidBrush(Color.FromArgb(250, 204, 21))) g.FillPie(bYel, r.X, r.Y, r.Width, r.Height, 330, 120);
                using (var bGrn = new SolidBrush(Color.FromArgb(34, 197, 94))) g.FillPie(bGrn, r.X, r.Y, r.Width, r.Height, 90, 120);
                using (var wRing = new SolidBrush(Color.White)) g.FillEllipse(wRing, Cx - 134, Cy - 134, 268, 268);
                using (var bCore = Grad(new RectangleF(Cx - 104, Cy - 104, 208, 208), Color.FromArgb(96, 165, 250), Color.FromArgb(37, 99, 235), 135f))
                    g.FillEllipse(bCore, Cx - 104, Cy - 104, 208, 208);
                break;
            }
            case "terminal":
            {
                using var bezel = RoundedRect(216, 254, 592, 496, 62);
                using (var bz = new SolidBrush(Color.FromArgb(14, 18, 26))) g.FillPath(bz, bezel);
                using (var bPen = new Pen(Color.FromArgb(60, 255, 255, 255), 6f)) g.DrawPath(bPen, bezel);
                using var promptPen = new Pen(Color.FromArgb(52, 211, 153), 46f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                g.DrawLines(promptPen, new[] { new PointF(318, 392), new PointF(448, 492), new PointF(318, 592) });
                using var barPen = new Pen(Color.FromArgb(110, 231, 183), 46f) { StartCap = LineCap.Round };
                g.DrawLine(barPen, 498, 596, 678, 596);
                break;
            }
            case "notepad":
            {
                var pad = new RectangleF(268, 234, 460, 540);
                using var padP = RoundedRect(pad.X, pad.Y, pad.Width, pad.Height, 50);
                using (var pb = Grad(pad, Color.FromArgb(248, 250, 252), Color.FromArgb(219, 234, 254), 135f)) g.FillPath(pb, padP);
                using var topBar = RoundedRect(268, 234, 460, 96, 50);
                using (var tb = Grad(new RectangleF(268, 234, 460, 96), Color.FromArgb(96, 165, 250), Color.FromArgb(59, 130, 246), 90f)) g.FillPath(tb, topBar);
                using var linePen = new Pen(Color.FromArgb(148, 163, 184), 22f) { StartCap = LineCap.Round };
                g.DrawLine(linePen, 336, 420, 628, 420);
                g.DrawLine(linePen, 336, 500, 628, 500);
                g.DrawLine(linePen, 336, 580, 520, 580);
                using var penB = new Pen(Color.FromArgb(249, 115, 22), 48f) { StartCap = LineCap.Round };
                g.DrawLine(penB, 760, 412, 578, 686);
                break;
            }
            case "vscode":
            {
                using var p1 = new Pen(Color.FromArgb(56, 189, 248), 66f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                using var p2 = new Pen(Color.FromArgb(2, 132, 199), 66f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                g.DrawLine(p2, 290, 396, 678, 692);
                g.DrawLine(p1, 290, 608, 678, 312);
                g.DrawLine(p1, 678, 312, 678, 692);
                break;
            }
            case "wechat":
            {
                var b1 = new RectangleF(236, 276, 386, 314);
                using (var br1 = Grad(b1, Color.FromArgb(74, 222, 128), Color.FromArgb(22, 163, 74), 135f))
                    g.FillEllipse(br1, b1);
                var b2 = new RectangleF(440, 428, 344, 280);
                using (var br2 = Grad(b2, Color.FromArgb(134, 239, 172), Color.FromArgb(34, 197, 94), 135f))
                    g.FillEllipse(br2, b2);
                using var eye = new SolidBrush(Color.FromArgb(20, 83, 45));
                g.FillEllipse(eye, 356, 382, 42, 42);
                g.FillEllipse(eye, 470, 382, 42, 42);
                g.FillEllipse(eye, 548, 526, 34, 34);
                g.FillEllipse(eye, 646, 526, 34, 34);
                break;
            }
            case "utools":
            {
                var r = new RectangleF(248, 242, 528, 520);
                using var p = RoundedRect(r.X, r.Y, r.Width, r.Height, 180);
                using (var ub = Grad(r, Color.FromArgb(129, 140, 248), Color.FromArgb(67, 56, 202), 135f)) g.FillPath(ub, p);
                using var visor = RoundedRect(344, 366, 336, 212, 92);
                using (var vb = new SolidBrush(Color.FromArgb(15, 23, 42))) g.FillPath(vb, visor);
                using var glow = new SolidBrush(Color.FromArgb(56, 189, 248));
                g.FillEllipse(glow, 404, 444, 52, 52);
                g.FillEllipse(glow, 568, 444, 52, 52);
                break;
            }
            case "herdr":
            {
                var r = new RectangleF(252, 242, 520, 520);
                using var pen = new Pen(Color.FromArgb(244, 114, 182), 34f);
                g.DrawEllipse(pen, r);
                using var horn = new Pen(Color.FromArgb(192, 132, 252), 42f) { StartCap = LineCap.Round };
                g.DrawArc(horn, 332, 346, 180, 180, 180, 180);
                g.DrawArc(horn, 512, 346, 180, 180, 180, 180);
                g.DrawLine(horn, 512, 436, 512, 666);
                break;
            }
            case "calculator":
            {
                var r = new RectangleF(276, 224, 472, 556);
                using var body = RoundedRect(r.X, r.Y, r.Width, r.Height, 56);
                using (var bb = Grad(r, Color.FromArgb(51, 65, 85), Color.FromArgb(30, 41, 59), 135f)) g.FillPath(bb, body);
                using var scr = RoundedRect(324, 272, 376, 108, 24);
                using (var sb = new SolidBrush(Color.FromArgb(15, 23, 42))) g.FillPath(sb, scr);
                using var btnB = new SolidBrush(Color.FromArgb(226, 232, 240));
                using var eqB = Grad(new RectangleF(568, 566, 128, 168), Color.FromArgb(251, 146, 60), Color.FromArgb(234, 88, 12), 135f);
                for (int row = 0; row < 3; row++)
                {
                    for (int col = 0; col < 3; col++)
                    {
                        if (col == 2 && row >= 1) continue;
                        g.FillEllipse(btnB, 332 + col * 124, 424 + row * 112, 86, 86);
                    }
                }
                using var eq = RoundedRect(580, 536, 98, 198, 44);
                g.FillPath(eqB, eq);
                break;
            }
            case "calendar":
            {
                var r = new RectangleF(248, 250, 528, 512);
                using var card = RoundedRect(r.X, r.Y, r.Width, r.Height, 62);
                using (var cb = new SolidBrush(Color.FromArgb(248, 250, 252))) g.FillPath(cb, card);
                using var hdr = RoundedRect(248, 250, 528, 134, 62);
                using (var hb = Grad(new RectangleF(248, 250, 528, 134), Color.FromArgb(248, 113, 113), Color.FromArgb(220, 38, 38), 90f)) g.FillPath(hb, hdr);
                using var dot = new SolidBrush(Color.FromArgb(100, 116, 139));
                using var hiDot = new SolidBrush(Color.FromArgb(239, 68, 68));
                for (int ry = 0; ry < 3; ry++)
                    for (int cx = 0; cx < 4; cx++)
                        g.FillEllipse((ry == 1 && cx == 2) ? hiDot : dot, 324 + cx * 102, 442 + ry * 96, 56, 56);
                break;
            }
            case "store":
            {
                using var hPen = new Pen(Color.FromArgb(226, 232, 240), 36f) { StartCap = LineCap.Round };
                g.DrawArc(hPen, 412, 210, 200, 170, 180, 180);
                var bagR = new RectangleF(268, 306, 488, 442);
                using var bag = RoundedRect(bagR.X, bagR.Y, bagR.Width, bagR.Height, 56);
                using (var bb = Grad(bagR, Color.FromArgb(56, 189, 248), Color.FromArgb(37, 99, 235), 135f)) g.FillPath(bb, bag);
                using var wb = new SolidBrush(Color.White);
                g.FillRectangle(wb, 434, 446, 70, 70);
                g.FillRectangle(wb, 520, 446, 70, 70);
                g.FillRectangle(wb, 434, 532, 70, 70);
                g.FillRectangle(wb, 520, 532, 70, 70);
                break;
            }
            case "mail":
            {
                var r = new RectangleF(228, 302, 568, 400);
                using var env = RoundedRect(r.X, r.Y, r.Width, r.Height, 52);
                using (var eb = Grad(r, Color.FromArgb(96, 165, 250), Color.FromArgb(37, 99, 235), 135f)) g.FillPath(eb, env);
                using var flap = new Pen(Color.White, 34f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                g.DrawLines(flap, new[] { new PointF(264, 342), new PointF(512, 526), new PointF(760, 342) });
                break;
            }
            case "music":
            {
                using var mb = Grad(new RectangleF(276, 244, 472, 520), Color.FromArgb(251, 113, 133), Color.FromArgb(225, 29, 72), 135f);
                using var stem = new Pen(mb, 54f) { StartCap = LineCap.Round, LineJoin = LineJoin.Round };
                g.DrawLines(stem, new[] { new PointF(406, 622), new PointF(406, 306), new PointF(684, 258), new PointF(684, 574) });
                g.FillEllipse(mb, 272, 558, 164, 152);
                g.FillEllipse(mb, 550, 510, 164, 152);
                break;
            }
            case "video-player":
            {
                var r = new RectangleF(248, 256, 528, 492);
                using var card = RoundedRect(r.X, r.Y, r.Width, r.Height, 88);
                using (var vb = Grad(r, Color.FromArgb(129, 140, 248), Color.FromArgb(236, 72, 153), 135f)) g.FillPath(vb, card);
                var tri = new[] { new PointF(442, 376), new PointF(648, 502), new PointF(442, 628) };
                using var wb = new SolidBrush(Color.White);
                g.FillPolygon(wb, tri);
                break;
            }
            case "photos":
            {
                Color[] cols = {
                    Color.FromArgb(248, 113, 113), Color.FromArgb(251, 146, 60), Color.FromArgb(250, 204, 21),
                    Color.FromArgb(52, 211, 153), Color.FromArgb(56, 189, 248), Color.FromArgb(167, 139, 250)
                };
                for (int i = 0; i < 6; i++)
                {
                    g.TranslateTransform(Cx, Cy);
                    g.RotateTransform(i * 60f);
                    using var petal = RoundedRect(-62, -264, 124, 208, 62);
                    using var pb = new SolidBrush(Color.FromArgb(228, cols[i]));
                    g.FillPath(pb, petal);
                    g.ResetTransform();
                }
                using var core = new SolidBrush(Color.White);
                g.FillEllipse(core, Cx - 46, Cy - 46, 92, 92);
                break;
            }
            case "camera-snip":
            {
                using var top = RoundedRect(402, 254, 220, 76, 26);
                using (var tb = new SolidBrush(Color.FromArgb(203, 213, 225))) g.FillPath(tb, top);
                var bodyR = new RectangleF(236, 306, 552, 408);
                using var body = RoundedRect(bodyR.X, bodyR.Y, bodyR.Width, bodyR.Height, 68);
                using (var bb = Grad(bodyR, Color.FromArgb(241, 245, 249), Color.FromArgb(148, 163, 184), 135f)) g.FillPath(bb, body);
                using var ring = new SolidBrush(Color.FromArgb(15, 23, 42));
                g.FillEllipse(ring, Cx - 142, 368, 284, 284);
                using var lens = Grad(new RectangleF(Cx - 104, 406, 208, 208), Color.FromArgb(56, 189, 248), Color.FromArgb(29, 78, 216), 135f);
                g.FillEllipse(lens, Cx - 104, 406, 208, 208);
                break;
            }
            case "security":
            {
                var pts = new[] {
                    new PointF(512, 224), new PointF(744, 306), new PointF(714, 548),
                    new PointF(512, 764), new PointF(310, 548), new PointF(280, 306)
                };
                using var gp = new GraphicsPath();
                gp.AddPolygon(pts);
                using (var sb = Grad(new RectangleF(280, 224, 464, 540), Color.FromArgb(56, 189, 248), Color.FromArgb(37, 99, 235), 135f))
                    g.FillPath(sb, gp);
                using var chk = new Pen(Color.White, 48f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                g.DrawLines(chk, new[] { new PointF(404, 496), new PointF(484, 574), new PointF(630, 412) });
                break;
            }
            case "control-panel":
            {
                using var pill1 = RoundedRect(256, 304, 512, 168, 84);
                using (var p1b = Grad(new RectangleF(256, 304, 512, 168), Color.FromArgb(56, 189, 248), Color.FromArgb(37, 99, 235), 90f)) g.FillPath(p1b, pill1);
                using var wb = new SolidBrush(Color.White);
                g.FillEllipse(wb, 624, 330, 116, 116);

                using var pill2 = RoundedRect(256, 532, 512, 168, 84);
                using (var p2b = new SolidBrush(Color.FromArgb(71, 85, 105))) g.FillPath(p2b, pill2);
                g.FillEllipse(wb, 284, 558, 116, 116);
                break;
            }
            case "task-manager":
            {
                using var gridPen = new Pen(Color.FromArgb(40, 255, 255, 255), 8f);
                for (int gy = 320; gy <= 680; gy += 120) g.DrawLine(gridPen, 240, gy, 784, gy);
                using var pulsePen = new Pen(Color.FromArgb(34, 211, 238), 44f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                g.DrawLines(pulsePen, new[] {
                    new PointF(228, 534), new PointF(348, 534), new PointF(428, 326),
                    new PointF(518, 692), new PointF(604, 418), new PointF(666, 534), new PointF(796, 534)
                });
                break;
            }
        }
    }
}
'@

$refAsms = [AppDomain]::CurrentDomain.GetAssemblies() |
    Where-Object { -not $_.IsDynamic -and ($_.GetName().Name -like "System.Drawing*" -or $_.GetName().Name -like "System.Private.Windows*") } |
    ForEach-Object { $_.Location } |
    Select-Object -Unique
Add-Type -TypeDefinition $csCode -ReferencedAssemblies $refAsms

$packId = "tao-obsidian"
$packVersion = "1.0.0"
$packDir = Join-Path $OutDir $packId
$iconsDir = Join-Path $packDir "icons"
if (Test-Path $packDir) { Remove-Item -Recurse -Force $packDir }
New-Item -ItemType Directory -Path $iconsDir -Force | Out-Null

$specs = @(
    @{ key = "start"; kinds = @("StartMenu"); uris = @(); exes = @(); aumids = @(); exts = @(); names = @(); excludePwa = $false },
    @{ key = "settings"; kinds = @("WindowsSettings", "Settings"); uris = @("ms-settings:"); exes = @("SystemSettings.exe"); aumids = @(); exts = @(); names = @("Windows 设置", "Settings", "设置"); excludePwa = $false },
    @{ key = "this-pc"; kinds = @("ThisPC"); uris = @("shell:MyComputerFolder"); exes = @(); aumids = @(); exts = @(); names = @("此电脑", "This PC"); excludePwa = $false },
    @{ key = "recycle-bin-empty"; kinds = @("RecycleBinEmpty"); uris = @(); exes = @(); aumids = @(); exts = @(); names = @(); excludePwa = $false },
    @{ key = "recycle-bin-full"; kinds = @("RecycleBin", "RecycleBinFull"); uris = @("shell:RecycleBinFolder"); exes = @(); aumids = @(); exts = @(); names = @("回收站", "Recycle Bin"); excludePwa = $false },
    @{ key = "folder"; kinds = @("Folder", "Directory"); uris = @(); exes = @("explorer.exe"); aumids = @(); exts = @(); names = @("文件资源管理器", "File Explorer"); excludePwa = $false },
    @{ key = "downloads"; kinds = @("DownloadsFolder"); uris = @(); exes = @(); aumids = @(); exts = @(); names = @("下载", "Downloads"); excludePwa = $false },
    @{ key = "document"; kinds = @("DocumentsFolder"); uris = @(); exes = @(); aumids = @(); exts = @(); names = @("文档", "Documents"); excludePwa = $false },
    @{ key = "network"; kinds = @("Network"); uris = @("shell:NetworkPlacesFolder"); exes = @(); aumids = @(); exts = @(); names = @("网络", "Network"); excludePwa = $false },
    @{ key = "file-pdf"; kinds = @(); uris = @(); exes = @(); aumids = @(); exts = @(".pdf"); names = @(); excludePwa = $false },
    @{ key = "file-excel"; kinds = @(); uris = @(); exes = @(); aumids = @(); exts = @(".xlsx", ".xls", ".csv"); names = @(); excludePwa = $false },
    @{ key = "file-word"; kinds = @(); uris = @(); exes = @(); aumids = @(); exts = @(".docx", ".doc", ".rtf"); names = @(); excludePwa = $false },
    @{ key = "file-code"; kinds = @(); uris = @(); exes = @(); aumids = @(); exts = @(".md", ".json", ".xml", ".html", ".yaml", ".yml", ".cs", ".rs", ".ts", ".py"); names = @(); excludePwa = $false },
    @{ key = "file-archive"; kinds = @(); uris = @(); exes = @(); aumids = @(); exts = @(".zip", ".rar", ".7z", ".tar", ".gz"); names = @(); excludePwa = $false },
    @{ key = "edge"; kinds = @(); uris = @(); exes = @("msedge.exe"); aumids = @(); exts = @(); names = @("Microsoft Edge"); excludePwa = $true },
    @{ key = "chrome"; kinds = @(); uris = @(); exes = @("chrome.exe"); aumids = @(); exts = @(); names = @("Google Chrome", "Chrome"); excludePwa = $true },
    @{ key = "terminal"; kinds = @(); uris = @(); exes = @("wt.exe", "WindowsTerminal.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "OpenConsole.exe"); aumids = @("Microsoft.WindowsTerminal_"); exts = @(); names = @("终端", "Windows Terminal", "Terminal", "命令提示符", "PowerShell"); excludePwa = $false },
    @{ key = "notepad"; kinds = @(); uris = @(); exes = @("notepad.exe"); aumids = @("Microsoft.WindowsNotepad_"); exts = @(".txt", ".log", ".ini"); names = @("记事本", "Notepad"); excludePwa = $false },
    @{ key = "vscode"; kinds = @(); uris = @(); exes = @("Code.exe", "Code - Insiders.exe"); aumids = @(); exts = @(); names = @("Visual Studio Code", "VS Code", "VSCode"); excludePwa = $false },
    @{ key = "wechat"; kinds = @(); uris = @(); exes = @("WeChat.exe", "Weixin.exe"); aumids = @(); exts = @(); names = @("微信", "WeChat"); excludePwa = $false },
    @{ key = "utools"; kinds = @(); uris = @(); exes = @("uTools.exe"); aumids = @(); exts = @(); names = @("uTools"); excludePwa = $false },
    @{ key = "herdr"; kinds = @(); uris = @(); exes = @("herdr.exe"); aumids = @(); exts = @(); names = @("Herdr"); excludePwa = $false },
    @{ key = "calculator"; kinds = @(); uris = @(); exes = @("CalculatorApp.exe", "calc.exe"); aumids = @("Microsoft.WindowsCalculator_"); exts = @(); names = @("计算器", "Calculator"); excludePwa = $false },
    @{ key = "calendar"; kinds = @(); uris = @(); exes = @("HxCalendarAppImm.exe"); aumids = @("microsoft.windowscommunicationsapps_"); exts = @(); names = @("日历", "Calendar"); excludePwa = $false },
    @{ key = "store"; kinds = @(); uris = @(); exes = @("WinStore.App.exe"); aumids = @("Microsoft.WindowsStore_"); exts = @(); names = @("Microsoft Store", "应用商店"); excludePwa = $false },
    @{ key = "mail"; kinds = @(); uris = @(); exes = @("olk.exe", "OUTLOOK.EXE", "HxOutlook.exe", "Foxmail.exe", "thunderbird.exe"); aumids = @("Microsoft.OutlookForWindows_"); exts = @(); names = @("邮件", "Mail", "Outlook"); excludePwa = $false },
    @{ key = "music"; kinds = @(); uris = @(); exes = @("cloudmusic.exe", "QQMusic.exe", "Spotify.exe", "foobar2000.exe"); aumids = @("Microsoft.ZuneMusic_"); exts = @(".mp3", ".wav", ".flac", ".aac", ".m4a", ".ogg"); names = @("音乐", "Music", "网易云音乐", "QQ音乐"); excludePwa = $false },
    @{ key = "video-player"; kinds = @(); uris = @(); exes = @("vlc.exe", "PotPlayerMini64.exe", "PotPlayerMini.exe", "mpv.exe", "wmplayer.exe", "FomoPlayer.exe"); aumids = @("Microsoft.ZuneVideo_", "Microsoft.WindowsMediaPlayer"); exts = @(".mp4", ".mkv", ".avi", ".mov", ".webm", ".flv", ".wmv"); names = @("电影和电视", "媒体播放器", "视频播放器"); excludePwa = $false },
    @{ key = "photos"; kinds = @(); uris = @(); exes = @("Photos.exe", "PhotosApp.exe"); aumids = @("Microsoft.Windows.Photos_"); exts = @(".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".svg", ".heic"); names = @("照片", "图库", "Photos"); excludePwa = $false },
    @{ key = "camera-snip"; kinds = @(); uris = @(); exes = @("WindowsCamera.exe", "SnippingTool.exe", "ScreenClippingHost.exe", "ScreenSketch.exe"); aumids = @("Microsoft.WindowsCamera_", "Microsoft.ScreenSketch_"); exts = @(); names = @("相机", "截图工具", "Camera", "Snipping Tool"); excludePwa = $false },
    @{ key = "security"; kinds = @(); uris = @(); exes = @("SecHealthUI.exe", "MSASCui.exe"); aumids = @("Microsoft.SecHealthUI_"); exts = @(); names = @("Windows 安全中心", "安全中心", "Windows Security"); excludePwa = $false },
    @{ key = "control-panel"; kinds = @(); uris = @(); exes = @("control.exe"); aumids = @(); exts = @(); names = @("控制面板", "Control Panel"); excludePwa = $false },
    @{ key = "task-manager"; kinds = @(); uris = @(); exes = @("Taskmgr.exe", "perfmon.exe", "resmon.exe"); aumids = @(); exts = @(); names = @("任务管理器", "Task Manager", "性能监视器"); excludePwa = $false }
)

$rules = @()
foreach ($s in $specs) {
    $fileName = "$($s.key).png"
    $dstPath = Join-Path $iconsDir $fileName
    [TaoObsidianIconRenderer]::RenderIcon($s.key, $dstPath)
    $rules += [ordered]@{
        iconFile = "icons/$fileName"
        kinds = @($s.kinds)
        uris = @($s.uris)
        exeNames = @($s.exes)
        aumidPrefixes = @($s.aumids)
        extensions = @($s.exts)
        displayNames = @($s.names)
        excludeStandalonePwa = [bool]$s.excludePwa
    }
}
Write-Output ("Generated {0} vector icons." -f $specs.Count)

$extJson = [ordered]@{
    schemaVersion = 1
    id = $packId
    kind = "icon-pack"
    name = "Tao Obsidian 黑曜石流光图标包"
    version = $packVersion
    author = "弈韬"
    description = "33 枚 4x 超采样纯矢量黑曜石 Squircle 图标，零二次玻璃套娃、高对比品牌色、按类型区分 PDF/Excel/Word/代码/压缩包。"
    minAppVersion = "2.4.14"
    arch = "any"
    capabilities = @("icon-pack")
    iconPackManifestPath = "manifest.json"
} | ConvertTo-Json -Depth 6

$manifestJson = [ordered]@{
    schemaVersion = 1
    id = $packId
    name = "Tao Obsidian 黑曜石流光图标包"
    version = $packVersion
    author = "弈韬"
    compositeWithGlassTile = $false
    fallbackStyle = "DarkObsidian"
    previewIcons = @("icons/start.png", "icons/folder.png", "icons/edge.png", "icons/vscode.png", "icons/wechat.png", "icons/terminal.png")
    rules = $rules
} | ConvertTo-Json -Depth 6

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText((Join-Path $packDir "extension.json"), $extJson, $utf8NoBom)
[System.IO.File]::WriteAllText((Join-Path $packDir "manifest.json"), $manifestJson, $utf8NoBom)

$zipPath = Join-Path $OutDir "TaoView-Ext-$packId-$packVersion.zip"
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
[System.IO.Compression.ZipFile]::CreateFromDirectory($packDir, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)

$sha = (Get-FileHash -Algorithm SHA256 $zipPath).Hash.ToLowerInvariant()
$sz = (Get-Item $zipPath).Length
Write-Output "ZIP_PATH=$zipPath"
Write-Output "ZIP_SIZE=$sz"
Write-Output "ZIP_SHA256=$sha"

if (-not [string]::IsNullOrWhiteSpace($VerifySheetPath)) {
    $pngs = Get-ChildItem $iconsDir -Filter "*.png" | Sort-Object Name
    $cols = 7
    $rows = [int][Math]::Ceiling($pngs.Count / $cols)
    $cellW = 224
    $cellH = 176
    $bmp = New-Object System.Drawing.Bitmap ($cols * $cellW), ($rows * $cellH)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.Clear([System.Drawing.Color]::FromArgb(20, 24, 34))
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $font = New-Object System.Drawing.Font("Microsoft YaHei UI", 8.5)
    $darkBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(20, 24, 34))
    $lightBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(214, 226, 242))
    $textBrush = [System.Drawing.Brushes]::WhiteSmoke

    for ($i = 0; $i -lt $pngs.Count; $i++) {
        $r = [int][Math]::Floor($i / $cols)
        $c = $i % $cols
        $x = $c * $cellW
        $y = $r * $cellH
        $g.FillRectangle($darkBrush, $x + 4, $y + 4, $cellW - 8, 138)
        $g.FillRectangle($lightBrush, $x + $cellW - 72, $y + 4, 68, 138)
        $img = [System.Drawing.Image]::FromFile($pngs[$i].FullName)
        # 128px detail check + real 48px Dock/Desktop optical check side-by-side
        $g.DrawImage($img, $x + 12, $y + 10, 128, 128)
        $g.DrawImage($img, $x + 158, $y + 48, 48, 48)
        $img.Dispose()
        $g.DrawString($pngs[$i].BaseName, $font, $textBrush, $x + 8, $y + 146)
    }

    $bmp.Save($VerifySheetPath, [System.Drawing.Imaging.ImageFormat]::Png)
    $darkBrush.Dispose(); $lightBrush.Dispose(); $font.Dispose(); $g.Dispose(); $bmp.Dispose()
    Write-Output "VERIFY_SHEET=$VerifySheetPath"
}
