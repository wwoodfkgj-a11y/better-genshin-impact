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
