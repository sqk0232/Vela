using System.Globalization;
using Vela.Core;

namespace Vela.AwAUI.Models;

/// <summary>用户编辑中的策略文字, 不随后台刷新覆盖.</summary>
internal sealed class PolicyDraft
{
    internal string MinSamples = "";
    internal string MaxAgeSeconds = "";
    internal string SwitchMargin = "";
    internal string Confirmations = "";
    internal string IntervalMs = "";
    internal bool Initialized;
    internal bool Dirty;
    internal bool Conflict;
    internal RoutePolicy? Baseline;

    /// <summary>从已生效策略初始化或显式重置草稿.</summary>
    internal void Load(RoutePolicy policy)
    {
        MinSamples = policy.MinSamples.ToString(CultureInfo.InvariantCulture);
        MaxAgeSeconds = policy.MaxAgeSeconds.ToString(CultureInfo.InvariantCulture);
        SwitchMargin = policy.SwitchMargin.ToString(CultureInfo.InvariantCulture);
        Confirmations = policy.Confirmations.ToString(CultureInfo.InvariantCulture);
        IntervalMs = policy.IntervalMs.ToString(CultureInfo.InvariantCulture);
        Initialized = true;
        Dirty = false;
        Conflict = false;
        Baseline = policy;
    }

    /// <summary>无编辑时跟随后台; 有草稿时检测外部变更并保留输入.</summary>
    internal void Observe(RoutePolicy policy)
    {
        if (!Dirty)
            Load(policy);
        else
            Conflict = policy != Baseline;
    }

    /// <summary>解析完整草稿并执行共享策略校验.</summary>
    internal RoutePolicy Parse()
    {
        if (
            !int.TryParse(MinSamples, out var samples)
            || !int.TryParse(MaxAgeSeconds, out var age)
            || !double.TryParse(
                SwitchMargin,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var margin
            )
            || !int.TryParse(Confirmations, out var confirmations)
            || !int.TryParse(IntervalMs, out var interval)
        )
            throw new ArgumentException("请输入有效数字, 分差使用小数点.");
        var policy = new RoutePolicy(samples, age, margin, confirmations, interval);
        policy.Validate();
        return policy;
    }
}
