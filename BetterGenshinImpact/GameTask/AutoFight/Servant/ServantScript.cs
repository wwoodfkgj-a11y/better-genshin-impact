using System;
using System.Collections.Generic;
using System.Globalization;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

internal enum ServantKey { None, Attack, W, A, S, D }
internal readonly record struct ServantStep(ServantKey Key, bool Down, int Delay = 0);

internal static class ServantScript
{
    public const string DefaultNormal = "mousedown,wait(0.01),mouseup,wait(0.3),keydown(w),wait(0.13),keyup(w),wait(0.05)";
    public const string DefaultSearch =
        "keydown(w),keydown(d),wait(0.15),mousedown,wait(0.45),keyup(w),keyup(d),mouseup,wait(0.1)," +
        "keydown(a),keydown(w),wait(0.15),mousedown,wait(0.45),keyup(a),keyup(w),mouseup,wait(0.1)," +
        "keydown(a),keydown(s),wait(0.15),mousedown,wait(0.45),keyup(a),keyup(s),mouseup,wait(0.1)," +
        "attack(0.2),wait(0.1),s(0.05),wait(0.1)," +
        "keydown(s),wait(0.1),mousedown,wait(0.45),keyup(s),mouseup,wait(0.1)," +
        "keydown(s),keydown(d),wait(0.15),mousedown,wait(0.45),keyup(s),keyup(d),mouseup,wait(0.1)," +
        "keydown(w),wait(0.15),mousedown,wait(0.45),keyup(w),mouseup,wait(0.1)";

    public static readonly ServantStep[] Charge = Parse("mousedown,wait(0.45),mouseup");

    public static ServantStep[] Load(string? script, string fallback, Action<string> warn)
    {
        try { return Parse(script ?? ""); }
        catch (FormatException e)
        {
            warn(e.Message);
            return Parse(fallback);
        }
    }

    internal static ServantStep[] Parse(string script)
    {
        var steps = new List<ServantStep>();
        var held = new HashSet<ServantKey>();
        foreach (var token in script.ToLowerInvariant().Split([',', '，', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (token is "mousedown" or "mouseup")
            {
                Change(ServantKey.Attack, token == "mousedown");
                continue;
            }

            var i = token.IndexOf('(');
            if (i <= 0 || !token.EndsWith(')')) throw new FormatException(token);
            var name = token[..i];
            var arg = token[(i + 1)..^1];
            if (name is "keydown" or "keyup")
            {
                Change(Direction(arg), name == "keydown");
                continue;
            }
            if (!double.TryParse(arg, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) ||
                !double.IsFinite(seconds) || seconds * 1000 > int.MaxValue)
                throw new FormatException(token);
            var ms = (int)Math.Round(seconds * 1000);
            if (name == "wait")
                steps.Add(new(ServantKey.None, false, ms));
            else if (name == "attack")
            {
                // 和 TXT 普攻一样每 200ms 点按一次，不把长 attack 变成重击。
                if (ms <= 0 || ms > 60000) throw new FormatException(token);
                for (; ms > 0; ms -= 200)
                {
                    Change(ServantKey.Attack, true, Math.Min(10, ms));
                    Change(ServantKey.Attack, false, Math.Max(0, Math.Min(200, ms) - 10));
                }
            }
            else
            {
                var key = Direction(name);
                Change(key, true, ms);
                Change(key, false);
            }
        }

        if (steps.Count == 0) throw new FormatException("脚本为空");
        if (held.Count != 0) throw new FormatException("存在未松开的按键");
        return steps.ToArray();

        void Change(ServantKey key, bool down, int delay = 0)
        {
            if (!(down ? held.Add(key) : held.Remove(key)))
                throw new FormatException($"按下和松开不匹配：{key}");
            steps.Add(new(key, down, delay));
        }
    }

    private static ServantKey Direction(string name) => name switch
    {
        "w" => ServantKey.W, "a" => ServantKey.A, "s" => ServantKey.S, "d" => ServantKey.D,
        _ => throw new FormatException(name)
    };
}
