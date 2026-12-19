using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.Common;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

internal sealed class ServantMonitor(Avatar avatar)
{
    private readonly object _sync = new();
    private readonly ServantTracker _tracker = new();
    private readonly AvatarActiveCheckContext _active = new();
    private int _generation, _sampleGeneration;
    private bool _otherAvatar;
    private SkillCdState _skill = SkillCdState.Unknown;
    private BurstReadyState _burst = BurstReadyState.Unknown;
    private double? _seconds;
    private long _nextE, _nextQ, _nextOcr;
    public volatile bool Fast;
    public bool OtherAvatar { get { lock (_sync) return _otherAvatar; } }

    public ServantReading Read(bool track)
    {
        lock (_sync)
        {
            var now = Environment.TickCount64;
            return track ? _tracker.TrackFrom(now) : _tracker.Read(now);
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _generation++;
            _tracker.Reset();
        }
    }

    public async Task Run(CancellationToken ct)
    {
        long nextWarning = 0;
        while (!ct.IsCancellationRequested && !AutoFightTask.FightEndTotoly)
        {
            var start = Environment.TickCount64;
            try
            {
                if (!AutoFightTask.IsReturningToFightPoint) Sample(start);
            }
            catch (Exception ex)
            {
                lock (_sync) _tracker.Hide();
                if (start >= nextWarning)
                {
                    TaskControl.Logger.LogWarning(ex, "仆人特化：本帧识别失败，继续检测");
                    nextWarning = start + 5000;
                }
            }
            int interval;
            lock (_sync) interval = _tracker.Confirming ? 10 : Fast ? 16 : 30;
            await Task.Delay((int)Math.Max(1, start + interval - Environment.TickCount64), ct).ConfigureAwait(false);
        }
    }

    private void Sample(long now)
    {
        // 单次取帧，避免在只读后台进入前台截图的窗口恢复流程。
        var generation = Volatile.Read(ref _generation);
        if (generation != _sampleGeneration)
        {
            // 回点或 Q 后必须从新画面获取技能状态，不能复用上一位置的 OCR。
            _nextE = _nextQ = _nextOcr = 0;
            _seconds = null;
            _sampleGeneration = generation;
        }
        var frame = TaskContext.Instance().Runtime?.Capture?.Capture();
        if (frame == null) return;
        using var content = new CaptureContent(frame.Frame, 0, 0);
        var image = content.CaptureRectArea;
        lock (_sync)
        {
            if (!_tracker.NewFrame(frame.FrameIdentity)) return;
        }

        var active = CombatHealthDetector.IsPaimonVisible(image)
            ? PartyAvatarSideIndexHelper.GetAvatarIndexIsActiveWithContext(image,
                avatar.CombatScenes.GetAvatars().Select(a => a.IndexRect).ToArray(), _active)
            : -1;
        if (active != avatar.Index)
        {
            lock (_sync)
            {
                if (active > 0)
                {
                    _otherAvatar = true;
                    _tracker.Reset();
                }
                else _tracker.Hide();
            }
            _nextE = _nextQ = _nextOcr = 0;
            _seconds = null;
            return;
        }

        var bond = ServantBondDetector.Read(image.SrcMat, out var fullWidth);
        var red = CombatHealthDetector.IsRedBlood(image);
        if (bond == null || (bond == 0 && !red && !CombatHealthDetector.IsGreenBlood(image)))
        {
            // 看不到血条时不能把 HUD 隐藏判成契量清零。
            lock (_sync) _tracker.Hide();
            return;
        }
        if (now >= _nextE)
        {
            _skill = avatar.IsESkillReadyByClassify(image).State;
            _nextE = now + 90;
        }
        if (now >= _nextQ)
        {
            _burst = Avatar.IsBurstReadyByClassify(image);
            _nextQ = now + 120;
        }
        if (bond <= 30 && _skill == SkillCdState.Cooldown && _burst == BurstReadyState.Ready)
        {
            if (now >= _nextOcr)
            {
                var cd = avatar.ReadSkillCdSecondsByOcr(image);
                _seconds = cd > 0 ? cd : null;
                _nextOcr = now + 300;
            }
        }
        else _seconds = null;

        lock (_sync)
        {
            if (generation != _generation || AutoFightTask.IsReturningToFightPoint) return;
            _otherAvatar = false;
            _tracker.Observe(now, bond.Value, red, _skill, _seconds,
                _burst == BurstReadyState.Ready, _burst != BurstReadyState.Unknown, fullWidth);
        }
    }
}
