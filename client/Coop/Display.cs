using System;

namespace SpireMultiplayerNet.Coop;

public enum DisplayAttemptStatus
{
    Unknown,
    Pending
}

/// <summary>对用户明确选择的一张牌管理一次、限时的原生悬停展示。</summary>
public sealed class DisplayAttempt
{
    private Guid _runId;
    private int _localSeat = -1;
    private int _cardId = -1;
    private long _deadline;
    private bool _active;

    public DisplayAttemptStatus Status { get; private set; } = DisplayAttemptStatus.Unknown;
    public int? CardId => _active ? _cardId : null;
    public bool IsActive => _active;

    public bool TryBegin(
        Guid runId,
        int localSeat,
        int cardId,
        bool consent,
        long nowMilliseconds,
        long durationMilliseconds)
    {
        if (runId == Guid.Empty || localSeat < 0 || cardId < 2)
            throw new ArgumentOutOfRangeException(nameof(cardId));
        if (durationMilliseconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(durationMilliseconds));
        if (!consent || _active)
            return false;

        _runId = runId;
        _localSeat = localSeat;
        _cardId = cardId;
        _deadline = checked(nowMilliseconds + durationMilliseconds);
        _active = true;
        Status = DisplayAttemptStatus.Pending;
        return true;
    }

    public bool Tick(
        Guid runId,
        int localSeat,
        bool selectedCardStillVisible,
        bool windowFocused,
        long nowMilliseconds)
    {
        if (!_active)
            return false;
        if (runId == _runId && localSeat == _localSeat &&
            selectedCardStillVisible && windowFocused && nowMilliseconds < _deadline)
            return true;

        Finish();
        return false;
    }

    public void Cancel() => Finish();

    private void Finish()
    {
        _active = false;
        _cardId = -1;
        _localSeat = -1;
        _runId = Guid.Empty;
        Status = DisplayAttemptStatus.Unknown;
    }
}
