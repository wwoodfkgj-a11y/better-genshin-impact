using System;
using BetterGenshinImpact.GameTask.AutoFight.Model;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

internal readonly record struct ServantReading(
    long At, double? Bond, int Gains, int Losses, long ChangedAt, bool Red,
    SkillCdState E, double? Seconds, bool QReady, long LastLargeGain = -1, bool QKnown = true)
{
    public const double MinChange = 1.5;

    // 增减计数只说明期间发生过变化。契量回到动作起点时，不能把回弹当成一次新命中。
    public bool GainedSince(ServantReading baseline) =>
        Gains > baseline.Gains && Bond - baseline.Bond >= MinChange;

    public bool LostSince(ServantReading baseline) =>
        Losses > baseline.Losses && baseline.Bond - Bond >= MinChange;

    public bool ChangedSince(ServantReading baseline) => Gains != baseline.Gains || Losses != baseline.Losses;
    public static ServantReading Unknown => new(-1, null, 0, 0, 0, false, SkillCdState.Unknown, null, false, QKnown: false);
}

// 由采样线程更新。动作线程只取快照和指定跟踪起点，不在动作中同步截图。
internal sealed class ServantTracker
{
    private ServantReading _value = ServantReading.Unknown;
    private long? _lastFrame;
    private long _trackStart;
    private long? _redSince;
    private int _candidate;
    private double? _first;
    private bool _visible;
    public bool Confirming => _candidate != 0 || _first.HasValue;

    public bool NewFrame(long? frame)
    {
        if (frame.HasValue && frame == _lastFrame) return false;
        _lastFrame = frame;
        return true;
    }

    public ServantReading Read(long now) =>
        _visible && now - _value.At < 250 ? _value : ServantReading.Unknown;

    public void Hide()
    {
        _visible = false;
        _candidate = 0;
        _first = null;
        _redSince = null;
    }

    public void Reset()
    {
        Hide();
        _value = ServantReading.Unknown;
    }

    public ServantReading TrackFrom(long now)
    {
        _trackStart = now;
        _candidate = 0;
        return Read(now);
    }

    public void Observe(long now, double bond, bool red, SkillCdState e, double? seconds, bool qReady, bool qKnown = true)
    {
        // now 是后台取帧开始时间，图标分类和 OCR 可能跨过动作起点。
        if (now < _trackStart) return;
        if (now - _value.At >= 250) Hide();
        _visible = true;
        _redSince = red ? _redSince ?? now : null;
        var next = _value with
        {
            At = now, Red = _redSince.HasValue && now - _redSince >= 100,
            E = e, Seconds = seconds, QReady = qReady, QKnown = qKnown
        };

        if (_value.Bond is not double stable)
        {
            if (_first is double previous && Math.Abs(previous - bond) < ServantReading.MinChange)
            {
                next = next with { Bond = bond, ChangedAt = now };
                _first = null;
            }
            else _first = bond;
        }
        else
        {
            var delta = bond - stable;
            var direction = Math.Abs(delta) >= ServantReading.MinChange ? Math.Sign(delta) : 0;
            if (delta >= 20 || (direction != 0 && direction == _candidate))
            {
                next = next with
                {
                    Bond = bond, ChangedAt = now,
                    Gains = next.Gains + (direction > 0 ? 1 : 0),
                    Losses = next.Losses + (direction < 0 ? 1 : 0),
                    LastLargeGain = delta >= 20 ? now : next.LastLargeGain
                };
                _candidate = 0;
            }
            else _candidate = direction;
        }
        _value = next;
    }
}
