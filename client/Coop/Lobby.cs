using System;
using System.Collections.Generic;
using System.Linq;

namespace SpireMultiplayerNet.Coop;

// 数值顺序与 py/spire/vocab.py 的 CHARACTERS 一致，只用于稳定排序。
public enum LobbyCharacter { Defect = 1, Fool, Ironclad, Necrobinder, Regent, Silent }

// Selected 仅表示可确认的人工选择，包含尚未锁定的手选。Allowed 是该席当前可选的职业。
public readonly record struct LobbySeat(int Seat, bool Authorized, IReadOnlyList<LobbyCharacter>? Allowed,
    LobbyCharacter? Selected = null, bool Locked = false);

// 事实与建议分开，未授权且未选择的真人两项都为空。
public readonly record struct LobbyPick(int Seat, LobbyCharacter? Selected, LobbyCharacter? Suggestion);

public sealed record LobbyArrangement(IReadOnlyList<LobbyPick> Seats)
{
    public string Basis => "合法并列，无胜率依据";
}

public static class Lobby
{
    public static IReadOnlyList<LobbyArrangement> Enumerate(IReadOnlyList<LobbySeat>? seats)
    {
        if (seats == null || seats.Count is < 2 or > 4) return [];

        LobbySeat[] ordered = seats.OrderBy(s => s.Seat).ToArray();
        LobbyPick[][] choices = new LobbyPick[ordered.Length][];
        for (int i = 0; i < ordered.Length; i++)
        {
            LobbySeat seat = ordered[i];
            if (seat.Seat is < 0 or > 3 || i > 0 && ordered[i - 1].Seat == seat.Seat) return [];
            choices[i] = Choices(seat);
            if (choices[i].Length == 0) return [];
        }

        // 每席独立选择，允许重复职业。按稳定席序展开，最多 6⁴ 组。
        List<LobbyArrangement> results = new();
        LobbyPick[] current = new LobbyPick[ordered.Length];
        Expand(0);
        return results.AsReadOnly();

        void Expand(int index)
        {
            if (index == current.Length)
            {
                results.Add(new(Array.AsReadOnly(current.ToArray())));
                return;
            }

            foreach (LobbyPick pick in choices[index])
            {
                current[index] = pick;
                Expand(index + 1);
            }
        }
    }

    private static LobbyPick[] Choices(LobbySeat seat)
    {
        // 已选职业即使从待选集合消失也保留事实，不替换为建议。
        if (seat.Selected is LobbyCharacter selected)
        {
            if (!Enum.IsDefined(selected)) return [];
            return [new(seat.Seat, selected, null)];
        }
        if (seat.Locked) return [];
        if (!seat.Authorized) return [new(seat.Seat, null, null)];
        if (seat.Allowed == null) return [];

        SortedSet<LobbyCharacter> legal = new();
        foreach (LobbyCharacter character in seat.Allowed)
        {
            if (!Enum.IsDefined(character)) return [];
            legal.Add(character);
        }
        return legal.Select(character => new LobbyPick(seat.Seat, null, character)).ToArray();
    }
}
