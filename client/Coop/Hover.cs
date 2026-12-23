using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
namespace SpireMultiplayerNet.Coop;

/// <summary>维护当前可见悬浮信号；移开鼠标不撤销已确认的本回合事实。</summary>
public sealed class HoverMemoryBridge
{
    private readonly Dictionary<int, VisibleSignal> _visible = new();
    private sealed record VisibleSignal(
        ulong Owner, int CardId, Guid RunId, int CombatId, int Turn, TeammateMemory Memory);

    public bool ObserveVisible(
        TeammateMemory memory,
        Guid runId,
        int seat,
        int combatId,
        int turn,
        ulong ownerNetId,
        int cardId)
    {
        ArgumentNullException.ThrowIfNull(memory);
        if (ownerNetId == 0 || cardId < 2)
            throw new ArgumentOutOfRangeException(nameof(ownerNetId));
        if (_visible.TryGetValue(seat, out VisibleSignal? current) &&
            current.Owner == ownerNetId && current.CardId == cardId &&
            current.RunId == runId && current.CombatId == combatId && current.Turn == turn)
            return false;

        ClearFact(seat, current, runId, combatId, turn, memory);
        memory.ObserveHover(runId, seat, combatId, turn, cardId, instance: null);
        _visible[seat] = new VisibleSignal(ownerNetId, cardId, runId, combatId, turn, memory);
        return true;
    }

    public bool ClearVisible(
        int seat, ulong ownerNetId, Guid runId, int combatId, int turn, TeammateMemory memory)
    {
        if (!_visible.TryGetValue(seat, out VisibleSignal? current) || current.Owner != ownerNetId)
            return false;
        _visible.Remove(seat);
        ClearFact(seat, current, runId, combatId, turn, memory);
        return true;
    }

    public void ClearAll() => _visible.Clear();

    private static void ClearFact(
        int seat, VisibleSignal? current, Guid runId, int combatId, int turn, TeammateMemory memory)
    {
        if (current is not null && current.RunId == runId && current.CombatId == combatId &&
            current.Turn == turn && ReferenceEquals(current.Memory, memory))
            memory.ClearNativeHover(runId, seat, combatId, turn, current.CardId);
    }
}

/// <summary>从锁定词表将原生卡牌条目映射为策略词表 ID，未知条目拒收。</summary>
public sealed class CardIdLookup
{
    public const uint ExpectedVocabHash = 0xD47C2735;
    private const string ExpectedFileSha256 = "7D4576E4FA4C76862D5D07BCEEC4A38BAD18D8955BEB120185E01D0D194E2DA5";
    private const string ExpectedSts2Sha256 = "395DC11003EA6ABED934D9CE13CEC62C151715B30399A0D7805978A4E3BDBBF0";
    private readonly Dictionary<string, int> _ids;

    private CardIdLookup(Dictionary<string, int> ids) => _ids = ids;
    public uint Hash => ExpectedVocabHash;

    public static CardIdLookup Load(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using MemoryStream content = new();
        stream.CopyTo(content);
        byte[] bytes = content.ToArray();
        string fileHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        if (!string.Equals(fileHash, ExpectedFileSha256, StringComparison.Ordinal))
            throw new InvalidDataException("词表文件摘要不匹配");
        using JsonDocument document = JsonDocument.Parse(bytes);
        JsonElement root = document.RootElement;
        if (root.GetProperty("game_version").GetString() != "v0.115.0" ||
            root.GetProperty("schema").GetInt32() != 1 ||
            root.GetProperty("vocab_version").GetInt32() != 5 ||
            !string.Equals(root.GetProperty("sts2_sha256").GetString(), ExpectedSts2Sha256,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("词表游戏版本不匹配");
        JsonElement entries = root.GetProperty("categories").GetProperty("card").GetProperty("entries");
        Dictionary<string, int> ids = new(StringComparer.Ordinal);
        int index = 0;
        foreach (JsonElement entry in entries.EnumerateArray())
        {
            string name = entry.GetString() ?? throw new InvalidDataException("词表卡牌条目无效");
            if (!ids.TryAdd(name, index++))
                throw new InvalidDataException("词表卡牌条目重复");
        }
        return new CardIdLookup(ids);
    }
    public bool TryGet(string entry, out int cardId) =>
        _ids.TryGetValue(entry, out cardId) && cardId >= 2;
}
