param(
    [string]$SourceDir = "C:\Users\HX-YT\.gemini\antigravity-cli\brain\55812f2b-bace-4a7e-8184-90d9663f8554\scratch\gemini_raw",
    [string]$OutDir = (Join-Path (Split-Path -Parent $PSScriptRoot) "release\extensions"),
    [string]$VerifySheetPath = ""
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$csCode = @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

public static class GeminiIconProcessor
{
    public static void ProcessIcon(string srcPath, string dstPath, int targetSize = 256)
    {
        using var orig = new Bitmap(srcPath);
        int w = orig.Width;
        int h = orig.Height;
        using var srcBmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(srcBmp))
        {
            g.DrawImage(orig, 0, 0, w, h);
        }

        var rect = new Rectangle(0, 0, w, h);
        var data = srcBmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        int stride = data.Stride;
        byte[] px = new byte[stride * h];
        Marshal.Copy(data.Scan0, px, 0, px.Length);
        srcBmp.UnlockBits(data);

        int n = w * h;
        byte[] lum = new byte[n];
        byte[] chroma = new byte[n];
        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            int off = y * w;
            for (int x = 0; x < w; x++)
            {
                int i = row + x * 4;
                byte b = px[i];
                byte g = px[i + 1];
                byte r = px[i + 2];
                byte maxC = Math.Max(r, Math.Max(g, b));
                byte minC = Math.Min(r, Math.Min(g, b));
                lum[off + x] = (byte)((r + g + b) / 3);
                chroma[off + x] = (byte)(maxC - minC);
            }
        }

        // 1. Sample outer 12px border strip for achromatic peaks -> (bgLow, bgHigh)
        int[] hist = new int[256];
        for (int y = 0; y < h; y++)
        {
            bool yEdge = y < 12 || y >= h - 12;
            int off = y * w;
            for (int x = 0; x < w; x++)
            {
                if (!yEdge && x >= 12 && x < w - 12) continue;
                int idx = off + x;
                if (chroma[idx] <= 14) hist[lum[idx]]++;
            }
        }

        int p1 = 0, v1 = -1;
        for (int i = 0; i < 256; i++)
        {
            if (hist[i] > v1) { v1 = hist[i]; p1 = i; }
        }
        int p2 = p1, v2 = -1;
        for (int i = 0; i < 256; i++)
        {
            if (Math.Abs(i - p1) >= 16 && hist[i] > v2) { v2 = hist[i]; p2 = i; }
        }
        int bgLow = Math.Min(p1, p2);
        int bgHigh = Math.Max(p1, p2);

        // Build 2D prefix sums for bgLow-band and bgHigh-band neutral pixels to detect true spatial checkerboard
        int pw = w + 1;
        int[] sumLow = new int[pw * (h + 1)];
        int[] sumHigh = new int[pw * (h + 1)];
        for (int y = 0; y < h; y++)
        {
            int rowLow = 0, rowHigh = 0;
            int off = y * w;
            int poff = (y + 1) * pw;
            int prevPoff = y * pw;
            for (int x = 0; x < w; x++)
            {
                int idx = off + x;
                if (chroma[idx] <= 16)
                {
                    int l = lum[idx];
                    if (Math.Abs(l - bgLow) <= 18) rowLow++;
                    if (Math.Abs(l - bgHigh) <= 18) rowHigh++;
                }
                sumLow[poff + x + 1] = sumLow[prevPoff + x + 1] + rowLow;
                sumHigh[poff + x + 1] = sumHigh[prevPoff + x + 1] + rowHigh;
            }
        }

        int RectSum(int[] s, int x0, int y0, int x1, int y1)
        {
            return s[(y1 + 1) * pw + (x1 + 1)] - s[y0 * pw + (x1 + 1)] - s[(y1 + 1) * pw + x0] + s[y0 * pw + x0];
        }

        bool[] isCheckerRegion = new bool[n];
        const int rad = 20;
        for (int y = 0; y < h; y++)
        {
            int y0 = Math.Max(0, y - rad), y1 = Math.Min(h - 1, y + rad);
            int off = y * w;
            for (int x = 0; x < w; x++)
            {
                int x0 = Math.Max(0, x - rad), x1 = Math.Min(w - 1, x + rad);
                int area = (x1 - x0 + 1) * (y1 - y0 + 1);
                int cLow = RectSum(sumLow, x0, y0, x1, y1);
                int cHigh = RectSum(sumHigh, x0, y0, x1, y1);
                if (cLow >= area * 0.10 && cHigh >= area * 0.10)
                    isCheckerRegion[off + x] = true;
            }
        }

        bool IsCandidateBg(int idx)
        {
            if (!isCheckerRegion[idx]) return false;
            int c = chroma[idx];
            int l = lum[idx];
            if (c <= 16 && (Math.Abs(l - bgLow) <= 18 || Math.Abs(l - bgHigh) <= 18))
                return true;
            if (c <= 14 && l >= Math.Max(0, bgLow - 24) && l <= bgHigh + 16)
                return true;
            return false;
        }

        // 2. 4-connected exterior flood fill from all 4 edges
        bool[] isBg = new bool[n];
        var queue = new int[n];
        int qHead = 0, qTail = 0;

        void TrySeed(int idx)
        {
            if (!isBg[idx] && IsCandidateBg(idx))
            {
                isBg[idx] = true;
                queue[qTail++] = idx;
            }
        }

        for (int x = 0; x < w; x++) { TrySeed(x); TrySeed((h - 1) * w + x); }
        for (int y = 0; y < h; y++) { TrySeed(y * w); TrySeed(y * w + (w - 1)); }

        while (qHead < qTail)
        {
            int cur = queue[qHead++];
            int cx = cur % w;
            int cy = cur / w;
            if (cx > 0) TrySeed(cur - 1);
            if (cx + 1 < w) TrySeed(cur + 1);
            if (cy > 0) TrySeed(cur - w);
            if (cy + 1 < h) TrySeed(cur + w);
        }

        // 2b. Clean 3px neutral shadow fringe directly touching exterior isBg
        for (int pass = 0; pass < 3; pass++)
        {
            var fringe = new int[n];
            int fLen = 0;
            for (int y = 1; y < h - 1; y++)
            {
                int off = y * w;
                for (int x = 1; x < w - 1; x++)
                {
                    int idx = off + x;
                    if (isBg[idx] || !isCheckerRegion[idx]) continue;
                    if (chroma[idx] <= 12 && lum[idx] >= bgLow - 34 && lum[idx] <= bgHigh + 12)
                    {
                        if (isBg[idx - 1] || isBg[idx + 1] || isBg[idx - w] || isBg[idx + w])
                            fringe[fLen++] = idx;
                    }
                }
            }
            for (int k = 0; k < fLen; k++) isBg[fringe[k]] = true;
        }

        // 3. Interior enclosed checkerboard hole detection (requires spatial checkerboard region)
        bool[] visited = new bool[n];
        int[] comp = new int[n];
        for (int start = 0; start < n; start++)
        {
            if (isBg[start] || visited[start] || !isCheckerRegion[start]) continue;
            int c0 = chroma[start];
            int l0 = lum[start];
            if (c0 > 13 || l0 < bgLow - 12 || l0 > bgHigh + 12) continue;

            int compLen = 0;
            qHead = 0; qTail = 0;
            visited[start] = true;
            queue[qTail++] = start;

            int lowCount = 0, highCount = 0;
            while (qHead < qTail)
            {
                int cur = queue[qHead++];
                comp[compLen++] = cur;
                int l = lum[cur];
                if (Math.Abs(l - bgLow) <= 16) lowCount++;
                if (Math.Abs(l - bgHigh) <= 16) highCount++;

                int cx = cur % w;
                int cy = cur / w;
                void CheckNeighbor(int nb)
                {
                    if (isBg[nb] || visited[nb] || !isCheckerRegion[nb]) return;
                    if (chroma[nb] <= 13 && lum[nb] >= bgLow - 12 && lum[nb] <= bgHigh + 12)
                    {
                        visited[nb] = true;
                        queue[qTail++] = nb;
                    }
                }
                if (cx > 0) CheckNeighbor(cur - 1);
                if (cx + 1 < w) CheckNeighbor(cur + 1);
                if (cy > 0) CheckNeighbor(cur - w);
                if (cy + 1 < h) CheckNeighbor(cur + w);
            }

            if (compLen >= 200 && lowCount >= compLen * 0.15 && highCount >= compLen * 0.15)
            {
                for (int k = 0; k < compLen; k++) isBg[comp[k]] = true;
            }
        }

        // 3b. Remove tiny stray foreground islands (< 320 px, e.g. isolated checkerboard squares)
        Array.Clear(visited, 0, visited.Length);
        for (int start = 0; start < n; start++)
        {
            if (isBg[start] || visited[start]) continue;
            int compLen = 0;
            qHead = 0; qTail = 0;
            visited[start] = true;
            queue[qTail++] = start;
            while (qHead < qTail)
            {
                int cur = queue[qHead++];
                comp[compLen++] = cur;
                int cx = cur % w;
                int cy = cur / w;
                void VisitFg(int nb)
                {
                    if (!isBg[nb] && !visited[nb]) { visited[nb] = true; queue[qTail++] = nb; }
                }
                if (cx > 0) VisitFg(cur - 1);
                if (cx + 1 < w) VisitFg(cur + 1);
                if (cy > 0) VisitFg(cur - w);
                if (cy + 1 < h) VisitFg(cur + w);
            }
            if (compLen < 1500)
            {
                for (int k = 0; k < compLen; k++) isBg[comp[k]] = true;
            }
        }

        // 4. Compute alpha & decontaminate 2px boundary
        byte[] outPx = new byte[stride * h];
        Buffer.BlockCopy(px, 0, outPx, 0, px.Length);

        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            int off = y * w;
            for (int x = 0; x < w; x++)
            {
                int idx = off + x;
                int pi = row + x * 4;
                if (isBg[idx])
                {
                    outPx[pi] = 0;
                    outPx[pi + 1] = 0;
                    outPx[pi + 2] = 0;
                    outPx[pi + 3] = 0;
                    continue;
                }

                // Check 2px neighborhood for isBg
                int bgSum = 0, bgCnt = 0;
                int y0 = Math.Max(0, y - 2), y1 = Math.Min(h - 1, y + 2);
                int x0 = Math.Max(0, x - 2), x1 = Math.Min(w - 1, x + 2);
                for (int ny = y0; ny <= y1; ny++)
                {
                    int noff = ny * w;
                    for (int nx = x0; nx <= x1; nx++)
                    {
                        int nidx = noff + nx;
                        if (isBg[nidx])
                        {
                            bgSum += lum[nidx];
                            bgCnt++;
                        }
                    }
                }

                if (bgCnt > 0)
                {
                    float bgEst = (float)bgSum / bgCnt;
                    float b = px[pi];
                    float g = px[pi + 1];
                    float r = px[pi + 2];
                    float dist = Math.Max(Math.Abs(r - bgEst), Math.Max(Math.Abs(g - bgEst), Math.Abs(b - bgEst)));
                    float alpha = 1.0f;
                    if (chroma[idx] <= 20 && dist < 36f)
                    {
                        alpha = Math.Clamp((dist - 6f) / 30f, 0.12f, 1.0f);
                    }
                    else
                    {
                        // Soften immediate 1px boundary slightly
                        bool adj1 = (x > 0 && isBg[idx - 1]) || (x + 1 < w && isBg[idx + 1]) ||
                                    (y > 0 && isBg[idx - w]) || (y + 1 < h && isBg[idx + w]);
                        if (adj1) alpha = 0.85f;
                    }

                    // Color decontamination: unblend bgEst
                    if (alpha < 0.99f && alpha > 0.05f)
                    {
                        r = Math.Clamp((r - bgEst * (1f - alpha)) / alpha, 0f, 255f);
                        g = Math.Clamp((g - bgEst * (1f - alpha)) / alpha, 0f, 255f);
                        b = Math.Clamp((b - bgEst * (1f - alpha)) / alpha, 0f, 255f);
                    }

                    outPx[pi] = (byte)b;
                    outPx[pi + 1] = (byte)g;
                    outPx[pi + 2] = (byte)r;
                    outPx[pi + 3] = (byte)Math.Clamp(alpha * 255f, 0f, 255f);
                }
                else
                {
                    outPx[pi + 3] = 255;
                }
            }
        }

        // 5. Tight crop around alpha >= 18
        int minX = w, maxX = -1, minY = h, maxY = -1;
        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            for (int x = 0; x < w; x++)
            {
                if (outPx[row + x * 4 + 3] >= 18)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        using var cleanBmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var cleanData = cleanBmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        Marshal.Copy(outPx, 0, cleanData.Scan0, outPx.Length);
        cleanBmp.UnlockBits(cleanData);

        if (maxX < minX || maxY < minY)
        {
            minX = 0; maxX = w - 1; minY = 0; maxY = h - 1;
        }

        int cw = maxX - minX + 1;
        int ch = maxY - minY + 1;
        int side = Math.Max(cw, ch);

        using var dstBmp = new Bitmap(targetSize, targetSize, PixelFormat.Format32bppArgb);
        using (var dg = Graphics.FromImage(dstBmp))
        {
            dg.Clear(Color.Transparent);
            dg.CompositingMode = CompositingMode.SourceOver;
            dg.CompositingQuality = CompositingQuality.HighQuality;
            dg.InterpolationMode = InterpolationMode.HighQualityBicubic;
            dg.PixelOffsetMode = PixelOffsetMode.HighQuality;
            dg.SmoothingMode = SmoothingMode.HighQuality;

            float safeBox = targetSize * 0.88f; // 6% optical margin on each side
            float scale = safeBox / side;
            float drawW = cw * scale;
            float drawH = ch * scale;
            float dx = (targetSize - drawW) * 0.5f;
            float dy = (targetSize - drawH) * 0.5f;

            dg.DrawImage(cleanBmp,
                new RectangleF(dx, dy, drawW, drawH),
                new RectangleF(minX, minY, cw, ch),
                GraphicsUnit.Pixel);
        }

        dstBmp.Save(dstPath, ImageFormat.Png);
    }
}
'@

$refAsms = [AppDomain]::CurrentDomain.GetAssemblies() |
    Where-Object { -not $_.IsDynamic -and ($_.GetName().Name -like "System.Drawing*" -or $_.GetName().Name -like "System.Private.Windows*") } |
    ForEach-Object { $_.Location } |
    Select-Object -Unique
Add-Type -TypeDefinition $csCode -ReferencedAssemblies $refAsms

$packId = "gemini-glass"
$packVersion = "1.0.0"
$packDir = Join-Path $OutDir $packId
$iconsDir = Join-Path $packDir "icons"
if (Test-Path $packDir) { Remove-Item -Recurse -Force $packDir }
New-Item -ItemType Directory -Path $iconsDir -Force | Out-Null

$mappings = @(
    @{ src = "start.png"; dst = "start.png"; kinds = @("StartMenu"); uris = @(); exes = @(); aumids = @(); exts = @(); names = @(); excludePwa = $false },
    @{ src = "setting.png"; dst = "settings.png"; kinds = @("WindowsSettings", "Settings"); uris = @("ms-settings:"); exes = @("SystemSettings.exe"); aumids = @(); exts = @(); names = @("Windows 设置", "Settings", "设置"); excludePwa = $false },
    @{ src = "mycomputer.png"; dst = "this-pc.png"; kinds = @("ThisPC"); uris = @("shell:MyComputerFolder"); exes = @(); aumids = @(); exts = @(); names = @("此电脑", "This PC"); excludePwa = $false },
    @{ src = "回收站（空）.png"; dst = "recycle-bin-empty.png"; kinds = @("RecycleBinEmpty"); uris = @(); exes = @(); aumids = @(); exts = @(); names = @(); excludePwa = $false },
    @{ src = "回收站.png"; dst = "recycle-bin-full.png"; kinds = @("RecycleBin", "RecycleBinFull"); uris = @("shell:RecycleBinFolder"); exes = @(); aumids = @(); exts = @(); names = @("回收站", "Recycle Bin"); excludePwa = $false },
    @{ src = "folder.png"; dst = "folder.png"; kinds = @("Folder", "Directory"); uris = @(); exes = @("explorer.exe"); aumids = @(); exts = @(); names = @("文件资源管理器", "File Explorer"); excludePwa = $false },
    @{ src = "Downloads.png"; dst = "downloads.png"; kinds = @("DownloadsFolder"); uris = @(); exes = @(); aumids = @(); exts = @(); names = @("下载", "Downloads"); excludePwa = $false },
    @{ src = "document.png"; dst = "document.png"; kinds = @("DocumentsFolder"); uris = @(); exes = @(); aumids = @(); exts = @(".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".md", ".csv", ".json", ".xml", ".rtf", ".xmind"); names = @("文档", "Documents"); excludePwa = $false },
    @{ src = "network.png"; dst = "network.png"; kinds = @("Network"); uris = @("shell:NetworkPlacesFolder"); exes = @(); aumids = @(); exts = @(); names = @("网络", "Network"); excludePwa = $false },
    @{ src = "edge.png"; dst = "edge.png"; kinds = @(); uris = @(); exes = @("msedge.exe"); aumids = @(); exts = @(); names = @("Microsoft Edge"); excludePwa = $true },
    @{ src = "chrome.png"; dst = "chrome.png"; kinds = @(); uris = @(); exes = @("chrome.exe"); aumids = @(); exts = @(); names = @("Google Chrome", "Chrome"); excludePwa = $true },
    @{ src = "terminal"; dst = "terminal.png"; kinds = @(); uris = @(); exes = @("wt.exe", "WindowsTerminal.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "OpenConsole.exe"); aumids = @("Microsoft.WindowsTerminal_"); exts = @(); names = @("终端", "Windows Terminal", "Terminal", "命令提示符", "PowerShell"); excludePwa = $false },
    @{ src = "notepad.png"; dst = "notepad.png"; kinds = @(); uris = @(); exes = @("notepad.exe"); aumids = @("Microsoft.WindowsNotepad_"); exts = @(".txt", ".log", ".ini"); names = @("记事本", "Notepad"); excludePwa = $false },
    @{ src = "VSCode.png"; dst = "vscode.png"; kinds = @(); uris = @(); exes = @("Code.exe", "Code - Insiders.exe"); aumids = @(); exts = @(); names = @("Visual Studio Code", "VS Code", "VSCode"); excludePwa = $false },
    @{ src = "Wechat.png"; dst = "wechat.png"; kinds = @(); uris = @(); exes = @("WeChat.exe", "Weixin.exe"); aumids = @(); exts = @(); names = @("微信", "WeChat"); excludePwa = $false },
    @{ src = "utools.png"; dst = "utools.png"; kinds = @(); uris = @(); exes = @("uTools.exe"); aumids = @(); exts = @(); names = @("uTools"); excludePwa = $false },
    @{ src = "herdr.png"; dst = "herdr.png"; kinds = @(); uris = @(); exes = @("herdr.exe"); aumids = @(); exts = @(); names = @("Herdr"); excludePwa = $false },
    @{ src = "Calculator.png"; dst = "calculator.png"; kinds = @(); uris = @(); exes = @("CalculatorApp.exe", "calc.exe"); aumids = @("Microsoft.WindowsCalculator_"); exts = @(); names = @("计算器", "Calculator"); excludePwa = $false },
    @{ src = "Calendar.png"; dst = "calendar.png"; kinds = @(); uris = @(); exes = @("HxCalendarAppImm.exe"); aumids = @("microsoft.windowscommunicationsapps_"); exts = @(); names = @("日历", "Calendar"); excludePwa = $false },
    @{ src = "appstore.png"; dst = "store.png"; kinds = @(); uris = @(); exes = @("WinStore.App.exe"); aumids = @("Microsoft.WindowsStore_"); exts = @(); names = @("Microsoft Store", "应用商店"); excludePwa = $false },
    @{ src = "mail.png"; dst = "mail.png"; kinds = @(); uris = @(); exes = @("olk.exe", "OUTLOOK.EXE", "HxOutlook.exe", "Foxmail.exe", "thunderbird.exe"); aumids = @("Microsoft.OutlookForWindows_"); exts = @(); names = @("邮件", "Mail", "Outlook"); excludePwa = $false },
    @{ src = "Music.png"; dst = "music.png"; kinds = @(); uris = @(); exes = @("cloudmusic.exe", "QQMusic.exe", "Spotify.exe", "foobar2000.exe"); aumids = @("Microsoft.ZuneMusic_"); exts = @(".mp3", ".wav", ".flac", ".aac", ".m4a", ".ogg"); names = @("音乐", "Music", "网易云音乐", "QQ音乐"); excludePwa = $false },
    @{ src = "视频播放器.png"; dst = "video-player.png"; kinds = @(); uris = @(); exes = @("vlc.exe", "PotPlayerMini64.exe", "PotPlayerMini.exe", "mpv.exe", "wmplayer.exe", "FomoPlayer.exe"); aumids = @("Microsoft.ZuneVideo_", "Microsoft.WindowsMediaPlayer"); exts = @(".mp4", ".mkv", ".avi", ".mov", ".webm", ".flv", ".wmv"); names = @("电影和电视", "媒体播放器", "视频播放器"); excludePwa = $false },
    @{ src = "图库.png"; dst = "photos.png"; kinds = @(); uris = @(); exes = @("Photos.exe", "PhotosApp.exe"); aumids = @("Microsoft.Windows.Photos_"); exts = @(".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".svg", ".heic"); names = @("照片", "图库", "Photos"); excludePwa = $false },
    @{ src = "相机和截图.png"; dst = "camera-snip.png"; kinds = @(); uris = @(); exes = @("WindowsCamera.exe", "SnippingTool.exe", "ScreenClippingHost.exe", "ScreenSketch.exe"); aumids = @("Microsoft.WindowsCamera_", "Microsoft.ScreenSketch_"); exts = @(); names = @("相机", "截图工具", "Camera", "Snipping Tool"); excludePwa = $false },
    @{ src = "安全中心.png"; dst = "security.png"; kinds = @(); uris = @(); exes = @("SecHealthUI.exe", "MSASCui.exe"); aumids = @("Microsoft.SecHealthUI_"); exts = @(); names = @("Windows 安全中心", "安全中心", "Windows Security"); excludePwa = $false },
    @{ src = "控制面板.png"; dst = "control-panel.png"; kinds = @(); uris = @(); exes = @("control.exe"); aumids = @(); exts = @(); names = @("控制面板", "Control Panel"); excludePwa = $false },
    @{ src = "任务管理器与性能.png"; dst = "task-manager.png"; kinds = @(); uris = @(); exes = @("Taskmgr.exe", "perfmon.exe", "resmon.exe"); aumids = @(); exts = @(); names = @("任务管理器", "Task Manager", "性能监视器"); excludePwa = $false }
)

$rules = @()
foreach ($m in $mappings) {
    $srcPath = Join-Path $SourceDir $m.src
    if (-not (Test-Path $srcPath)) {
        throw "Missing raw icon: $srcPath"
    }
    $dstPath = Join-Path $iconsDir $m.dst
    [GeminiIconProcessor]::ProcessIcon($srcPath, $dstPath, 256)
    $rules += [ordered]@{
        iconFile = "icons/$($m.dst)"
        kinds = @($m.kinds)
        uris = @($m.uris)
        exeNames = @($m.exes)
        aumidPrefixes = @($m.aumids)
        extensions = @($m.exts)
        displayNames = @($m.names)
        excludeStandalonePwa = [bool]$m.excludePwa
    }
    Write-Output ("Processed {0} -> icons/{1}" -f $m.src, $m.dst)
}

$extJson = [ordered]@{
    schemaVersion = 1
    id = $packId
    kind = "icon-pack"
    name = "Gemini 流光玻璃图标包"
    version = $packVersion
    author = "弈韬"
    description = "28 枚 256px 真透明通道高透彩虹磨砂玻璃图标，覆盖系统核心入口与常用开发/办公应用。"
    minAppVersion = "2.4.14"
    arch = "any"
    capabilities = @("icon-pack")
    iconPackManifestPath = "manifest.json"
} | ConvertTo-Json -Depth 6

$manifestJson = [ordered]@{
    schemaVersion = 1
    id = $packId
    name = "Gemini 流光玻璃图标包"
    version = $packVersion
    author = "弈韬"
    compositeWithGlassTile = $true
    previewIcons = @("icons/start.png", "icons/edge.png", "icons/chrome.png", "icons/folder.png", "icons/settings.png", "icons/terminal.png")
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
    $cell = 180
    $labelH = 26
    $bmp = New-Object System.Drawing.Bitmap ($cols * $cell), ($rows * ($cell + $labelH))
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.Clear([System.Drawing.Color]::FromArgb(22, 24, 31))
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $font = New-Object System.Drawing.Font("Microsoft YaHei UI", 8.5)
    $darkBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(22, 24, 31))
    $lightBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(220, 230, 245))
    $textBrush = [System.Drawing.Brushes]::WhiteSmoke

    for ($i = 0; $i -lt $pngs.Count; $i++) {
        $r = [int][Math]::Floor($i / $cols)
        $c = $i % $cols
        $x = $c * $cell
        $y = $r * ($cell + $labelH)
        $g.FillRectangle($darkBrush, $x + 4, $y + 4, ($cell - 8) / 2, $cell - 8)
        $g.FillRectangle($lightBrush, $x + 4 + ($cell - 8) / 2, $y + 4, ($cell - 8) / 2, $cell - 8)
        $img = [System.Drawing.Image]::FromFile($pngs[$i].FullName)
        $g.DrawImage($img, $x + 12, $y + 12, $cell - 24, $cell - 24)
        $img.Dispose()
        $g.DrawString($pngs[$i].BaseName, $font, $textBrush, $x + 6, $y + $cell + 2)
    }

    $bmp.Save($VerifySheetPath, [System.Drawing.Imaging.ImageFormat]::Png)
    $darkBrush.Dispose(); $lightBrush.Dispose(); $font.Dispose(); $g.Dispose(); $bmp.Dispose()
    Write-Output "VERIFY_SHEET=$VerifySheetPath"
}
