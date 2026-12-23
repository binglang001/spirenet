using System;
using System.Collections.Generic;

namespace SpireMultiplayerNet.Coop;

public enum PublicPotionKind { Unknown, Strength }

// 仅纳入公开可核实的库存，以持有席索引。换槽、消耗或库存变化均更新该席修订。
public readonly record struct PublicPotion(PublicPotionKind Kind, long Revision, IReadOnlySet<int> Targets);
public readonly record struct PotionCommitment(int Holder, Guid RequestId, int? Requester = null);
public readonly record struct StrengthNeed(long Revision, bool Resolved, PotionCommitment? Confirmed = null);

// 来自本机独立的使用结算，关联使用前的库存、需求及结算时的本机观察修订。
public readonly record struct StrengthSettlement(int Holder, int Target, long Inventory, long Need, long Revision);
public readonly record struct LocalDrawPile(int Owner, int Remaining, bool Verified);

public sealed record ResourceView
{
    public IReadOnlyDictionary<int, PublicPotion>? Inventory { get; init; }
    public IReadOnlyDictionary<int, StrengthNeed>? NeedsByTarget { get; init; }
    public IReadOnlySet<int>? LocalStrengthTargets { get; init; }
    public StrengthSettlement? Settled { get; init; }
    public LocalDrawPile? LocalPile { get; init; }

    internal ResourceStamp? Strength(int holder, int target, bool localHolder, Guid id, int requester)
    {
        if (Inventory == null || !Inventory.TryGetValue(holder, out var potion) ||
            potion.Kind != PublicPotionKind.Strength || potion.Revision < 0 || potion.Targets?.Contains(target) != true ||
            localHolder && LocalStrengthTargets?.Contains(target) != true ||
            NeedsByTarget == null || !NeedsByTarget.TryGetValue(target, out var need) || need.Revision < 0 || need.Resolved ||
            Settled is { } used && (used.Target == target && used.Need == need.Revision ||
                used.Holder == holder && used.Inventory == potion.Revision) ||
            need.Confirmed is { } claim && (id == Guid.Empty || claim != new PotionCommitment(holder, id, requester)))
            return null;
        return new(potion.Revision, need.Revision, need.Confirmed.HasValue);
    }
}

// 只保存本席修订，不缓存合法动作集合、库存原文或牌堆内容。
internal readonly record struct ResourceStamp(long Inventory = 0, long Need = 0, bool Confirmed = false)
{
    public bool StillValid(ResourceStamp current) =>
        Inventory == current.Inventory && Need == current.Need && (!Confirmed || current.Confirmed);
}
