using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SpireMultiplayerNet.Coop;

/// <summary>仅处理受控回环的建议帧，身份、许可、时效及局面由接收会话核验。</summary>
public static class AdviceWire
{
    private const int MaxFrameBytes = 4096;

    public static void Write(Stream stream, AdvicePacket packet)
    {
        if (!Valid(packet)) throw new InvalidDataException("建议消息无效");
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(packet);
        if (body.Length > MaxFrameBytes) throw new InvalidDataException("建议帧过长");
        // 即使值对象日后新增属性，也不能未经许可带出新字段。
        using var document = JsonDocument.Parse(body);
        if (!Shape(document.RootElement)) throw new InvalidDataException("建议字段不匹配");
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, body.Length);
        stream.Write(length);
        stream.Write(body);
    }

    /// <summary>无效或截断返回空。帧长错误时无法定位下一帧，调用方应停止使用该流。</summary>
    public static AdvicePacket? Read(Stream stream)
    {
        byte[] body;
        try
        {
            Span<byte> length = stackalloc byte[4];
            stream.ReadExactly(length);
            int size = BinaryPrimitives.ReadInt32BigEndian(length);
            if (size is <= 0 or > MaxFrameBytes) return null;
            body = new byte[size];
            stream.ReadExactly(body);
        }
        catch (EndOfStreamException) { return null; }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (!Shape(document.RootElement)) return null;
            var packet = document.RootElement.Deserialize<AdvicePacket>();
            return Valid(packet) ? packet : null;
        }
        catch (JsonException) { return null; }
        // 非法 Unicode 转义可能在读取属性名时才被发现。
        catch (InvalidOperationException) { return null; }
    }

    // 同时要求字段总数相等且每个必需键都存在，防止重复键覆盖或挤掉缺失键。
    private static bool Fields(JsonElement value, params string[] names) =>
        value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Count() == names.Length &&
        names.All(name => value.TryGetProperty(name, out _));

    private static bool Shape(JsonElement root)
    {
        if (!Fields(root, "Envelope", "Payload")) return false;
        var payload = root.GetProperty("Payload");
        return Fields(root.GetProperty("Envelope"), "ProtocolVersion", "RunId", "SenderSeat", "TargetSeat",
                "Sequence", "MessageId", "Kind", "ExpiresAtMilliseconds", "Capabilities", "PayloadCode",
                "RejectReason", "SenderNonce", "TargetNonce") &&
            Fields(payload, "RequestId", "Scene", "Revision", "Intent", "Answer") &&
            Fields(payload.GetProperty("Scene"), "Kind", "Number", "Turn") &&
            Fields(payload.GetProperty("Intent"), "Category", "Target", "Index");
    }

    private static bool Valid(AdvicePacket packet)
    {
        var (e, body) = packet;
        var (id, scene, revision, intent, answer) = body;
        return e.ProtocolVersion == LinkSession.CurrentProtocolVersion && e.RunId != Guid.Empty &&
            e.SenderSeat >= 0 && e.TargetSeat >= 0 && e.SenderSeat != e.TargetSeat &&
            e.SenderNonce != Guid.Empty && e.TargetNonce != Guid.Empty && e.SenderNonce != e.TargetNonce &&
            e.Sequence > 0 && e.MessageId != Guid.Empty && e.ExpiresAtMilliseconds > 0 &&
            e.Capabilities == LinkSession.AdviceCapability && e.PayloadCode == 1 && e.RejectReason == LinkRejectReason.None &&
            id != Guid.Empty && id != e.MessageId && revision >= 0 && scene.Number >= 0 && scene.Turn >= 0 &&
            Matches(scene.Kind, intent, e.Kind) &&
            (e.Kind, answer) is (LinkMessageKind.AdviceRequest, AdviceAnswer.None) or
                (LinkMessageKind.AdviceResponse, AdviceAnswer.Accept or AdviceAnswer.Decline or AdviceAnswer.Alternative);
    }

    private static bool Matches(AdviceSceneKind scene, AdviceIntent intent, LinkMessageKind kind) => scene switch
    {
        AdviceSceneKind.Map => intent is (AdviceCategory.RouteProposal, AdviceTarget.MapNode, >= 0),
        AdviceSceneKind.Event => intent is (AdviceCategory.Suggestion, AdviceTarget.EventOption, >= 0),
        AdviceSceneKind.Combat => intent is (AdviceCategory.DisplayRequest, AdviceTarget.None, null) or
                (AdviceCategory.Suggestion, AdviceTarget.Enemy, >= 0) or
                (AdviceCategory.PotionRequest, AdviceTarget.StrengthOnSeat, >= 0) ||
                intent is (AdviceCategory.DrawPileNotice, AdviceTarget.RemainingOrderUnknown, >= 0) &&
                kind == LinkMessageKind.AdviceRequest,
        _ => false
    };
}
