using System;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

// 从原版 ArlecchinoBondDetector 复制取色条件，独立测量整条契，包含空契后的短条。
internal static class ServantBondDetector
{
    private static readonly Scalar LowerRgb = new(252, 120, 120);
    private static readonly Scalar UpperRgb = new(255, 160, 160);
    private const int Width = 320, Height = 20, MinWidth = 6, FullWidth = 220;
    // 契从血条右侧向左延伸。保留原版取样区右缘 (x=1060) 到血条圆角的余量。
    private const int MinRight = 1050 - 800;

    private readonly record struct Line(int Left, int Right)
    {
        public int Length => Right - Left;
        public bool Aligned(Line other) =>
            Math.Abs(Left - other.Left) <= 1 && Math.Abs(Right - other.Right) <= 1;
    }

    public static double? Read(Mat image) => Read(image, out _);

    public static double? Read(Mat image, out int? fullWidth)
    {
        fullWidth = null;
        if (image.Width < 1120 || image.Height < 1020) return null;
        using var crop = new Mat(image, new Rect(800, 1000, Width, Height));
        using var rgb = new Mat();
        Cv2.CvtColor(crop, rgb, ColorConversionCodes.BGR2RGB);
        if (TryReadOutline(rgb.AsSpan<Vec3b>(), out var percent, out fullWidth)) return percent;

        // 单边可见时仍使用原有严格色域，不对整块画面放宽取色。
        using var mask = new Mat();
        Cv2.InRange(rgb, LowerRgb, UpperRgb, mask);
        return Measure(mask.AsSpan<byte>());
    }

    private static bool TryReadOutline(ReadOnlySpan<Vec3b> rgb, out double? percent, out int? fullWidth)
    {
        // 1080p 血条上下各有一条粉色边线，平直段右端约为 x=1110。
        // 边线受光效或压缩影响时可相互补齐，中间的红血、数字不参与测宽。
        const int right = 1110 - 800;
        const int maxGap = 4;
        percent = null;
        fullWidth = null;
        int upperLeft = right, lowerLeft = right, paired = 0, gap = 0, middle = 0;
        var split = false;
        for (var x = right - 1; x >= 0; x--)
        {
            // 右端没有成对边线，走单边识别。
            if (x == right - MinWidth - 1 && paired == 0) return false;
            var upper = HasPink(rgb, x, 0, 4);
            var lower = HasPink(rgb, x, 16, 20);
            if (!upper && !lower)
            {
                gap++;
                continue;
            }
            if (gap > maxGap)
            {
                // 忽略横带之外的单侧火光。两边同时断开后又接续则无法确定宽度。
                if (upper && lower) split = true;
                continue;
            }
            gap = 0;
            if (upper) upperLeft = x;
            if (lower) lowerLeft = x;
            if (upper && lower)
            {
                paired++;
                if (IsPink(rgb[10 * Width + x])) middle++;
            }
        }
        var span = right - Math.Min(upperLeft, lowerLeft);
        if (span < MinWidth) return false;

        // 已看到两条边但有大段缺失、端点冲突或整片同色遮挡，本帧未知。
        // 不退回单边读数，以免把残存的亮段判成突然减契。
        if (split || paired < MinWidth || paired * 3 < span * 2 || middle * 3 > paired ||
            (right - Math.Max(upperLeft, lowerLeft) < FullWidth && Math.Abs(upperLeft - lowerLeft) > 1)) return true;
        percent = Math.Min(200, span * 200d / FullWidth);
        // 百分比已封顶时，实体边线仍能随普攻缩短。仅在上下边线一致时提供宽度。
        if (right - Math.Max(upperLeft, lowerLeft) >= FullWidth &&
            Math.Abs(upperLeft - lowerLeft) <= maxGap) fullWidth = span;
        return true;
    }

    private static bool HasPink(ReadOnlySpan<Vec3b> rgb, int x, int start, int end)
    {
        for (var y = start; y < end; y++)
            if (IsPink(rgb[y * Width + x])) return true;
        return false;
    }

    private static bool IsPink(Vec3b rgb) =>
        rgb.Item0 >= 225 && rgb.Item1 is >= 105 and <= 170 && rgb.Item2 is >= 105 and <= 170 &&
        Math.Abs(rgb.Item1 - rgb.Item2) <= 32;

    private static double? Measure(ReadOnlySpan<byte> mask)
    {
        // 先逐行找横带。直接把整张掩码按列求和，会把草地火光叠到契条上，
        // 既可能多算宽度，也可能抬高分母而误判减契。
        Span<Line> lines = stackalloc Line[Height];
        for (var y = 0; y < Height; y++)
            lines[y] = FindLine(mask.Slice(y * Width, Width));

        Line? bar = null;
        var obscured = false;
        for (var y = 0; y < Height;)
        {
            var top = y;
            var line = lines[y++];
            if (line.Length < MinWidth) continue;
            while (y < Height && line.Aligned(lines[y])) y++;
            var rows = y - top;
            if (rows >= line.Length) continue; // 竖向火苗
            if (rows > Height / 2)
            {
                obscured = true;
                continue;
            }
            // 血条中心在 y=1010。单行高亮只有在血条上下两侧端点完全一致时才采信。
            if (rows == 1 && !(top < 5 && lines[15..].Contains(line)))
            {
                // 相邻两行有重叠却对不齐，薄契条可能被火光遮住，不得按清零处理。
                if (y < Height && Math.Min(line.Right, lines[y].Right) -
                    Math.Max(line.Left, lines[y].Left) >= MinWidth) obscured = true;
                continue;
            }
            if (bar.HasValue && !bar.Value.Aligned(line)) return null;
            bar = line;
        }
        if (!bar.HasValue) return obscured ? null : 0;

        Span<int> heights = stackalloc int[Width];
        heights.Clear();
        foreach (var line in lines)
        {
            if (!bar.Value.Aligned(line)) continue;
            for (var x = line.Left; x < line.Right; x++) heights[x]++;
        }
        var percent = Percent(heights);
        return percent > 0 ? percent : null;
    }

    private static Line FindLine(ReadOnlySpan<byte> row)
    {
        Line longest = default;
        for (var x = row.Length; x >= MinRight;)
        {
            if (row[x - 1] == 0) { x--; continue; }
            var right = x;
            while (x > 0 && row[x - 1] != 0) x--;
            if (right - x > longest.Length) longest = new(x, right);
        }
        return longest;
    }

    internal static double Percent(ReadOnlySpan<int> heights)
    {
        double width = 0;
        int run = 0, area = 0, tallest = 0, second = 0;
        for (var x = 0; x <= heights.Length; x++)
        {
            if (x < heights.Length && heights[x] >= 2)
            {
                run++;
                area += heights[x];
                second = Math.Max(second, Math.Min(tallest, heights[x]));
                tallest = Math.Max(tallest, heights[x]);
                continue;
            }
            // 至少两列达到的高度才可作为整段条高。孤立高列按此高度截断，
            // 避免多一个同色像素就把整段宽度从 4/4 压到 4/5。
            if (run >= MinWidth) width += (double)(area - tallest + second) / second;
            run = area = tallest = second = 0;
        }
        return Math.Min(200, width * 200 / FullWidth);
    }
}
