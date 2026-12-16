using OpenCvSharp;
using PuddingComputer.Windows;

namespace PuddingComputer.WindowsTests;

internal static class SyntheticDesktop
{
    public static ScreenCapture Create()
    {
        var desktop = new Mat(600, 1000, MatType.CV_8UC4, Scalar.White);
        Cv2.Rectangle(desktop, new Rect(320, 200, 96, 32), Scalar.Black, 2);
        return new ScreenCapture(desktop, new(-200, -50, desktop.Width, desktop.Height));
    }
}
