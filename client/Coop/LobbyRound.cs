using System;
using System.Collections.Generic;
using System.Linq;

namespace SpireMultiplayerNet.Coop;

public readonly record struct LobbyMember(long Id, LobbySeat Seat);
public sealed record LobbySnapshot(long Room, int Round, int ScoreVersion, long Sender, IReadOnlyList<LobbyMember> Members);

// 每个房间代次、每位本地成员独立持有。席号可复用，成员身份不能随席号继承。
// 中途加入时由本机可信的共同快照提供初始轮次，收到的消息只能确认当前轮。
public sealed class LobbyRound(long room, long localMember, int initialRound = 1)
{
    private const int LegalOnlyVersion = 1;
    private const int MaxReorders = 2;
    private readonly HashSet<long> _confirmed = new();
    private LobbyMember[] _current = [];
    private LobbyArrangement? _first;
    private LobbySeat _local;
    private bool _issued;

    public LobbySnapshot? Snapshot { get; private set; }
    public LobbyCharacter? Suggestion { get; private set; }
    public bool LocalOnly { get; private set; } = initialRound is < 1 or > MaxReorders + 1;

    // 允许重复职业，故本席仍合法且全席存在可行向量就兼容，无需更换原提示。
    public bool Compatible => Suggestion != null && _first != null;

    // 仅接收本机可信事实。建议不写回观察，消息也不能改变本席授权或合法集。
    public void Observe(IReadOnlyList<LobbyMember> members)
    {
        LobbyMember[] next = Freeze(members);
        if (Same(_current, next) && next.Length != 0) return;
        bool reorder = !LocalOnly && Snapshot != null && Changed(next);
        bool permissions = !_current.Select(m => m.Seat.Authorized).SequenceEqual(next.Select(m => m.Seat.Authorized));
        _current = next;
        bool unique = next.Select(m => m.Id).Distinct().Count() == next.Length &&
            next.Select(m => m.Seat.Seat).Distinct().Count() == next.Length;
        _local = unique ? next.FirstOrDefault(m => m.Id == localMember).Seat : default;
        _first = unique ? Lobby.Enumerate(next.Select(m => m.Seat).ToArray()).FirstOrDefault() : null;
        if (!CanSuggest() || Suggestion is { } old && !_local.Allowed!.Contains(old)) Suggestion = null;

        if (LocalOnly || _first == null || !next.Any(m => m.Id == localMember) ||
            reorder && Snapshot!.Round > MaxReorders)
        {
            UseLocal();
            return;
        }

        // 接受和确认仅改变当前事实，保留轮初冻结快照，让在途的相同消息仍能确认。
        if (Snapshot != null && !reorder && !permissions) return;
        if (reorder)
        {
            Suggestion = null;
            _issued = false;
        }
        int round = Snapshot == null ? initialRound : Snapshot.Round + (reorder ? 1 : 0);
        Snapshot = new(room, round, LegalOnlyVersion, localMember, Array.AsReadOnly(next));
        _confirmed.Clear();
        _confirmed.Add(localMember);
    }

    public void Receive(LobbySnapshot message)
    {
        if (LocalOnly) return;
        if (Snapshot == null || message.Room != room || message.Round != Snapshot.Round ||
            message.ScoreVersion != LegalOnlyVersion || !Snapshot.Members.Any(m => m.Id == message.Sender) ||
            !Same(Snapshot.Members, Freeze(message.Members)))
        {
            UseLocal();
            return;
        }
        if (_confirmed.Add(message.Sender) && _confirmed.Count == Snapshot.Members.Count)
            Publish(_first!.Seats.Single(s => s.Seat == _local.Seat).Suggestion);
    }

    // 未建立共同快照、成员缺席或超时由调用方直接通知。降级后迟到消息不能重启协商。
    public void UseLocal()
    {
        LocalOnly = true;
        Snapshot = null;
        if (CanSuggest()) Publish(_local.Allowed!.Min());
    }

    private void Publish(LobbyCharacter? choice)
    {
        if (_issued || choice == null) return;
        Suggestion = choice;
        _issued = true;
    }

    private bool CanSuggest() => _local.Authorized && !_local.Locked && _local.Selected == null &&
        _local.Seat is >= 0 and <= 3 && _local.Allowed is { Count: > 0 } && _local.Allowed.All(Enum.IsDefined);

    private bool Changed(LobbyMember[] next)
    {
        if (_current.Length != next.Length) return true;
        for (int i = 0; i < next.Length; i++)
        {
            LobbySeat before = _current[i].Seat, after = next[i].Seat;
            if (_current[i].Id != next[i].Id || before.Seat != after.Seat) return true;
            if (after.Selected != before.Selected)
            {
                if (after.Selected == null || after.Selected != _first!.Seats[i].Suggestion) return true;
                continue;
            }
            if (after.Selected == null && !SameAllowed(before, after)) return true;
        }
        return false;
    }

    private static LobbyMember[] Freeze(IReadOnlyList<LobbyMember> members) =>
        members.OrderBy(m => m.Seat.Seat).Select(m => m with
        {
            Seat = m.Seat with
            {
                Allowed = m.Seat.Allowed == null ? null : Array.AsReadOnly(m.Seat.Allowed.Distinct().Order().ToArray())
            }
        }).ToArray();

    private static bool Same(IReadOnlyList<LobbyMember> left, IReadOnlyList<LobbyMember> right)
    {
        if (left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
        {
            LobbySeat a = left[i].Seat, b = right[i].Seat;
            if (left[i].Id != right[i].Id || a with { Allowed = b.Allowed } != b || !SameAllowed(a, b)) return false;
        }
        return true;
    }

    private static bool SameAllowed(LobbySeat a, LobbySeat b) =>
        a.Allowed == null ? b.Allowed == null : b.Allowed != null && a.Allowed.SequenceEqual(b.Allowed);
}
