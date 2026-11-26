using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace ValoAutoPick;

// Expand/collapse transition for the catalog video.
//
// The live video is a WPF ElementHost (its own HWND). Re-parenting it into the full-window overlay and laying the
// overlay out takes 100-200 ms on the UI thread, and resizing that HWND every frame re-renders the video each time.
// Animating the real control therefore stalled before it moved, skipped frames and popped at the end.
//
// Instead, a snapshot of the picture is animated in two layered windows that run on their own thread and are paced to
// the desktop compositor (DwmFlush), while the UI thread rebuilds the real layout underneath:
//   scrim window  - covers the app; a solid color (expand) or the captured expanded chrome (collapse), faded by alpha.
//   video window  - the snapshot, cover-cropped and rounded, moving between the two rectangles.
// When the real layout has been rebuilt and painted (Reveal), the windows fade out over it.
internal sealed class VideoTransition
{
    internal enum Kind { Expand, Collapse }

    private readonly Kind kind;
    private readonly Rectangle screenBounds;
    private readonly Bitmap snapshot;
    private readonly Bitmap? scrimImage;
    private readonly Color scrimColor;
    private readonly Rectangle from, to;
    private readonly int fromRadius, toRadius;
    private readonly int durationMs;
    private readonly Control owner;
    private readonly Action covered;
    private readonly Action finished;
    private volatile bool revealRequested, cancelRequested;

    // Timings (ms or share of the motion). All curves are the same "emphasized" ease: a gentle start, most of the
    // travel in the middle and a long, soft landing.
    private const int RevealFadeMs = 160;
    private const int CollapseScrimFadeMs = 220;
    private const int CollapseHandoffMs = 90;
    private const double ExpandScrimShare = 0.5;
    private const double CollapseScrimDelay = 0.2;

    private VideoTransition(Kind kind, Control owner, Rectangle screenBounds, Bitmap snapshot, Bitmap? scrimImage, Color scrimColor,
        Rectangle from, Rectangle to, int fromRadius, int toRadius, int durationMs, Action covered, Action finished)
    {
        this.kind = kind; this.owner = owner; this.screenBounds = screenBounds; this.snapshot = snapshot; this.scrimImage = scrimImage;
        this.scrimColor = scrimColor; this.from = from; this.to = to; this.fromRadius = fromRadius; this.toRadius = toRadius;
        this.durationMs = Math.Max(1, durationMs); this.covered = covered; this.finished = finished;
    }

    /// <summary>
    /// Starts the transition. Rectangles are in the owner's client coordinates; <paramref name="screenBounds"/> is that
    /// client area on screen. <paramref name="covered"/> runs on the owner's thread once the app is hidden enough to
    /// rebuild the layout (expand: scrim opaque; collapse: first frame shown); the caller then calls <see cref="Reveal"/>.
    /// <paramref name="finished"/> runs on the owner's thread when the windows are gone. Takes ownership of the bitmaps.
    /// </summary>
    internal static VideoTransition Start(Kind kind, Control owner, Rectangle screenBounds, Bitmap snapshot, Bitmap? scrimImage, Color scrimColor,
        Rectangle from, Rectangle to, int fromRadius, int toRadius, int durationMs, Action covered, Action finished)
    {
        var transition = new VideoTransition(kind, owner, screenBounds, snapshot, scrimImage, scrimColor, from, to, fromRadius, toRadius, durationMs, covered, finished);
        var thread = new Thread(transition.Run) { IsBackground = true, Name = "VideoTransition" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return transition;
    }

    /// <summary>The real layout is ready underneath: finish the motion, then fade the transition out.</summary>
    internal void Reveal() => revealRequested = true;

    /// <summary>Removes the windows at once (the caller has already jumped to the final layout).</summary>
    internal void Cancel() => cancelRequested = true;

    private void Post(Action action)
    {
        try { if (!owner.IsDisposed && owner.IsHandleCreated) owner.BeginInvoke(action); }
        catch (InvalidOperationException) { }
    }

    private void Run()
    {
        using var scrim = new LayeredWindow(screenBounds);
        using var video = new LayeredWindow(screenBounds);
        try
        {
            // The scrim content never changes; only its window alpha does.
            using (var g = Graphics.FromImage(scrim.Surface))
            {
                if (scrimImage is not null) { g.CompositingMode = CompositingMode.SourceCopy; g.DrawImageUnscaled(scrimImage, 0, 0); }
                else g.Clear(Color.FromArgb(255, scrimColor));
            }
            var scrimAlpha = kind == Kind.Collapse ? 1.0 : 0.0;
            DrawVideo(video, from, fromRadius);
            scrim.Present(scrimAlpha);
            video.Present(1.0, VideoRegion(from));
            scrim.Show();
            video.Show();

            var clock = Stopwatch.StartNew();
            var coveredSent = false;
            double? revealStartedMs = null, collapseScrimStartMs = null;
            var lastScrimAlpha = scrimAlpha;
            var timeoutMs = durationMs + 2000.0;
            while (!cancelRequested)
            {
                Application.DoEvents();
                var now = clock.Elapsed.TotalMilliseconds;
                var t = Math.Clamp(now / durationMs, 0, 1);
                var motion = Emphasized(t);
                var rect = Lerp(from, to, motion);
                var radius = (int)Math.Round(fromRadius + (toRadius - fromRadius) * motion);
                var reveal = revealRequested || now > timeoutMs;

                double videoAlpha = 1;
                if (kind == Kind.Expand)
                {
                    // The backdrop darkens with the first half of the motion; then the overlay is built underneath it.
                    scrimAlpha = Emphasized(Math.Clamp(t / ExpandScrimShare, 0, 1));
                    if (!coveredSent && t >= ExpandScrimShare) { coveredSent = true; Post(covered); }
                    // Fade everything out over the rebuilt overlay once both the motion and the layout are done.
                    if (t >= 1 && reveal)
                    {
                        revealStartedMs ??= now;
                        var fade = Math.Clamp((now - revealStartedMs.Value) / RevealFadeMs, 0, 1);
                        scrimAlpha = videoAlpha = 1 - Emphasized(fade);
                        if (fade >= 1) break;
                    }
                }
                else
                {
                    if (!coveredSent) { coveredSent = true; Post(covered); }
                    // The expanded chrome fades while the picture is still travelling, as soon as the compact page
                    // underneath has been painted, so the page and the picture arrive together.
                    if (reveal && t >= CollapseScrimDelay) collapseScrimStartMs ??= now;
                    scrimAlpha = collapseScrimStartMs is { } started
                        ? 1 - Emphasized(Math.Clamp((now - started) / CollapseScrimFadeMs, 0, 1))
                        : 1;
                    if (t >= 1 && scrimAlpha <= 0)
                    {
                        revealStartedMs ??= now;
                        var fade = Math.Clamp((now - revealStartedMs.Value) / CollapseHandoffMs, 0, 1);
                        videoAlpha = 1 - fade;
                        if (fade >= 1) break;
                    }
                }

                DrawVideo(video, rect, radius);
                video.Present(videoAlpha, VideoRegion(rect));
                if (Math.Abs(scrimAlpha - lastScrimAlpha) > 0.001) { scrim.Present(scrimAlpha); lastScrimAlpha = scrimAlpha; }
                // Wait for the next composition so each frame is shown exactly once.
                if (DwmFlush() != 0) Thread.Sleep(8);
            }
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or ArgumentException or OutOfMemoryException) { }
        finally
        {
            snapshot.Dispose();
            scrimImage?.Dispose();
            Post(finished);
        }
    }

    // The video window is sized to the picture each frame, so only that part of the surface is sent to the compositor.
    private Rectangle VideoRegion(Rectangle rect)
    {
        var region = Rectangle.Inflate(rect, 1, 1);
        region.Intersect(new Rectangle(Point.Empty, screenBounds.Size));
        return region.Width >= 1 && region.Height >= 1 ? region : new Rectangle(0, 0, 1, 1);
    }

    private Rectangle lastDrawn = Rectangle.Empty;

    private void DrawVideo(LayeredWindow window, Rectangle rect, int radius)
    {
        using var g = Graphics.FromImage(window.Surface);
        g.CompositingMode = CompositingMode.SourceCopy;
        if (!lastDrawn.IsEmpty)
        {
            using var clear = new SolidBrush(Color.Transparent);
            g.FillRectangle(clear, Rectangle.Inflate(lastDrawn, 2, 2));
        }
        lastDrawn = rect;
        if (rect.Width < 2 || rect.Height < 2) return;
        // Cover-crop the snapshot to the rectangle's aspect ratio so it is never stretched.
        var src = new RectangleF(0, 0, snapshot.Width, snapshot.Height);
        var targetAspect = rect.Width / (double)rect.Height;
        var sourceAspect = snapshot.Width / (double)snapshot.Height;
        if (sourceAspect > targetAspect) { var w = (float)(snapshot.Height * targetAspect); src = new RectangleF((snapshot.Width - w) / 2, 0, w, snapshot.Height); }
        else if (sourceAspect < targetAspect) { var h = (float)(snapshot.Width / targetAspect); src = new RectangleF(0, (snapshot.Height - h) / 2, snapshot.Width, h); }
        g.CompositingMode = CompositingMode.SourceOver;
        g.InterpolationMode = InterpolationMode.Bilinear;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = ThemedButton.Rounded(rect, Math.Max(0, Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2)));
        g.SetClip(path);
        g.DrawImage(snapshot, rect, src.X, src.Y, src.Width, src.Height, GraphicsUnit.Pixel);
    }

    private static Rectangle Lerp(Rectangle a, Rectangle b, double t)
    {
        int L(int x, int y) => (int)Math.Round(x + (y - x) * t);
        return Rectangle.FromLTRB(L(a.Left, b.Left), L(a.Top, b.Top), L(a.Right, b.Right), L(a.Bottom, b.Bottom));
    }

    internal static double Emphasized(double t) => CubicBezier(0.2, 0.0, 0.0, 1.0, t);

    // y(t) of a CSS-style cubic-bezier(x1, y1, x2, y2), solving x(s) = t by Newton's method with a bisection fallback.
    internal static double CubicBezier(double x1, double y1, double x2, double y2, double t)
    {
        if (t <= 0) return 0;
        if (t >= 1) return 1;
        static double B(double a, double b, double s) => 3 * a * s * (1 - s) * (1 - s) + 3 * b * s * s * (1 - s) + s * s * s;
        static double D(double a, double b, double s) => 3 * a * (1 - s) * (1 - s) + 6 * (b - a) * s * (1 - s) + 3 * (1 - b) * s * s;
        var s = t;
        for (var i = 0; i < 8; i++)
        {
            var x = B(x1, x2, s) - t;
            var d = D(x1, x2, s);
            if (Math.Abs(x) < 1e-6) return B(y1, y2, s);
            if (Math.Abs(d) < 1e-6) break;
            s -= x / d;
        }
        double lo = 0, hi = 1; s = t;
        for (var i = 0; i < 30; i++)
        {
            var x = B(x1, x2, s);
            if (Math.Abs(x - t) < 1e-6) break;
            if (x < t) lo = s; else hi = s;
            s = (lo + hi) / 2;
        }
        return B(y1, y2, s);
    }

    [DllImport("dwmapi.dll")] private static extern int DwmFlush();

    // A borderless, click-through, non-activating per-pixel-alpha window drawn from a DIB section.
    private sealed class LayeredWindow : NativeWindow, IDisposable
    {
        private readonly Rectangle bounds;
        private readonly IntPtr memoryDc, dib, previous;
        internal Bitmap Surface { get; }

        internal LayeredWindow(Rectangle bounds)
        {
            this.bounds = bounds;
            CreateHandle(new CreateParams
            {
                Caption = "", X = bounds.X, Y = bounds.Y, Width = bounds.Width, Height = bounds.Height,
                Style = unchecked((int)0x80000000), // WS_POPUP
                // LAYERED | TRANSPARENT | TOOLWINDOW | NOACTIVATE | TOPMOST. Topmost so it also covers an app window that is
                // set to stay on top; it only ever sits exactly over that window's client area, for well under a second.
                ExStyle = 0x00080000 | 0x00000020 | 0x00000080 | 0x08000000 | 0x00000008
            });
            var info = new BITMAPINFO { biSize = 40 /* sizeof(BITMAPINFOHEADER) */, biWidth = bounds.Width, biHeight = -bounds.Height, biPlanes = 1, biBitCount = 32 };
            var screen = GetDC(IntPtr.Zero);
            memoryDc = CreateCompatibleDC(screen);
            ReleaseDC(IntPtr.Zero, screen);
            dib = CreateDIBSection(memoryDc, ref info, 0, out var bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero) throw new ExternalException("CreateDIBSection failed");
            previous = SelectObject(memoryDc, dib);
            Surface = new Bitmap(bounds.Width, bounds.Height, bounds.Width * 4, PixelFormat.Format32bppPArgb, bits);
        }

        internal void Show() => ShowWindow(Handle, 4 /* SW_SHOWNOACTIVATE */);

        // Shows the whole surface, or only <paramref name="region"/> of it (the window then covers just that part).
        internal void Present(double alpha, Rectangle? region = null)
        {
            var area = region ?? new Rectangle(Point.Empty, bounds.Size);
            var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = (byte)Math.Clamp(Math.Round(alpha * 255), 0, 255), AlphaFormat = 1 };
            var position = new POINT { X = bounds.X + area.X, Y = bounds.Y + area.Y };
            var size = new SIZE { cx = area.Width, cy = area.Height };
            var origin = new POINT { X = area.X, Y = area.Y };
            UpdateLayeredWindow(Handle, IntPtr.Zero, ref position, ref size, memoryDc, ref origin, 0, ref blend, 2 /* ULW_ALPHA */);
        }

        public void Dispose()
        {
            Surface.Dispose();
            SelectObject(memoryDc, previous);
            DeleteObject(dib);
            DeleteDC(memoryDc);
            DestroyHandle();
        }

        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public int biSize, biWidth, biHeight; public short biPlanes, biBitCount;
            public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
            public int bmiColors;
        }
        [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    }

    // Captures the client area of a window, including WPF and other child HWND content, as it is composed on screen.
    internal static Bitmap? CaptureClient(Control window)
    {
        if (window.IsDisposed || !window.IsHandleCreated || window.ClientSize.Width < 2 || window.ClientSize.Height < 2) return null;
        var size = window.ClientSize;
        // No alpha channel: GDI (PrintWindow) leaves alpha at 0, which would make an ARGB capture fully transparent.
        var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            var hdc = g.GetHdc();
            bool ok;
            try { ok = PrintWindow(window.Handle, hdc, 3 /* PW_CLIENTONLY | PW_RENDERFULLCONTENT */); }
            finally { g.ReleaseHdc(hdc); }
            if (!ok) g.CopyFromScreen(window.PointToScreen(Point.Empty), Point.Empty, size);
        }
        return bitmap;
    }

    internal static Bitmap Crop(Bitmap source, Rectangle rect)
    {
        rect.Intersect(new Rectangle(Point.Empty, source.Size));
        if (rect.Width < 1 || rect.Height < 1) rect = new Rectangle(0, 0, 1, 1);
        return source.Clone(rect, PixelFormat.Format32bppPArgb);
    }

    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
}
