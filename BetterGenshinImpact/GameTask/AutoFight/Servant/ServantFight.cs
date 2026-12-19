using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using BetterGenshinImpact.GameTask.Common;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

internal sealed class ServantFight : IServantCombatIO, IDisposable
{
    private const string Name = "阿蕾奇诺";
    private readonly Avatar _avatar;
    private readonly ServantMonitor _monitor;
    private readonly ServantCombat _combat;
    private readonly Func<bool> _blocked;
    private readonly CancellationTokenSource _stop;
    private readonly object _actions = new();
    private Task? _worker;
    private bool _moved;

    public static ServantFight? Create(AutoFightParam param, CombatScenes team, List<CombatCommand> commands,
        CancellationToken ct, Func<bool> blocked)
    {
        var config = param.ServantConfig;
        if (!config.ServantAutoEnabled || !param.FightFinishDetectEnabled ||
            team.SelectAvatar(Name) is not { } avatar ||
            !commands.Zip(commands.Skip(1)).Any(pair => IsCheck(pair.Second, pair.First)))
            return null;
        var options = new ServantOptions(
            ServantScript.Load(config.ServantSearchScript, ServantScript.DefaultSearch, e =>
                TaskControl.Logger.LogWarning("仆人索敌脚本错误，使用默认动作：{Error}", e)),
            ServantScript.Load(config.ServantNormalScript, ServantScript.DefaultNormal, e =>
                TaskControl.Logger.LogWarning("仆人普攻脚本错误，使用默认动作：{Error}", e)),
            Math.Clamp(config.ServantCollectPercent, 1, 200), Math.Max(0, config.ServantResetSeconds),
            (int)Math.Round(Math.Clamp(config.ServantBeforeCheckSeconds, 0, int.MaxValue / 1000d) * 1000));
        return new(avatar, options, ct, blocked);
    }

    private ServantFight(Avatar avatar, ServantOptions options, CancellationToken ct, Func<bool> blocked)
    {
        _avatar = avatar;
        _monitor = new(avatar);
        _combat = new(this, options);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _blocked = blocked;
    }

    private static bool IsAttack(CombatCommand command) => command.Name == Name &&
        command.Method == Method.Attack && command.Args is [var seconds] && CombatCommand.ParseSeconds(seconds) > 0;

    public static bool IsCheck(CombatCommand command, CombatCommand previous) =>
        command.Name == Name && command.Method == Method.Check && IsAttack(previous);

    // 与原版红血门控独立。特化内部的重置 Q 不经过 TXT Q 门控。
    public static bool IsExplicitBurst(CombatCommand command) => command.Name == Name &&
        (command.Method == Method.Burst || (command.Method == Method.KeyPress &&
            command.Args is [var key] && key.Equals("q", StringComparison.OrdinalIgnoreCase)));

    public static void ExecuteRedOnly(CombatCommand command, CombatScenes team, CombatCommand previous)
    {
        if (command.ResolveAvatar(team, previous) is not { } avatar) return;
        using var image = TaskControl.CaptureToRectArea();
        if (CombatHealthDetector.IsRedBlood(image)) command.Execute(avatar);
    }

    public void Attack(CombatCommand command)
    {
        TaskControl.TrySuspend(_stop.Token);
        while (Returning && !Blocked) Wait(20);
        if (Blocked || !_avatar.TrySwitch(15)) return;
        if (_monitor.OtherAvatar) Wait(50);
        lock (_actions)
        {
            if (Returning || Interrupted) return;
            _worker ??= Task.Run(() => _monitor.Run(_stop.Token));
            if (_moved)
            {
                _combat.Returned();
                _moved = false;
            }
            var duration = TimeSpan.FromSeconds(CombatCommand.ParseSeconds(command.Args![0]));
            _combat.Attack((int)duration.TotalMilliseconds);
            TaskControl.Logger.LogDebug("仆人特化：检查点 {Reason}，续接 {Phase}", _combat.Checkpoint, _combat.Phase);
        }
    }

    public bool PrepareCheck()
    {
        lock (_actions) return !_moved && _combat.PrepareCheck();
    }

    // 回点线程先置 IsReturningToFightPoint，再等当前动作松键，避免把寻路按下的 W 误松开。
    public void BeforeReturn()
    {
        lock (_actions) _moved = true;
    }

    public long Now => Environment.TickCount64;
    public bool Returning => AutoFightTask.IsReturningToFightPoint;
    private bool Blocked => _stop.IsCancellationRequested || AutoFightTask.FightEndTotoly || _blocked();
    public bool Interrupted => Blocked || _monitor.OtherAvatar || RunnerContext.Instance.IsSuspend || TaskControl.IsSuspendedByNetwork;
    public bool FastSampling { set => _monitor.Fast = value; }
    public ServantReading Read(bool trackFromHere = false) => _monitor.Read(trackFromHere);
    public void ResetBaseline() => _monitor.Reset();
    public void Wait(int ms) => TaskControl.Sleep(ms, _stop.Token);
    public void Skill(ServantSkillReason reason, double? baseline, double? current)
    {
        var trigger = reason switch
        {
            ServantSkillReason.SearchGain => "索敌增契",
            ServantSkillReason.SearchLoss => "索敌减契后检查续接",
            ServantSkillReason.ProbeGain => "战技就绪探测增契",
            ServantSkillReason.ProbeLoss => "战技就绪探测补普攻后减契",
            ServantSkillReason.BurstGain => "Q 后重击增契",
            ServantSkillReason.Rescue => "红血保命",
            _ => throw new ArgumentOutOfRangeException(nameof(reason))
        };
        InputHub.Foreground.SimulateAction(GIActions.ElementalSkill);
        TaskControl.Logger.LogInformation("仆人特化：{Reason}，已按 E，契量基准 {Baseline:F1}% → 当前 {Current:F1}%",
            trigger, baseline, current);
    }
    public void Burst() => InputHub.Foreground.SimulateAction(GIActions.ElementalBurst);

    public void Key(ServantKey key, bool down)
    {
        var action = key switch
        {
            ServantKey.Attack => GIActions.NormalAttack,
            ServantKey.W => GIActions.MoveForward,
            ServantKey.A => GIActions.MoveLeft,
            ServantKey.S => GIActions.MoveBackward,
            ServantKey.D => GIActions.MoveRight,
            _ => throw new ArgumentOutOfRangeException(nameof(key))
        };
        InputHub.Foreground.SimulateAction(action, down ? KeyType.KeyDown : KeyType.KeyUp);
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _worker?.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally { _stop.Dispose(); }
    }
}
