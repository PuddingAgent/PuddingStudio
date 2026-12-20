using OpenCvSharp;

namespace StardewEntry;

// This profile is deliberately narrow. Unknown images never authorize a click.
internal enum Scene { Unknown, Title, SingleSave, Playing }
internal readonly record struct GameView(Scene Scene, int Slot = 0, int BarY = 0)
{
    public static GameView Inspect(Mat image)
    {
        if (image.Width != 1280 || image.Height != 720 || image.Type() != MatType.CV_8UC3) return default;
        // Sample small regions in physical client coordinates. No window borders or screen offsets.
        double Color(int x, int y, int w, int h, int r, int g, int b, int tolerance = 6)
        {
            using var region = new Mat(image, new Rect(x, y, w, h));
            using var mask = new Mat();
            Cv2.InRange(region, new Scalar(b-tolerance, g-tolerance, r-tolerance),
                new Scalar(b+tolerance, g+tolerance, r+tolerance), mask);
            return Cv2.CountNonZero(mask) / (double)(w*h);
        }

        // The hovered button is brighter and wider. The mouse can start on either button.
        bool Button(int x) =>
            (Color(x,542,160,108,255,215,137) > .3 && Color(x,542,160,108,206,82,82) > .05) ||
            (Color(x,542,160,108,255,255,192) > .3 && Color(x,542,160,108,239,115,115) > .05);
        if (Color(269,164,729,189,226,122,62) > .17 &&
            Button(430) && Button(678) && Button(917))
            return new(Scene.Title);

        // Populated first row, empty space below, row divider, time/coins and Back button.
        if (Color(272,264,788,186,255,210,132) > .98 &&
            Color(76,195,1114,17,133,54,5) > .2 &&
            Color(222,70,210,111,34,17,34) > .012 &&
            Color(885,133,235,54,34,17,34) > .008 &&
            Color(1060,630,130,50,206,82,82) > .06)
            return new(Scene.SingleSave);

        // Require the clock, energy bar and a selected toolbar slot, not just any change.
        if (Color(1081,17,174,147,220,123,5) > .06 &&
            Color(1231,503,34,192,0,255,0,18) > .16)
        {
            foreach (var y in new[] { 24, 632 })
            for (var i = 0; i < 12; i++)
            {
                int x = 256 + 64 * i;
                if (Color(x,y,64,64,175,5,14) > .04 && Color(x,y,64,64,255,37,48) > .04)
                    return new(Scene.Playing, i+1, y+32);
            }
        }
        return default;
    }
}
