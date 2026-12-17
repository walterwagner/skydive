namespace Skydive.Core.Safety;

public enum MonitorDecision
{
    None,
    ClearDrawings,
    UserTakeover,
    KillAll
}

/// <summary>
/// Arbitrates Esc x2 emergency stop (within 1.0 s in ALL modes), single-Esc drawing clear,
/// and user mouse/keyboard takeover in Drive/Dry-run modes.
/// </summary>
public sealed class KillSwitch
{
    public const double DoubleEscapeWindowSeconds = 1.0;
    public const double MoveBurstWindowSeconds = 0.25;
    public const int MoveBurstThreshold = 3;

    private readonly object _lock = new();
    private double? _lastEscTime;
    private readonly Queue<double> _recentMoves = new();

    public nuint OwnEventTag { get; }

    public KillSwitch(nuint ownEventTag)
    {
        OwnEventTag = ownEventTag;
    }

    public MonitorDecision OnKeyDown(int vkCode, nuint extraInfo, double nowSeconds, AgentMode mode, bool agentBusy)
    {
        if (extraInfo != 0 && extraInfo == OwnEventTag)
            return MonitorDecision.None;

        lock (_lock)
        {
            const int VkEscape = 0x1B;
            if (vkCode == VkEscape)
            {
                if (_lastEscTime is { } prev && (nowSeconds - prev) <= DoubleEscapeWindowSeconds)
                {
                    _lastEscTime = null;
                    return MonitorDecision.KillAll;
                }
                _lastEscTime = nowSeconds;
                return MonitorDecision.ClearDrawings;
            }

            if (agentBusy && mode.AllowsUserTakeover())
                return MonitorDecision.UserTakeover;

            return MonitorDecision.None;
        }
    }

    public MonitorDecision OnMouseEvent(bool isButtonOrWheel, nuint extraInfo, double nowSeconds, AgentMode mode, bool agentBusy)
    {
        if (extraInfo != 0 && extraInfo == OwnEventTag)
            return MonitorDecision.None;

        if (!agentBusy || !mode.AllowsUserTakeover())
            return MonitorDecision.None;

        lock (_lock)
        {
            if (isButtonOrWheel)
                return MonitorDecision.UserTakeover;

            _recentMoves.Enqueue(nowSeconds);
            while (_recentMoves.Count > 0 && (nowSeconds - _recentMoves.Peek()) > MoveBurstWindowSeconds)
                _recentMoves.Dequeue();

            if (_recentMoves.Count >= MoveBurstThreshold)
            {
                _recentMoves.Clear();
                return MonitorDecision.UserTakeover;
            }
            return MonitorDecision.None;
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _lastEscTime = null;
            _recentMoves.Clear();
        }
    }
}
