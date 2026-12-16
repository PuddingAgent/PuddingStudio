using System.Runtime.InteropServices;
using System.Security.Cryptography;
using OpenCvSharp;
using Pudding.Contracts.Computer;
using PuddingComputer.Connection;
using PuddingComputer.Windows;

namespace PuddingComputer.Worker;

/// <summary>Map the unscaled WGC bitmap. Screen pixels and the physical pointer are never used.</summary>
internal static class WindowVisual
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RectEdges { public int Left, Top, Right, Bottom; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out RectEdges bounds, int size);

    internal static PhysicalRect? Frame(DesktopWindowState window, int width, int height)
    {
        const int extendedFrameBounds = 9;
        PhysicalRect? extended = DwmGetWindowAttribute((nint)window.Handle, extendedFrameBounds,
            out var r, Marshal.SizeOf<RectEdges>()) == 0
            ? new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top) : null;
        return ChooseFrame(window.Bounds, extended, width, height);
    }

    internal static PhysicalRect? ChooseFrame(PhysicalRect outer, PhysicalRect? extended, int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 16_000_000) return null;
        if (extended is { } rect && rect.Width == width && rect.Height == height) return rect;
        return outer.Width == width && outer.Height == height ? outer : null;
    }

    // Include a margin around each tile so a point on a tile boundary is still protected.
    private static void Anchor(Mat image, int x, int y, Span<byte> result)
    {
        const int tile = WindowImageMap.Tile, padding = 12;
        int left = Math.Max(0, x - padding), top = Math.Max(0, y - padding);
        var rect = new Rect(left, top, Math.Min(image.Width, x + tile + padding) - left,
            Math.Min(image.Height, y + tile + padding) - top);
        using var roi = new Mat(image, rect);
        using var copy = roi.Clone();
        if (!copy.GetArray(out Vec3b[] data)) throw new InvalidOperationException("Unreadable image");
        SHA256.HashData(MemoryMarshal.AsBytes(data.AsSpan()), result);
    }

    internal static bool Matches(WindowImagePoint p, PhysicalRect frame, PhysicalRect client, byte[] bytes)
    {
        if (p.Frame != frame || p.Client != client || p.Anchor is not { Length: WindowImageMap.Digest } ||
            !WindowImageMap.Inside(client, (long)frame.X + p.X, (long)frame.Y + p.Y) ||
            p.X < 0 || p.Y < 0 || p.X >= frame.Width || p.Y >= frame.Height) return false;
        using var image = Cv2.ImDecode(bytes, ImreadModes.Color);
        if (image.Width != frame.Width || image.Height != frame.Height) return false;
        Span<byte> hash = stackalloc byte[WindowImageMap.Digest];
        Anchor(image, p.X - p.X % WindowImageMap.Tile, p.Y - p.Y % WindowImageMap.Tile, hash);
        return hash.SequenceEqual(p.Anchor);
    }

    internal static (WindowImageMap Map, byte[]? Marked) Analyze(byte[] bytes, PhysicalRect frame, PhysicalRect client)
    {
        using var image = Cv2.ImDecode(bytes, ImreadModes.Color);
        if (frame.Width != image.Width || frame.Height != image.Height || image.Empty())
            throw new InvalidOperationException("Window image size changed");
        const int tile = WindowImageMap.Tile;
        var count = ((frame.Width + tile - 1) / tile) * ((frame.Height + tile - 1) / tile);
        var hashes = new byte[count * WindowImageMap.Digest];
        int offset = 0;
        for (int y = 0; y < image.Height; y += tile)
        for (int x = 0; x < image.Width; x += tile)
        {
            Anchor(image, x, y, hashes.AsSpan(offset, WindowImageMap.Digest));
            offset += WindowImageMap.Digest;
        }

        var targets = new List<WindowImageTarget>();
        var regions = new OpenCvElementDetector(minWidth: 6, minHeight: 6, minArea: 40)
            .DetectWindowRegions(image).Where(b => b.Height <= 90 && b.Width <= 420);
        var boxes = Spread(IsolatedGlyphs(image).Concat(regions), frame, client);
        using var marked = image.Clone();
        void Label(string text, int x, int y, Scalar color)
        {
            Cv2.PutText(marked, text, new Point(x, y), HersheyFonts.HersheySimplex, .40, Scalar.Black, 3);
            Cv2.PutText(marked, text, new Point(x, y), HersheyFonts.HersheySimplex, .40, color);
        }
        for (int x = 100; x < image.Width; x += 100)
        {
            Cv2.Line(marked, x, 0, x, image.Height - 1, new Scalar(195, 135, 65));
            Label(x.ToString(), x, 14, Scalar.White);
        }
        for (int y = 100; y < image.Height; y += 100)
        {
            Cv2.Line(marked, 0, y, image.Width - 1, y, new Scalar(195, 135, 65));
            Label(y.ToString(), Math.Max(0, image.Width - 38), y, Scalar.White);
        }
        foreach (var b in boxes)
        {
            var x = b.X + b.Width / 2;
            var y = b.Y + b.Height / 2;
            targets.Add(new(targets.Count + 1, x, y));
            Cv2.Circle(marked, x, y, 3, new Scalar(0, 0, 255), -1);
            Label(targets.Count.ToString(), x + 4, y + 4, new Scalar(0, 230, 255));
        }
        var png = marked.ToBytes(".png");
        return (new(frame, client, hashes, targets.ToArray()), png.Length <= 2 * 1024 * 1024 ? png : null);
    }

    // Closing text contours can merge a small disclosure arrow with its row.
    // Recover isolated glyphs from unmerged edges, including in indented tree views.
    private static IEnumerable<PhysicalRect> IsolatedGlyphs(Mat image)
    {
        using var gray = new Mat();
        using var edges = new Mat();
        Cv2.CvtColor(image, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.Canny(gray, edges, 40, 120);
        Cv2.FindContours(edges, out Point[][] contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);
        foreach (var contour in contours)
        {
            var r = Cv2.BoundingRect(contour);
            if (r.Width is < 4 or > 22 || r.Height is < 6 or > 24 ||
                r.X < 5 || r.Right + 5 >= image.Width) continue;
            using var left = new Mat(edges, new Rect(r.X - 5, r.Y, 5, r.Height));
            if (Cv2.CountNonZero(left) != 0) continue;
            using var right = new Mat(edges, new Rect(r.Right, r.Y, 5, r.Height));
            if (Cv2.CountNonZero(right) == 0)
                yield return new PhysicalRect(r.X, r.Y, r.Width, r.Height);
        }
    }

    internal static PhysicalRect[] Spread(IEnumerable<PhysicalRect> regions, PhysicalRect frame, PhysicalRect client)
    {
        // Round-robin across the window so dense menus cannot consume all labels.
        const int limit = 80;
        var cells = new Dictionary<(int, int), List<PhysicalRect>>();
        foreach (var r in regions)
        {
            int x = r.X + r.Width / 2, y = r.Y + r.Height / 2;
            if (!WindowImageMap.Inside(client, frame.X + x, frame.Y + y)) continue;
            var key = (x * 5 / frame.Width, y * 8 / frame.Height);
            if (!cells.TryGetValue(key, out var cell)) cells[key] = cell = [];
            if (cell.Count < limit) cell.Add(r);
        }
        var chosen = new List<PhysicalRect>();
        foreach (var r in cells.Values.SelectMany(cell => cell.Select((rect, rank) => (rect, rank)))
                     .OrderBy(pair => pair.rank).Select(pair => pair.rect))
        {
            int x = r.X + r.Width / 2, y = r.Y + r.Height / 2;
            if (chosen.Any(b => Math.Abs(b.X + b.Width / 2 - x) < 44 &&
                                Math.Abs(b.Y + b.Height / 2 - y) < 15)) continue;
            chosen.Add(r);
            if (chosen.Count == limit) break;
        }
        return chosen.OrderBy(b => b.Y + b.Height / 2).ThenBy(b => b.X).ToArray();
    }
}
