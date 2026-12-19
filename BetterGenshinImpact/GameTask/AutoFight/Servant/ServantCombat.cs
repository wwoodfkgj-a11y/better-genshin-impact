using System;
using System.Collections.Generic;
using BetterGenshinImpact.GameTask.AutoFight.Model;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

internal interface IServantCombatIO
{
    long Now { get; }
    bool Interrupted { get; }
    bool Returning { get; }
    bool FastSampling { set; }
    ServantReading Read(bool trackFromHere = false);
    void ResetBaseline();
    void Key(ServantKey key, bool down);
    void Skill(ServantSkillReason reason, double? baseline, double? current);
    void Burst();
    void Wait(int ms);
}

internal enum ServantCheckpoint { None, Duration, Miss, SearchLoss, ProbeMiss, Stalled, BurstMiss, Return }
internal enum ServantSkillReason { SearchGain, SearchLoss, ProbeGain, ProbeLoss, BurstGain, Rescue }
internal enum ServantPhase
{
    Opening, Search, ObserveSearch, MissNormals, Main, Probe, ProbeNormals,
    Skill, ConfirmSkill, Collect, ObserveCollect, RetryNormals,
    Burst, ConfirmBurst, AfterBurst, ObserveBurst
}

internal sealed record ServantOptions(ServantStep[] Search, ServantStep[] Normal,
    int CollectPercent, double ResetSeconds, int BeforeCheckMs);

// 每场战斗一个实例。仅由 TXT 执行线程推进，后台读屏不持有键鼠。
internal sealed class ServantCombat(IServantCombatIO io, ServantOptions options)
{
    private readonly HashSet<ServantKey> _held = [];
    private ServantReading _baseline, _beforeSkill, _beforeCheck;
    private ServantSkillReason _skillReason;
    private int _remaining = 3;
    private long _mainSince, _observeAfter;
    private long _skillAt = -10000, _burstAt = -10000, _checkedAt = -10000;
    private long? _weaponAt;
    private bool _saving, _collectAfterSkill, _retry, _lastHeavy;
    private bool _skillConfirmed;
    internal bool Pending { get; private set; }
    internal ServantPhase Phase { get; private set; } = ServantPhase.Opening;
    internal ServantCheckpoint Checkpoint { get; private set; }

    public void Returned()
    {
        Release();
        _saving = _collectAfterSkill = _retry = _lastHeavy = Pending = false;
        io.ResetBaseline();
        Phase = ServantPhase.Search;
        Checkpoint = ServantCheckpoint.Return;
    }

    public void Attack(int durationMs)
    {
        Checkpoint = ServantCheckpoint.None;
        var until = io.Now + durationMs;
        try
        {
            while (Checkpoint == ServantCheckpoint.None && !io.Interrupted)
            {
                if (io.Returning) { Returned(); return; }
                if (io.Now >= until)
                {
                    Request(ServantCheckpoint.Duration, Phase);
                    return;
                }

                var state = io.Read();
                if (Rescue(state)) continue;
                io.FastSampling = Phase is not (ServantPhase.Main or ServantPhase.Opening or ServantPhase.MissNormals);
                // 识别暂时不可用时保留当前阶段（包括重击后的观察阶段），不重复发键。
                if (state.Bond == null && Phase is not (ServantPhase.Opening or ServantPhase.ConfirmSkill or ServantPhase.ConfirmBurst))
                {
                    io.Wait(10);
                    continue;
                }
                Tick(state, until);
            }
        }
        finally
        {
            Release();
            io.FastSampling = false;
        }
    }

    private void Tick(ServantReading state, long until)
    {
        // 首次重击的增契可能晚于 150ms。补普攻期间保留原基准，重试前再核对。
        if (_retry && Phase is (ServantPhase.RetryNormals or ServantPhase.Collect) && Gained(state))
        {
            FinishCollection();
            return;
        }

        switch (Phase)
        {
            case ServantPhase.Opening:
            case ServantPhase.MissNormals:
            case ServantPhase.RetryNormals:
                if (!Play(options.Normal, until)) return;
                if (--_remaining > 0) return;
                if (Phase == ServantPhase.Opening) Phase = ServantPhase.Search;
                else if (Phase == ServantPhase.RetryNormals) Phase = ServantPhase.Collect;
                else Main();
                break;

            case ServantPhase.Search:
                _baseline = io.Read(true);
                if (_baseline.Bond == null) return;
                var completed = Play(options.Search, until, search: true);
                if (Phase != ServantPhase.Search || io.Interrupted || io.Returning) return;
                if (completed || io.Now < until) Phase = ServantPhase.ObserveSearch;
                else Main();
                break;

            case ServantPhase.ObserveSearch:
                if (Gained(state)) QueueSkill(ServantSkillReason.SearchGain);
                else if (state.LostSince(_baseline))
                {
                    _skillReason = ServantSkillReason.SearchLoss;
                    Request(ServantCheckpoint.SearchLoss, ServantPhase.Skill);
                }
                else if (state.ChangedAt > _baseline.ChangedAt && !state.ChangedSince(_baseline))
                {
                    // 封顶区已确认边线移动，停止索敌并继续普攻，不据此放 E。
                    Main();
                }
                else
                {
                    _remaining = 2;
                    Request(ServantCheckpoint.Miss, ServantPhase.MissNormals);
                }
                break;

            case ServantPhase.Main:
                if (Pending && state.Bond < options.CollectPercent)
                {
                    _retry = false;
                    Phase = ServantPhase.Collect;
                }
                else if (state.E == SkillCdState.Ready && io.Now - _skillAt >= 900)
                    Phase = ServantPhase.Probe;
                else if (state.Bond <= 30 && state.E == SkillCdState.Cooldown &&
                         state.Seconds > options.ResetSeconds && CanBurst(state))
                    Phase = ServantPhase.Burst;
                else if (state.Bond > 30 && io.Now - Math.Max(_mainSince, state.ChangedAt) >= 1500)
                    Request(ServantCheckpoint.Stalled, ServantPhase.Search);
                else Play(options.Normal, until);
                break;

            case ServantPhase.Probe:
                if (!Charge(until)) return;
                _remaining = 1;
                Phase = ServantPhase.ProbeNormals;
                break;

            case ServantPhase.ProbeNormals:
                if (Gained(state))
                    QueueSkill(ServantSkillReason.ProbeGain);
                else if (_remaining == 0 && state.LostSince(_baseline))
                    QueueSkill(ServantSkillReason.ProbeLoss);
                else if (_remaining == 0)
                    Request(ServantCheckpoint.ProbeMiss, ServantPhase.Search);
                else if (Play(options.Normal, until)) _remaining--;
                break;

            case ServantPhase.Skill:
                // TXT check、切人和短暂的 HUD 遮挡都可能让原有命中证据失效。
                if (!StillHasHit(state))
                {
                    _collectAfterSkill = false;
                    Phase = ServantPhase.Search;
                    return;
                }
                _beforeSkill = state;
                _skillConfirmed = false;
                io.Skill(_skillReason, _saving ? null : _baseline.Bond, state.Bond);
                _skillAt = io.Now;
                _lastHeavy = true;
                Phase = ServantPhase.ConfirmSkill;
                break;

            case ServantPhase.ConfirmSkill:
                var elapsed = io.Now - _skillAt;
                if (elapsed >= 250 && state.At >= _skillAt && state.At <= _skillAt + 1100 &&
                    SkillConfirmed(_beforeSkill, state))
                    _skillConfirmed = Pending = true;
                // 已在冷却时只试按，不为无效的 E 空等整个确认窗口。
                var wait = _skillConfirmed ? 600 : _beforeSkill.E == SkillCdState.Cooldown ? 250 : 1100;
                if (elapsed < wait)
                {
                    io.Wait(10);
                    return;
                }
                if (_saving) Phase = ServantPhase.Burst;
                else if (_collectAfterSkill && _skillConfirmed)
                {
                    _retry = false;
                    Phase = ServantPhase.Collect;
                }
                else Main();
                _collectAfterSkill = false;
                break;

            case ServantPhase.Collect:
            case ServantPhase.AfterBurst:
                if (!Charge(until)) return;
                _observeAfter = io.Now + 150;
                Phase = Phase == ServantPhase.Collect ? ServantPhase.ObserveCollect : ServantPhase.ObserveBurst;
                break;

            case ServantPhase.ObserveCollect:
                if (state.At < _observeAfter) { io.Wait(10); return; }
                if (Gained(state) || _retry) FinishCollection();
                else
                {
                    _retry = true;
                    _remaining = 2;
                    Phase = ServantPhase.RetryNormals;
                }
                break;

            case ServantPhase.Burst:
                _saving = false;
                if (!CanBurst(state)) { Main(); return; }
                io.Burst();
                _lastHeavy = true;
                _burstAt = io.Now;
                Phase = ServantPhase.ConfirmBurst;
                break;

            case ServantPhase.ConfirmBurst:
                if (state.At >= _burstAt + 2050 && state.At <= _burstAt + 3300 &&
                    state.QKnown && !state.QReady)
                {
                    Pending = false;
                    io.ResetBaseline();
                    Phase = ServantPhase.AfterBurst;
                }
                else if (io.Now >= _burstAt + 3300) Main();
                else io.Wait(10);
                break;

            case ServantPhase.ObserveBurst:
                if (state.At < _observeAfter) { io.Wait(10); return; }
                if (Gained(state))
                {
                    _collectAfterSkill = true;
                    QueueSkill(ServantSkillReason.BurstGain);
                }
                else if (_weaponAt == null || io.Now - _weaponAt > 14000)
                    Phase = ServantPhase.Search;
                else Request(ServantCheckpoint.BurstMiss, ServantPhase.Search);
                break;
        }
    }

    internal static bool SkillConfirmed(ServantReading before, ServantReading after) =>
        after.E == SkillCdState.Cooldown &&
        (before.E == SkillCdState.Ready || after.Seconds > before.Seconds + 1);

    private bool CanBurst(ServantReading state) => state.QReady && io.Now - _burstAt >= 3300;

    private bool Rescue(ServantReading state)
    {
        if (!state.Red || !CanBurst(state) || _saving ||
            Phase is ServantPhase.Burst or ServantPhase.ConfirmBurst) return false;
        Release();
        _collectAfterSkill = false;
        _saving = state.E == SkillCdState.Ready && io.Now - _skillAt >= 900;
        if (_saving) QueueSkill(ServantSkillReason.Rescue);
        else Phase = ServantPhase.Burst;
        return true;
    }

    private void QueueSkill(ServantSkillReason reason)
    {
        _skillReason = reason;
        Phase = ServantPhase.Skill;
    }

    private bool StillHasHit(ServantReading state) => _skillReason switch
    {
        ServantSkillReason.Rescue => true,
        ServantSkillReason.SearchLoss or ServantSkillReason.ProbeLoss => state.LostSince(_baseline),
        _ => state.GainedSince(_baseline)
    };

    private bool Gained(ServantReading current)
    {
        if (!current.GainedSince(_baseline)) return false;
        if (current.LastLargeGain > _baseline.LastLargeGain) _weaponAt = current.LastLargeGain;
        return true;
    }

    private void Main()
    {
        Phase = ServantPhase.Main;
        _mainSince = io.Now;
        io.Read(true);
    }

    private void FinishCollection()
    {
        _retry = Pending = false;
        Main();
    }

    private bool Charge(long until)
    {
        _baseline = io.Read(true);
        return _baseline.Bond.HasValue && Play(ServantScript.Charge, until);
    }

    private void Request(ServantCheckpoint reason, ServantPhase next)
    {
        _beforeCheck = io.Read();
        Checkpoint = reason;
        Phase = next;
    }

    private static bool HasActivity(ServantReading state, ServantReading baseline) =>
        state.ChangedAt > baseline.ChangedAt || state.ChangedSince(baseline);

    private bool StallCleared(ServantReading state) => state.Bond == null || HasActivity(state, _beforeCheck);

    // 只允许紧跟 attack 的 TXT check 消费一次。真正的结束判定仍由 BGI 执行。
    public bool PrepareCheck()
    {
        var reason = Checkpoint;
        Checkpoint = ServantCheckpoint.None;
        if (reason is ServantCheckpoint.None or ServantCheckpoint.Return || io.Interrupted || io.Returning)
            return false;
        if (reason == ServantCheckpoint.Stalled && StallCleared(io.Read()))
        {
            Main();
            return false;
        }
        if (_lastHeavy && !Play(options.Normal, long.MaxValue)) return false;
        var due = Math.Max(io.Now + options.BeforeCheckMs, _checkedAt + 1500);
        while (!io.Interrupted && !io.Returning)
        {
            var state = io.Read();
            if (Rescue(state)) return false;
            if (reason == ServantCheckpoint.Stalled && StallCleared(state))
            {
                Main();
                return false;
            }
            if (io.Now >= due)
            {
                _checkedAt = io.Now;
                return true;
            }
            io.Wait((int)Math.Clamp(due - io.Now, 1, 10));
        }
        return false;
    }

    private bool Play(ServantStep[] steps, long until, bool search = false)
    {
        var started = io.Now;
        long pressedAt = 0;
        var due = started;
        try
        {
            foreach (var step in steps)
            {
                if (Stop()) return false;
                if (step.Key != ServantKey.None)
                {
                    if (step.Down) _held.Add(step.Key);
                    io.Key(step.Key, step.Down);
                    if (!step.Down) _held.Remove(step.Key);
                    if (step.Key == ServantKey.Attack)
                    {
                        if (step.Down) pressedAt = io.Now;
                        else _lastHeavy = io.Now - pressedAt >= 350;
                    }
                }
                due += step.Delay;
                while (io.Now < due)
                {
                    if (Stop()) return false;
                    io.Wait((int)Math.Clamp(due - io.Now, 1, 10));
                }
            }
            if (io.Now == started) io.Wait(10);
            return true;
        }
        finally { Release(); }

        bool Stop()
        {
            if (io.Interrupted || io.Returning || io.Now >= until) return true;
            var current = io.Read();
            return Rescue(current) || (search && current.Bond.HasValue && HasActivity(current, _baseline));
        }
    }

    private void Release()
    {
        foreach (var key in _held) io.Key(key, false);
        _held.Clear();
    }
}
