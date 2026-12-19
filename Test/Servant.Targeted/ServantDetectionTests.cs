using System.Text.Json;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Servant;
using OpenCvSharp;
using Xunit;

namespace Servant.Targeted;

public class ServantDetectionTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(28)]
    [InlineData(220)]
    public void DetectsEmptyShortAndFullBondDespiteNoise(int width)
    {
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        var color = new Scalar(135, 130, 252);
        if (width > 0) image.Rectangle(new Rect(1060 - width, 1001, width, 4), color, -1);
        image.Rectangle(new Rect(801, 1010, 25, 1), color, -1);
        image.Rectangle(new Rect(1100, 1002, 5, 10), color, -1);
        Assert.Equal(width * 200d / 220, ServantBondDetector.Read(image)!.Value, 4);
    }

    [Fact]
    public void MeasuresFractionalColumns()
    {
        Assert.Equal(5.5 * 200 / 220, ServantBondDetector.Percent([2,4,4,4,4,4]), 5);
    }

    [Fact]
    public void AttacksAbovePercentCapRefreshActivityWithoutGrantingSkillHits()
    {
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        using var hud = new Mat(image, new Rect(800, 1000, 320, 20));
        var tracker = new ServantTracker();
        ServantReading Sample(int at, int top, int bottom)
        {
            hud.SetTo(Scalar.Black);
            var color = new Scalar(128, 133, 249);
            image.Rectangle(new Rect(1110 - top, 1000, top, 4), color, -1);
            image.Rectangle(new Rect(1110 - bottom, 1017, bottom, 3), color, -1);
            var percent = ServantBondDetector.Read(image, out var width)!.Value;
            Assert.Equal(200, percent);
            tracker.Observe(at, percent, false, SkillCdState.Cooldown, null, false, fullWidth: width);
            return tracker.Read(at);
        }

        // 收契后约 267px，连续两次普攻后约 245px、228px。三者均已封顶。
        Sample(0, 267, 267);
        var start = Sample(40, 267, 267);
        Assert.Equal(start.ChangedAt, Sample(80, 246, 242).ChangedAt);
        Assert.Equal(120, Sample(120, 245, 243).ChangedAt);
        Assert.Equal(120, Sample(160, 228, 225).ChangedAt);
        var end = Sample(200, 228, 227);
        Assert.Equal(200, end.ChangedAt);
        Assert.False(end.ChangedSince(start));
        Assert.Equal(start.LastLargeGain, end.LastLargeGain);

        // 边缘抖动、只遮住一侧、单帧闪烁都不该推迟真正的停滞判断。
        Sample(240, 226, 226);
        Sample(280, 226, 226);
        Sample(320, 245, 228);
        Sample(360, 245, 228);
        Sample(400, 267, 267);
        Assert.Equal(end.ChangedAt, Sample(440, 228, 228).ChangedAt);
    }

    [Fact]
    public void SinglePixelAboveBarCannotSimulateWeaponGainWhenItDisappears()
    {
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        var color = new Scalar(135, 130, 252);
        image.Rectangle(new Rect(895, 1005, 165, 4), color, -1);
        var clean = ServantBondDetector.Read(image);
        image.Rectangle(new Rect(940, 1001, 1, 1), color, -1);
        Assert.Equal(clean, ServantBondDetector.Read(image));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(28)]
    [InlineData(165)]
    public void DetachedFireAndOverlappingColumnsDoNotChangeBond(int width)
    {
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        var color = new Scalar(135, 130, 252);
        if (width > 0) image.Rectangle(new Rect(1110 - width, 1002, width, 3), color, -1);
        // 刻意让火光与契条完全同色。左侧亮斑、契条下方亮斑、两道错开的单行亮光。
        image.Rectangle(new Rect(823, 1001, 31, 4), color, -1);
        image.Rectangle(new Rect(1085, 1011, 9, 9), color, -1);
        image.Rectangle(new Rect(876, 1000, 32, 1), color, -1);
        image.Rectangle(new Rect(878, 1012, 32, 1), color, -1);
        Assert.Equal(width * 200d / 220, ServantBondDetector.Read(image)!.Value, 4);
    }

    [Fact]
    public void FlameTouchingOneRowAndCrossingBarCannotMoveItsEdges()
    {
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        var color = new Scalar(140, 144, 255);
        image.Rectangle(new Rect(1000, 1003, 110, 4), color, -1);
        image.Rectangle(new Rect(978, 1000, 22, 4), color, -1);
        image.Rectangle(new Rect(1020, 1000, 12, 19), color, -1);
        Assert.Equal(100d, ServantBondDetector.Read(image));
    }

    [Fact]
    public void ConflictingHorizontalBandsAreUnknownInsteadOfGainOrLoss()
    {
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        var color = new Scalar(135, 130, 252);
        image.Rectangle(new Rect(1082, 1002, 28, 3), color, -1);
        image.Rectangle(new Rect(1030, 1016, 80, 3), color, -1);
        Assert.Null(ServantBondDetector.Read(image));
    }

    [Fact]
    public void MatchingThinUpperAndLowerEdgesCountAsOneBar()
    {
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        var color = new Scalar(135, 130, 252);
        image.Rectangle(new Rect(1082, 1003, 28, 1), color, -1);
        Assert.Equal(0, ServantBondDetector.Read(image));
        image.Rectangle(new Rect(1082, 1017, 28, 1), color, -1);
        Assert.Equal(28 * 200d / 220, ServantBondDetector.Read(image)!.Value, 4);
    }

    [Fact]
    public void DamagedTwoRowBarIsNotReadAsZero()
    {
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        var color = new Scalar(135, 130, 252);
        image.Rectangle(new Rect(1022, 1002, 88, 2), color, -1);
        Assert.Equal(80d, ServantBondDetector.Read(image));
        image.Rectangle(new Rect(1000, 1000, 22, 3), color, -1);
        Assert.Null(ServantBondDetector.Read(image));
    }

    [Fact]
    public void WashedOutBarIsUnknown()
    {
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        image.Rectangle(new Rect(950, 1000, 169, 20), new Scalar(140, 144, 255), -1);
        Assert.Null(ServantBondDetector.Read(image));
    }

    [Theory]
    [InlineData(28)]
    [InlineData(88)]
    [InlineData(165)]
    [InlineData(300)]
    public void PairedOutlineSurvivesColorShiftsAndBrokenRows(int width)
    {
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        // 录像中契条上下边线的典型取色。红通道有时会低于原有的 252。
        var left = 1110 - width;
        image.Rectangle(new Rect(left, 1000, width, 4), new Scalar(127, 129, 250), -1);
        image.Rectangle(new Rect(left, 1017, width, 3), new Scalar(128, 133, 249), -1);
        image.Rectangle(new Rect(810, 1005, 87, 10), new Scalar(89, 90, 255), -1);
        image.Rectangle(new Rect(left + 5, 1017, width / 5, 3), Scalar.Black, -1);
        image.Rectangle(new Rect(1094, 1000, 3, 20), Scalar.Black, -1);
        image.Rectangle(new Rect(1098, 1000, 9, 2), new Scalar(136, 140, 255), -1);
        Assert.Equal(Math.Min(200, width * 200d / 220), ServantBondDetector.Read(image)!.Value, 4);
    }

    [Fact]
    public void RelaxedColorAloneCannotTurnFireIntoBond()
    {
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        var glare = new Scalar(127, 129, 250);
        image.Rectangle(new Rect(1040, 1000, 70, 4), glare, -1);
        image.Rectangle(new Rect(810, 1016, 42, 4), glare, -1);
        Assert.Equal(0, ServantBondDetector.Read(image));
    }

    [Fact]
    public void SplitOutlineDoesNotBecomeAShorterBar()
    {
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        var color = new Scalar(140, 144, 255);
        image.Rectangle(new Rect(1000, 1000, 110, 4), color, -1);
        image.Rectangle(new Rect(1000, 1017, 110, 3), color, -1);
        image.Rectangle(new Rect(1050, 1000, 18, 20), Scalar.Black, -1);
        Assert.Null(ServantBondDetector.Read(image));
    }

    [Fact]
    public void OutlineFlickerCannotTriggerSkillButRealChangesStillCount()
    {
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        using var hud = new Mat(image, new Rect(800, 1000, 320, 20));
        var tracker = new ServantTracker();
        ServantReading Sample(long time, int width, int damaged = 0)
        {
            hud.SetTo(Scalar.Black);
            if (width > 0)
            {
                var color = new Scalar(128, 133, 249);
                image.Rectangle(new Rect(1110 - width, 1000, width, 4), color, -1);
                image.Rectangle(new Rect(1110 - width + damaged, 1017, width - damaged, 3), color, -1);
            }
            var value = ServantBondDetector.Read(image);
            if (value.HasValue) tracker.Observe(time, value.Value, false, SkillCdState.Ready, null, false);
            else tracker.Hide();
            return tracker.Read(time);
        }

        Sample(0, 0);
        var empty = Sample(33, 0);
        var hit = Sample(66, 28);
        Assert.True(hit.GainedSince(empty));
        Assert.Null(Sample(100, 28, 4).Bond);
        Assert.Null(Sample(133, 28, 4).Bond);
        Assert.False(Sample(166, 28).ChangedSince(hit));
        Assert.False(Sample(200, 25).LostSince(hit));
        Assert.True(Sample(233, 25).LostSince(hit));
    }

    [Fact]
    public void RecognitionStartedBeforeChargeCannotSupplyTheHit()
    {
        var tracker = new ServantTracker();
        void Sample(int time, double bond) => tracker.Observe(time, bond, false, SkillCdState.Ready, null, false);
        Sample(10, 0);
        Sample(20, 0);
        var baseline = tracker.TrackFrom(50);
        Sample(40, 25); // 动作开始前的画面，分类器稍后才返回。
        Assert.Equal(baseline, tracker.Read(60));
        Sample(70, 25);
        Assert.True(tracker.Read(70).GainedSince(baseline));
    }

    [Fact]
    public void DistinctFramesAndCandidates()
    {
        var tracker = new ServantTracker();
        void Sample(int time, int frame, double bond)
        {
            if (tracker.NewFrame(frame)) tracker.Observe(time, bond, true, SkillCdState.Ready, null, true);
        }
        Sample(0, 1, 0);
        Sample(10, 1, 0);
        Assert.Null(tracker.Read(10).Bond);
        Sample(20, 2, 0);
        Sample(30, 3, 20);
        Assert.Equal(1, tracker.Read(30).Gains);
        Sample(40, 4, 18.5);
        Sample(50, 4, 18.5);
        Assert.Equal(0, tracker.Read(50).Losses);
        tracker.TrackFrom(50);
        Sample(60, 5, 18.5);
        Assert.Equal(0, tracker.Read(60).Losses);
        Sample(70, 6, 18.5);
        Assert.Equal(1, tracker.Read(70).Losses);
        Sample(80, 7, 19.9);
        Sample(90, 8, 19.9);
        Assert.False(tracker.Read(90).Red);
        Sample(100, 9, 19.9);
        Assert.True(tracker.Read(100).Red);
        Assert.Equal(1, tracker.Read(100).Gains);
        Assert.Null(tracker.Read(350).Bond);
        tracker.Reset();
        Sample(400, 10, 150);
        Sample(420, 11, 150);
        Assert.Equal(0, tracker.Read(420).Gains);
        Assert.False(tracker.Read(420).Red);
    }

    [Fact]
    public void ScriptsSupportFullDefaultGrammar()
    {
        var search = ServantScript.Parse(ServantScript.DefaultSearch);
        Assert.Equal(6, search.Count(s => s.Delay == 450));
        Assert.Equal(490, ServantScript.Parse(ServantScript.DefaultNormal).Sum(s => s.Delay));
        Assert.Equal(250, ServantScript.Parse("attack(0.2)\n S(0.05)").Sum(s => s.Delay));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("keydown(e),keyup(e)")]
    [InlineData("wait(NaN)")]
    [InlineData("wait(-1)")]
    [InlineData("mousedown")]
    [InlineData("mouseup")]
    [InlineData("w(2),xxx")]
    public void InvalidUnitAloneFallsBackAndWarns(string script)
    {
        var warnings = new List<string>();
        Assert.Equal(ServantScript.Parse(ServantScript.DefaultNormal),
            ServantScript.Load(script, ServantScript.DefaultNormal, warnings.Add));
        Assert.Single(warnings);
    }

    [Fact]
    public void ExistingAndGroupSettingsRoundTripIndependently()
    {
        var old = JsonSerializer.Deserialize<AutoFightConfig>("""{"ArlecchinoAutoEnabled":true,"QiKong":45}""")!;
        Assert.False(old.ServantAutoEnabled);
        Assert.False(old.ServantRedOnly);
        Assert.Equal(60, old.ServantCollectPercent);
        Assert.Equal(5, old.ServantResetSeconds);
        Assert.Equal(0.4, old.ServantBeforeCheckSeconds);
        Assert.Equal(ServantScript.DefaultSearch, old.ServantSearchScript);
        var group = new AutoFightConfig
        {
            ServantAutoEnabled = true, ServantRedOnly = true, ServantCollectPercent = 105,
            ServantResetSeconds = 2.5, ServantBeforeCheckSeconds = 0, ServantNormalScript = "attack(0.2)"
        };
        var copy = JsonSerializer.Deserialize<AutoFightConfig>(JsonSerializer.Serialize(group))!;
        Assert.True(copy.ServantAutoEnabled && copy.ServantRedOnly);
        Assert.False(copy.ArlecchinoAutoEnabled);
        Assert.Equal(105, copy.ServantCollectPercent);
        Assert.Equal(2.5, copy.ServantResetSeconds);
        Assert.Equal(0, copy.ServantBeforeCheckSeconds);
        Assert.Equal("attack(0.2)", copy.ServantNormalScript);
        Assert.Equal(ServantScript.DefaultNormal, old.ServantNormalScript);
        Assert.True(old.ArlecchinoAutoEnabled);
        Assert.Equal(45, old.QiKong);
    }
}
