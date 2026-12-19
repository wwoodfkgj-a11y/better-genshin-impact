using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Servant;
using OpenCvSharp;
using Xunit;

namespace Servant.Targeted;

public class ServantCombatTests
{
    // 使用虚拟时钟跑真实脚本和状态机。D 标记索敌，W 标记普攻，C 标记完成重击。
    private sealed class Fight : IServantCombatIO
    {
        public ServantCombat Combat { get; }
        public long Now { get; private set; }
        public bool Interrupted { get; set; }
        public bool Returning { get; set; }
        public bool FastSampling { get; set; }
        public ServantReading State = ServantReading.Unknown with { Bond = 0, QKnown = true };
        public readonly List<string> Actions = [];
        public ServantSkillReason? SkillReason { get; private set; }
        public readonly HashSet<ServantKey> Held = [];
        public Action<Fight>? Update;
        public int Resets;
        private long _pressed;
        public Fight(int delay = 0, string? search = null, string? normal = null)
        {
            Combat = new(this, new(ServantScript.Parse(search ?? "keydown(d),mousedown,wait(0.45),mouseup,keyup(d),wait(0.05)"),
                ServantScript.Parse(normal ?? ServantScript.DefaultNormal), 60, 5, delay));
        }
        public ServantReading Read(bool trackFromHere = false) => State with { At = Now };
        public void ResetBaseline() => Resets++;
        public void Key(ServantKey key, bool down)
        {
            Assert.True(down ? Held.Add(key) : Held.Remove(key));
            if (key == ServantKey.Attack)
            {
                if (down) _pressed = Now;
                else if (Now - _pressed >= 440) Actions.Add("C");
            }
            else if (down) Actions.Add(key.ToString());
        }
        public void Skill(ServantSkillReason reason, double? baseline, double? current)
        {
            SkillReason = reason;
            Actions.Add("E");
        }
        public void Burst() => Actions.Add("Q");
        public void Wait(int ms)
        {
            Assert.InRange(ms, 1, 10);
            Now += ms;
            Assert.True(Now <= 60000);
            Update?.Invoke(this);
        }
        public void Run(int ms = 10000)
        {
            Combat.Attack(ms);
            Assert.Empty(Held);
        }
        public void Miss()
        {
            Run();
            Assert.Equal(ServantCheckpoint.Miss, Combat.Checkpoint);
            Assert.True(Combat.PrepareCheck());
            Assert.False(Combat.PrepareCheck());
            Actions.Clear();
        }
        public void Gain(double value = 25) => State = State with
        {
            Gains = State.Gains + 1, Bond = value, ChangedAt = Now, LastLargeGain = Now
        };
        public void Lose() => State = State with { Losses = State.Losses + 1, Bond = 10, ChangedAt = Now };
    }

    [Fact]
    public void NoTargetHandsOffToTxtAndNeverRepeatsOpening()
    {
        var f = new Fight(400, ServantScript.DefaultSearch);
        f.Run();
        Assert.Equal("WWWWD", string.Concat(f.Actions.Take(5))); // 三次普攻后是索敌的 W+D
        Assert.Equal(6, f.Actions.Count(a => a == "C"));
        Assert.Equal(ServantPhase.MissNormals, f.Combat.Phase);
        var end = f.Now;
        Assert.True(f.Combat.PrepareCheck());
        Assert.Equal(490 + 400, f.Now - end);
        f.Actions.Clear();
        f.Run();
        Assert.Equal(ServantCheckpoint.Duration, f.Combat.Checkpoint);
        Assert.Equal(ServantPhase.Main, f.Combat.Phase);
        Assert.True(f.Combat.PrepareCheck());
        Assert.All(f.Actions, a => Assert.Equal("W", a));
        f.Run(490);
        Assert.Equal(ServantPhase.Main, f.Combat.Phase);
        var before = f.Now;
        Assert.True(f.Combat.PrepareCheck());
        Assert.Equal(1500 - 490, f.Now - before);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SearchInterruptsAndOnlyLossRequiresTxtBeforeE(bool gain)
    {
        var f = new Fight();
        if (!gain) f.State = f.State with { Bond = 40 };
        f.Update = x =>
        {
            if (x.Now != 1600) return;
            if (gain) x.Gain(); else x.Lose();
        };
        f.Run(1800);
        if (!gain)
        {
            Assert.Equal(ServantCheckpoint.SearchLoss, f.Combat.Checkpoint);
            Assert.DoesNotContain("E", f.Actions);
            Assert.True(f.Combat.PrepareCheck());
            f.Run(100);
        }
        Assert.Equal(new[] { "W", "W", "W", "D", "E" }, f.Actions);
        Assert.Equal(gain ? ServantSkillReason.SearchGain : ServantSkillReason.SearchLoss, f.SkillReason);
    }

    [Theory]
    [InlineData("gain", "WWCE")]
    [InlineData("late", "WWCWE")]
    [InlineData("loss", "WWCWE")]
    [InlineData("miss", "WWCW")]
    public void ProbeNeedsEvidenceAndUsesOnlyOneNormal(string signal, string expected)
    {
        var f = new Fight();
        f.Miss();
        f.State = f.State with { E = SkillCdState.Ready, Bond = 20 };
        var start = f.Now;
        f.Update = x =>
        {
            if (signal == "gain" && x.Now == start + 1400) x.Gain(45);
            if (x.Now != start + 1530) return;
            if (signal == "late") x.Gain(45);
            if (signal == "loss") x.Lose();
        };
        f.Run(2000);
        Assert.Equal(expected, string.Concat(f.Actions));
        if (signal == "miss")
        {
            Assert.Equal(ServantCheckpoint.ProbeMiss, f.Combat.Checkpoint);
            Assert.Equal(ServantPhase.Search, f.Combat.Phase);
        }
        else Assert.Equal(signal == "loss" ? ServantSkillReason.ProbeLoss : ServantSkillReason.ProbeGain, f.SkillReason);
    }

    [Theory]
    [InlineData(0, 0, null)]
    [InlineData(88, 88, null)]
    [InlineData(0, 28, "ProbeGain")]
    [InlineData(88, 80, "ProbeLoss")]
    public void ProbeIgnoresBurningGrassButKeepsRealHits(int before, int after, string? expected)
    {
        var f = new Fight();
        f.Miss();
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        using var hud = new Mat(image, new Rect(800, 1000, 320, 20));
        var color = new Scalar(135, 130, 252);
        var tracker = new ServantTracker();
        var start = f.Now;
        void Sample(int width, bool fire)
        {
            hud.SetTo(Scalar.Black);
            if (width > 0) image.Rectangle(new Rect(1110 - width, 1002, width, 3), color, -1);
            if (fire) image.Rectangle(new Rect(836, 1013, 32, 5), color, -1);
            var bond = ServantBondDetector.Read(image);
            if (bond.HasValue) tracker.Observe(f.Now, bond.Value, false, SkillCdState.Ready, null, false);
            else tracker.Hide();
            f.State = tracker.Read(f.Now);
        }
        f.Update = x =>
        {
            var elapsed = x.Now - start;
            if (elapsed % 20 != 0) return;
            // 重击结束前仅一帧增契。真实减契在补普攻期间发生，火光随后消失。
            var hitAt = after < before ? 1580 : 1420;
            Sample(elapsed < hitAt ? before : after, elapsed is >= 1420 and < 1680);
        };
        f.Run(2100);
        Assert.Equal(expected, f.SkillReason?.ToString());
        if (expected == null) Assert.Equal(ServantCheckpoint.ProbeMiss, f.Combat.Checkpoint);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FireAppearingOrDisappearingDoesNotInterruptSearch(bool litAtStart)
    {
        var f = new Fight();
        var tracker = new ServantTracker();
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        var color = new Scalar(135, 130, 252);
        image.Rectangle(new Rect(1022, 1002, 88, 3), color, -1);
        var clean = ServantBondDetector.Read(image)!.Value;
        image.Rectangle(new Rect(1050, 1011, 9, 9), color, -1);
        var lit = ServantBondDetector.Read(image)!.Value;
        f.Update = x =>
        {
            if (x.Now % 20 != 0) return;
            var fire = x.Now < 1600 ? litAtStart : !litAtStart;
            tracker.Observe(x.Now, fire ? lit : clean, false, SkillCdState.Ready, null, false);
            x.State = tracker.Read(x.Now);
        };
        f.Run(2200);
        Assert.Equal(ServantCheckpoint.Miss, f.Combat.Checkpoint);
        Assert.Equal("WWWDC", string.Concat(f.Actions));
    }

    [Theory]
    [InlineData(20)]
    [InlineData(20.5)]
    public void ReboundToProbeBaselineIsNotAnIncrease(double recovered)
    {
        var f = new Fight();
        f.Miss();
        f.State = f.State with { E = SkillCdState.Ready, Bond = 20 };
        var start = f.Now;
        f.Update = x =>
        {
            if (x.Now == start + 1150) x.Lose();
            if (x.Now == start + 1370) x.Gain(recovered);
        };
        f.Run(2200);
        Assert.DoesNotContain("E", f.Actions);
        Assert.Equal("WWCW", string.Concat(f.Actions));
        Assert.Equal(ServantCheckpoint.ProbeMiss, f.Combat.Checkpoint);
    }

    [Fact]
    public void SearchLossWhichDisappearsDuringCheckCannotCastSkill()
    {
        var f = new Fight(400);
        f.State = f.State with { Bond = 40 };
        f.Update = x =>
        {
            if (x.Now == 1600) x.Lose();
            if (x.Now == 1700) x.Gain(40);
        };
        f.Run();
        Assert.Equal(ServantCheckpoint.SearchLoss, f.Combat.Checkpoint);
        Assert.True(f.Combat.PrepareCheck());
        f.Actions.Clear();
        f.Run(100);
        Assert.Equal("D", Assert.Single(f.Actions));
    }

    [Fact]
    public void BurstProbeWithOnlyTransientGainCannotCastSkill()
    {
        var f = new Fight();
        f.State = f.State with { Red = true, QReady = true, Bond = 10 };
        f.Update = x =>
        {
            x.State = x.State with { Red = false, QReady = false, E = SkillCdState.Ready };
            if (x.Now == 2200) x.Gain(35);
            if (x.Now == 2400) x.Lose();
        };
        f.Run(2900);
        Assert.Equal("QCD", string.Concat(f.Actions));
    }

    [Fact]
    public void LostHudAfterProbeDoesNotRepeatCharge()
    {
        var f = new Fight();
        f.Miss();
        f.State = f.State with { E = SkillCdState.Ready };
        var start = f.Now;
        f.Update = x => x.State = x.State with { Bond = x.Now - start is >= 1400 and < 2000 ? null : 0 };
        f.Run();
        Assert.Equal("WWCW", string.Concat(f.Actions));
        Assert.Equal(ServantCheckpoint.ProbeMiss, f.Combat.Checkpoint);
    }

    [Theory]
    [InlineData(true, "WWWDEC")]
    [InlineData(false, "WWWDECWWC")]
    public void ConfirmedSkillCreatesOneContractAndCollectionHasOneRetry(bool success, string actions)
    {
        var f = new Fight();
        f.State = f.State with { E = SkillCdState.Ready };
        f.Update = x =>
        {
            if (x.Now == 1600) x.Gain();
            if (x.Now == 1850) x.State = x.State with { E = SkillCdState.Cooldown };
            if (success && x.Now == 2800) x.Gain(100);
        };
        f.Run(success ? 2820 : 4400);
        Assert.Equal(actions, string.Concat(f.Actions));
        Assert.False(f.Combat.Pending);
    }

    [Theory]
    [InlineData(3100)] // 补第一次普攻时确认
    [InlineData(3600)] // 补第二次普攻时确认
    public void LateCollectionDuringNormalsCancelsSecondCharge(int hitAt)
    {
        var f = new Fight();
        f.State = f.State with { E = SkillCdState.Ready };
        f.Update = x =>
        {
            if (x.Now == 1600) x.Gain();
            if (x.Now == 1850) x.State = x.State with { E = SkillCdState.Cooldown };
            if (x.Now == hitAt) x.Gain(200);
        };
        f.Run(4450);
        Assert.Single(f.Actions, a => a == "C");
        Assert.False(f.Combat.Pending);
        Assert.Equal(ServantPhase.Main, f.Combat.Phase);
    }

    [Fact]
    public void ContinuingHitsAfterCollectionStayInNormalLoopAcrossPercentCap()
    {
        var f = new Fight(400, ServantScript.DefaultSearch);
        var tracker = new ServantTracker();
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        using var hud = new Mat(image, new Rect(800, 1000, 320, 20));
        var color = new Scalar(128, 133, 249);
        f.Update = x =>
        {
            if (x.Now % 20 != 0) return;
            // 首次收契结果在补普攻期间到达，之后模拟持续命中，直到退出百分比封顶区。
            var width = x.Now switch
            {
                < 1600 => 0, < 3000 => 28, < 4000 => 267, < 4700 => 245,
                < 5400 => 228, < 6100 => 211, < 6800 => 195, _ => 180
            };
            hud.SetTo(Scalar.Black);
            if (width > 0)
            {
                image.Rectangle(new Rect(1110 - width, 1000, width, 4), color, -1);
                image.Rectangle(new Rect(1110 - width, 1017, width, 3), color, -1);
            }
            var bond = ServantBondDetector.Read(image, out var fullWidth)!.Value;
            var e = x.Now < 1860 ? SkillCdState.Ready : SkillCdState.Cooldown;
            tracker.Observe(x.Now, bond, false, e, null, false, fullWidth: fullWidth);
            x.State = tracker.Read(x.Now);
        };
        f.Run(7600);
        Assert.Equal(ServantCheckpoint.Duration, f.Combat.Checkpoint);
        Assert.Equal(ServantPhase.Main, f.Combat.Phase);
        Assert.Single(f.Actions, a => a == "E");
        Assert.Single(f.Actions, a => a == "C");
        Assert.False(f.Combat.Pending);
    }

    [Fact]
    public void SaturatedBarMovementDuringCheckKeepsNormalAttacks()
    {
        var f = new Fight(400);
        f.Miss();
        f.State = f.State with { Bond = 200, E = SkillCdState.Cooldown };
        f.Run();
        Assert.Equal(ServantCheckpoint.Stalled, f.Combat.Checkpoint);
        // 封顶区的宽度变化只更新时间，不生成可用于放 E 的增减计数。
        f.Update = x => x.State = x.State with { ChangedAt = x.Now };
        Assert.False(f.Combat.PrepareCheck());
        Assert.Equal(ServantPhase.Main, f.Combat.Phase);
    }

    [Fact]
    public void SaturatedBarMovementStopsSearchWithoutCastingSkill()
    {
        var f = new Fight(search: ServantScript.DefaultSearch);
        f.State = f.State with { Bond = 200, E = SkillCdState.Cooldown };
        f.Update = x =>
        {
            if (x.Now == 1800) x.State = x.State with { ChangedAt = x.Now };
        };
        f.Run(3000);
        Assert.Equal(ServantPhase.Main, f.Combat.Phase);
        Assert.DoesNotContain("C", f.Actions);
        Assert.DoesNotContain("E", f.Actions);
    }

    [Fact]
    public void SkillRequiresReadyTransitionOrCooldownReset()
    {
        var before = ServantReading.Unknown with { E = SkillCdState.Cooldown, Seconds = 5 };
        Assert.False(ServantCombat.SkillConfirmed(before, before));
        Assert.False(ServantCombat.SkillConfirmed(before, before with { Seconds = 4 }));
        Assert.True(ServantCombat.SkillConfirmed(before, before with { Seconds = 25 }));
        Assert.True(ServantCombat.SkillConfirmed(before with { E = SkillCdState.Ready }, before));
        Assert.False(ServantCombat.SkillConfirmed(ServantReading.Unknown, before));
    }

    [Theory]
    [InlineData(true, true, "WWWEQ")]
    [InlineData(false, true, "WWWQ")]
    [InlineData(false, false, "WWW")]
    public void RedInterruptsSearchOnlyWithReadyQ(bool ready, bool q, string expected)
    {
        var f = new Fight();
        f.Update = x =>
        {
            if (x.Now == 1500)
                x.State = x.State with { Red = true, E = ready ? SkillCdState.Ready : SkillCdState.Cooldown, QReady = q };
            if (x.Now == 1760) x.State = x.State with { E = SkillCdState.Cooldown };
        };
        f.Run(q ? 2300 : 1600);
        Assert.Equal(expected, string.Concat(f.Actions.Where(a => a != "D")));
        if (ready && q) Assert.Equal(ServantSkillReason.Rescue, f.SkillReason);
    }

    [Theory]
    [InlineData(30, 5.01, true, true)]
    [InlineData(30, 5, true, false)]
    [InlineData(31, 6, true, false)]
    [InlineData(0, 7, false, false)]
    public void LowBondRequiresReadyQAndStrictCdThreshold(int bond, double seconds, bool ready, bool shouldBurst)
    {
        var f = new Fight();
        f.Miss();
        f.State = f.State with { E = SkillCdState.Cooldown, Bond = bond, Seconds = seconds, QReady = ready };
        f.Run(1100);
        Assert.Equal(shouldBurst, f.Actions.Contains("Q"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AfterBurstWithoutGainAlwaysResumesSearchButOnlyRecentWeaponNeedsCheck(bool recent)
    {
        var f = new Fight();
        if (!recent) f.Miss();
        f.State = f.State with { E = SkillCdState.Cooldown, Seconds = 8, QReady = true };
        f.Update = x =>
        {
            if (recent && x.Now == 1600) x.Gain();
            if (x.Actions.Contains("Q")) x.State = x.State with { QReady = false };
        };
        f.Run();
        Assert.Equal(1, f.Resets);
        Assert.Equal(recent ? ServantCheckpoint.BurstMiss : ServantCheckpoint.Miss, f.Combat.Checkpoint);
        if (recent)
        {
            Assert.True(f.Combat.PrepareCheck());
            f.Actions.Clear();
            f.Run(100);
            Assert.Equal("D", Assert.Single(f.Actions));
        }
        else Assert.Equal("WWQCDC", string.Concat(f.Actions));
    }

    [Fact]
    public void BurstGainThenConfirmedSkillForcesCollectionAboveThreshold()
    {
        var f = new Fight();
        f.State = f.State with { Red = true, QReady = true };
        f.Update = x =>
        {
            x.State = x.State with { Red = false, QReady = false, E = x.Actions.Contains("E") ? SkillCdState.Cooldown : SkillCdState.Ready };
            if (x.Now == 2600) x.Gain(100);
            if (x.Now == 3800) x.Gain(150);
        };
        f.Run(3870);
        Assert.Equal("QCEC", string.Concat(f.Actions));
        Assert.Equal(ServantSkillReason.BurstGain, f.SkillReason);
        Assert.False(f.Combat.Pending);
    }

    [Fact]
    public void StalledCheckCancelsIfBondChangesWhileWaiting()
    {
        var f = new Fight(400);
        f.Miss();
        f.State = f.State with { Bond = 80 };
        f.Run();
        Assert.Equal(ServantCheckpoint.Stalled, f.Combat.Checkpoint);
        f.Update = x => x.Lose();
        Assert.False(f.Combat.PrepareCheck());
        Assert.Equal(ServantPhase.Main, f.Combat.Phase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StopAndReturnReleaseOnlyOwnedInputs(bool move)
    {
        var f = new Fight(search: ServantScript.DefaultSearch);
        f.Update = x =>
        {
            if (x.Now != 1700) return;
            Assert.Equal(3, x.Held.Count);
            if (move) x.Returning = true;
            else x.Interrupted = true;
        };
        f.Run();
        Assert.False(f.Combat.PrepareCheck());
        if (!move) return;
        f.Gain();
        f.Returning = false;
        f.Combat.Returned();
        f.Actions.Clear();
        f.Run(200);
        Assert.Equal("WD", string.Concat(f.Actions));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnconfirmedBurstDoesNotResetOrSpam(bool stillReady)
    {
        var f = new Fight();
        f.State = f.State with { Red = true, QReady = true };
        f.Update = x => x.State = x.State with { Red = false, QReady = stillReady, QKnown = stillReady };
        f.Run(3800);
        Assert.Equal("QW", string.Concat(f.Actions));
        Assert.Equal(0, f.Resets);
    }

    [Fact]
    public void PendingCollectionPrecedesLowBondReset()
    {
        var f = new Fight();
        f.State = f.State with { E = SkillCdState.Ready, QReady = true };
        f.Update = x =>
        {
            if (x.Now == 1600) x.Gain();
            if (x.Now == 1860) x.State = x.State with { E = SkillCdState.Cooldown, Seconds = 25 };
        };
        f.Run(2700);
        Assert.Equal("WWWDEC", string.Concat(f.Actions));
        Assert.True(f.Combat.Pending);
    }

    [Fact]
    public void StalledCheckWaitsAndResumesWithSearch()
    {
        var f = new Fight();
        f.Miss();
        f.State = f.State with { Bond = 80 };
        var start = f.Now;
        f.Run();
        Assert.True(f.Now >= start + 980 + 1500);
        Assert.Equal(ServantCheckpoint.Stalled, f.Combat.Checkpoint);
        Assert.True(f.Combat.PrepareCheck());
        f.Actions.Clear();
        f.Run(100);
        Assert.Equal("D", Assert.Single(f.Actions));
    }

    [Fact]
    public void RedDuringOpeningInterruptsImmediately()
    {
        var f = new Fight();
        f.Update = x =>
        {
            if (x.Now == 320) x.State = x.State with { Red = true, QReady = true };
        };
        f.Run(500);
        Assert.Equal("WQ", string.Concat(f.Actions));
    }

    [Fact]
    public void ExpiredWeaponWindowGoesStraightToSearch()
    {
        var f = new Fight();
        f.State = f.State with { E = SkillCdState.Cooldown, Seconds = 9 };
        f.Update = x =>
        {
            if (x.Now == 1600) x.Gain();
            if (x.Actions.Contains("Q")) x.State = x.State with { QReady = false };
        };
        f.Run();
        Assert.True(f.Combat.PrepareCheck());
        f.Run(6000);
        Assert.True(f.Combat.PrepareCheck());
        f.Actions.Clear();
        f.State = f.State with { QReady = true };
        f.Run();
        Assert.Equal("QCDC", string.Concat(f.Actions));
        Assert.Equal(ServantCheckpoint.Miss, f.Combat.Checkpoint);
    }

    [Fact]
    public void CustomNormalLongerThanASecondDoesNotDropTxtCheck()
    {
        var f = new Fight(normal: "attack(0.2),wait(1.1)");
        f.Run();
        Assert.Equal(ServantCheckpoint.Miss, f.Combat.Checkpoint);
        var end = f.Now;
        Assert.True(f.Combat.PrepareCheck());
        Assert.Equal(1300, f.Now - end);
    }

    [Fact]
    public void RejectedSkillDoesNotCreateContract()
    {
        var f = new Fight();
        f.State = f.State with { E = SkillCdState.Cooldown, Seconds = 8 };
        f.Update = x => { if (x.Now == 1600) x.Gain(); };
        f.Run(2400);
        Assert.False(f.Combat.Pending);
        Assert.Equal("WWWDEW", string.Concat(f.Actions));
    }
}
