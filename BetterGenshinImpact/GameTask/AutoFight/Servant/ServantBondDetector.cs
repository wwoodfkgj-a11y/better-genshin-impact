using System;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

// 从原版 ArlecchinoBondDetector 复制取色条件，独立测量整条契，包含空契后的短条。
internal static class ServantBondDetector
{
    private static readonly Scalar LowerRgb = new(252, 120, 120);
    private static readonly Scalar UpperRgb = new(255, 160, 160);

    public static double? Read(Mat image)
    {
        if (image.Width < 1120 || image.Height < 1020) return null;
        using var crop = new Mat(image, new Rect(800, 1000, 320, 20));
        using var rgb = new Mat();
        using var mask = new Mat();
        Cv2.CvtColor(crop, rgb, ColorConversionCodes.BGR2RGB);
        Cv2.InRange(rgb, LowerRgb, UpperRgb, mask);
        using var sums = new Mat();
        Cv2.Reduce(mask, sums, ReduceDimension.Row, ReduceTypes.Sum, MatType.CV_32S);
        Span<int> heights = stackalloc int[320];
        for (var x = 0; x < heights.Length; x++)
            heights[x] = sums.At<int>(0, x) / 255;
        return Percent(heights);
    }

    internal static double Percent(ReadOnlySpan<int> heights)
    {
        double width = 0;
        int run = 0, area = 0, height = 0;
        for (var x = 0; x <= heights.Length; x++)
        {
            if (x < heights.Length && heights[x] >= 2)
            {
                run++;
                area += heights[x];
                height = Math.Max(height, heights[x]);
                continue;
            }
            if (run >= 6) width += (double)area / height;
            run = area = height = 0;
        }
        return Math.Min(200, width * 200 / 220);
    }
}
