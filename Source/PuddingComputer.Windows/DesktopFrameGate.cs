using OpenCvSharp;

namespace PuddingComputer.Windows;

/// <summary>A changed, quiet thumbnail is a good time to return an image, never proof of success.</summary>
internal sealed class DesktopFrameGate(Mat baseline, int settleMs)
{
    private readonly byte[] _baseline = Thumbnail(baseline);
    private byte[]? _anchor;
    private long _since;

    internal bool Changed { get; private set; }

    public bool Update(Mat bgr, long elapsedMs)
    {
        var thumb = Thumbnail(bgr);
        Changed = Different(_baseline, thumb);
        if (!Changed)
        {
            _anchor = null;
            return false;
        }
        // Compare to the beginning of the quiet interval so slow transitions accumulate.
        if (_anchor is null || Different(_anchor, thumb))
        {
            _anchor = thumb;
            _since = elapsedMs;
            return false;
        }
        return elapsedMs - _since >= settleMs;
    }

    private static byte[] Thumbnail(Mat source)
    {
        using var resized = new Mat();
        Cv2.Resize(source, resized, new Size(Math.Min(160, source.Width), Math.Min(100, source.Height)),
            interpolation: InterpolationFlags.Area);
        var data = new byte[resized.Width * resized.Height * 3];
        System.Runtime.InteropServices.Marshal.Copy(resized.Data, data, 0, data.Length);
        return data;
    }

    private static bool Different(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) throw new InvalidOperationException("Frame geometry changed.");
        var required = Math.Max(1, a.Length / (3 * 2000));
        for (int i = 0; i < a.Length; i += 3)
            if ((Math.Abs(a[i] - b[i]) > 12 || Math.Abs(a[i+1] - b[i+1]) > 12 ||
                 Math.Abs(a[i+2] - b[i+2]) > 12) && --required == 0) return true;
        return false;
    }
}
