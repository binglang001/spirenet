using System;
using System.Collections.Generic;
using System.Linq;

namespace SpireMultiplayerNet.Coop;

public enum MemorySource
{
    PublicDeck,
    NativeHover,
    TeammateStatement,
    Inference
}

public enum CardTransition
{
    Played,
    Discarded,
    Exhausted,
    UnknownDiscard
}

public readonly record struct CardInstance(long Value);
public readonly record struct DeckCard(int CardId, int Count);
public readonly record struct MemoryRevision(Guid RunId, int Seat, int CombatId, int Turn, long Value);
public readonly record struct CardFact(int CardId, int Count, MemorySource Source, MemoryRevision Revision);
public readonly record struct CardStatement(int CardId, int? Count, MemoryRevision Revision);
public readonly record struct InferredCard(int CardId, string Reason, int Confidence);

/// <summary>把公开卡组、确认看见的手牌与推断分开保存，不由卡组补全手牌。</summary>
public sealed class TeammateMemory
{
    private readonly Dictionary<int, int> _deck = new();
    private readonly Dictionary<int, HashSet<CardInstance>> _identified = new();
    private readonly Dictionary<int, int> _anonymousSeenTurn = new();
    private readonly List<CardStatement> _statements = new();
    private readonly List<InferredCard> _inferences = new();
    private Guid _runId;
    private int _seat = -1;
    private int _combat = -1;
    private int _turn = -1;
    private long _revision;

    public void BeginRun(Guid runId, int teammateSeat, IEnumerable<DeckCard> publicDeck)
    {
        if (runId == Guid.Empty || teammateSeat < 0)
            throw new ArgumentOutOfRangeException(nameof(teammateSeat));
        ArgumentNullException.ThrowIfNull(publicDeck);
        Dictionary<int, int> deck = new();
        foreach (DeckCard card in publicDeck)
        {
            if (card.CardId < 0 || card.Count < 0)
                throw new ArgumentOutOfRangeException(nameof(publicDeck));
            deck[card.CardId] = checked(deck.GetValueOrDefault(card.CardId) + card.Count);
        }

        Clear();
        _runId = runId;
        _seat = teammateSeat;
        foreach ((int id, int count) in deck)
            _deck.Add(id, count);
    }

    public void BeginCombat(Guid runId, int teammateSeat, int combatId, int turn)
    {
        RequireOwner(runId, teammateSeat);
        if (combatId < 0 || turn < 0)
            throw new ArgumentOutOfRangeException(nameof(combatId));
        _identified.Clear();
        _anonymousSeenTurn.Clear();
        _statements.Clear();
        _inferences.Clear();
        _combat = combatId;
        _turn = turn;
        _revision++;
    }

    public void AdvanceTurn(Guid runId, int teammateSeat, int combatId, int turn)
    {
        RequireCombat(runId, teammateSeat, combatId);
        if (turn <= _turn)
            throw new ArgumentOutOfRangeException(nameof(turn));
        // 看见的牌只在其观察回合内确定。跨回合前未由原生事件确认的牌回到未知。
        _identified.Clear();
        _anonymousSeenTurn.Clear();
        _statements.Clear();
        _inferences.Clear();
        _turn = turn;
        _revision++;
    }

    public void ObserveHover(
        Guid runId,
        int teammateSeat,
        int combatId,
        int turn,
        int cardId,
        CardInstance? instance)
    {
        RequireCurrent(runId, teammateSeat, combatId, turn);
        if (cardId < 0 || instance is { Value: <= 0 })
            throw new ArgumentOutOfRangeException(nameof(cardId));
        if (instance is CardInstance identified)
        {
            if (!_identified.TryGetValue(cardId, out HashSet<CardInstance>? cards))
            {
                cards = new HashSet<CardInstance>();
                _identified.Add(cardId, cards);
            }
            cards.Add(identified);
        }
        else
        {
            // 无稳定实体身份时，重复悬停不能证明出现了另一张同名牌。
            _anonymousSeenTurn[cardId] = turn;
        }
        _revision++;
    }

    public void TransitionCard(
        Guid runId,
        int teammateSeat,
        int combatId,
        int turn,
        int cardId,
        CardInstance? instance,
        CardTransition transition)
    {
        RequireCurrent(runId, teammateSeat, combatId, turn);
        if (cardId < 0)
            throw new ArgumentOutOfRangeException(nameof(cardId));
        if (transition == CardTransition.UnknownDiscard)
        {
            // 未知弃牌不指派给某一张牌，也不从卡组数量推算手牌变化。
            return;
        }

        if (instance is CardInstance identified &&
            _identified.TryGetValue(cardId, out HashSet<CardInstance>? cards))
        {
            cards.Remove(identified);
            if (cards.Count == 0)
                _identified.Remove(cardId);
        }
        else
        {
            // 未知实例的离手事件可能对应任意一张同名牌，撤销该牌种全部旧观察以保持下界。
            _identified.Remove(cardId);
            _anonymousSeenTurn.Remove(cardId);
        }
        _revision++;
    }

    public void ClearNativeHover(Guid runId, int teammateSeat, int combatId, int turn, int cardId)
    {
        RequireCurrent(runId, teammateSeat, combatId, turn);
        if (cardId < 0)
            throw new ArgumentOutOfRangeException(nameof(cardId));
        bool identified = _identified.Remove(cardId);
        bool anonymous = _anonymousSeenTurn.Remove(cardId);
        if (identified || anonymous)
            _revision++;
    }

    public void RecordTeammateStatement(
        Guid runId, int teammateSeat, int combatId, int turn, int cardId, int? count)
    {
        RequireCurrent(runId, teammateSeat, combatId, turn);
        if (cardId < 0 || count is < 0)
            throw new ArgumentOutOfRangeException(nameof(count));
        _statements.Add(new CardStatement(cardId, count,
            new MemoryRevision(_runId, _seat, _combat, _turn, ++_revision)));
    }

    public void AddInference(
        Guid runId, int teammateSeat, int combatId, int turn, int cardId, string reason, int confidence)
    {
        RequireCurrent(runId, teammateSeat, combatId, turn);
        if (cardId < 0 || string.IsNullOrWhiteSpace(reason) || confidence is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(confidence));
        _inferences.Add(new InferredCard(cardId, reason, confidence));
        _revision++;
    }

    public IReadOnlyList<DeckCard> PublicDeck()
    {
        return _deck.OrderBy(entry => entry.Key)
            .Select(entry => new DeckCard(entry.Key, entry.Value)).ToArray();
    }

    public IReadOnlyList<CardFact> ConfirmedHand()
    {
        List<CardFact> result = new();
        foreach ((int cardId, HashSet<CardInstance> cards) in _identified)
        {
            int anonymous = _anonymousSeenTurn.ContainsKey(cardId) ? 1 : 0;
            result.Add(new CardFact(cardId, Math.Max(cards.Count, anonymous), MemorySource.NativeHover,
                new MemoryRevision(_runId, _seat, _combat, _turn, _revision)));
        }
        foreach ((int cardId, int seenTurn) in _anonymousSeenTurn)
        {
            if (!_identified.ContainsKey(cardId))
                result.Add(new CardFact(cardId, 1, MemorySource.NativeHover,
                    new MemoryRevision(_runId, _seat, _combat, seenTurn, _revision)));
        }
        return result.OrderBy(fact => fact.CardId).ToArray();
    }

    public IReadOnlyList<InferredCard> Inferences() => _inferences.ToArray();
    public IReadOnlyList<CardStatement> TeammateStatements() => _statements.ToArray();

    public void Clear()
    {
        _deck.Clear();
        _identified.Clear();
        _anonymousSeenTurn.Clear();
        _statements.Clear();
        _inferences.Clear();
        _runId = Guid.Empty;
        _seat = _combat = _turn = -1;
        _revision = 0;
    }

    private void RequireOwner(Guid runId, int seat)
    {
        if (runId == Guid.Empty || runId != _runId || seat != _seat)
            throw new InvalidOperationException("观察不属于当前对局或席位");
    }

    private void RequireCombat(Guid runId, int seat, int combatId)
    {
        RequireOwner(runId, seat);
        if (combatId < 0 || combatId != _combat)
            throw new InvalidOperationException("观察不属于当前战斗");
    }

    private void RequireCurrent(Guid runId, int seat, int combatId, int turn)
    {
        RequireCombat(runId, seat, combatId);
        if (turn != _turn)
            throw new InvalidOperationException("观察已过期");
    }
}
