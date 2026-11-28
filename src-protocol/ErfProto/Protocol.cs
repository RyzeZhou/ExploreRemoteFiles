// 握手协商、L0 降级策略、错误载荷（草案 §5、§9）。
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ErfProto;

public sealed record ErrorPayload(
    [property: JsonPropertyName("code")] ushort Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("action_id")] ulong? ActionId);

public static class ProtoJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static byte[] ToBytes<T>(T v) => JsonSerializer.SerializeToUtf8Bytes(v, Options);

    public static T FromBytes<T>(byte[] b) =>
        JsonSerializer.Deserialize<T>(b, Options)
        ?? throw new ProtocolException(StatusCode.Protocol, "JSON 解析为空");
}

public static class Negotiator
{
    public const int Major = 1;
    public const string ServerName = "erf-xfer-agent/0.1";
    public const string TempNamespace = ".erf-part-";

    // 版本规则：major 不符断开；minor 高者容忍低者。能力取交集（未知位自然掩掉）；limits 取双方较小。
    public static HelloAck Accept(HelloRequest req, Capability serverCaps, Semantic semantic, Limits serverLimits, string sessionId)
    {
        if (req.V is null || req.V.Length < 2 || req.V[0] != Major)
            throw new ProtocolException(StatusCode.Protocol, $"major 版本不符（要 {Major}）");
        var want = (Capability)Convert.ToUInt64(req.CapsWant, 16);
        var caps = want & serverCaps;
        var limits = new Limits(
            Math.Min(req.Limits.MaxFrame, serverLimits.MaxFrame),
            Math.Min(req.Limits.MaxStreams, serverLimits.MaxStreams),
            Math.Min(req.Limits.MaxBatchFiles, serverLimits.MaxBatchFiles),
            Math.Min(req.Limits.MaxBatchBytes, serverLimits.MaxBatchBytes),
            Math.Min(req.Limits.BlockSize, serverLimits.BlockSize),
            Math.Min(req.Limits.MaxInflightBytes, serverLimits.MaxInflightBytes));
        return new HelloAck(new[] { Major, req.V[1] }, ServerName,
            "0x" + ((ulong)caps).ToString("X16"), semantic, limits, sessionId, TempNamespace);
    }
}

public static class TierPolicy
{
    // L0 保守默认能力（视服务器实测可上调）。
    public const Capability L0Caps =
        Capability.AtomicRename | Capability.SetMtime | Capability.Symlink | Capability.PosixPerm;

    // 显式禁用清单：每条给界面标灰口径，不静默假装支持（草案 §9）。
    public static readonly IReadOnlyDictionary<Capability, string> L0Disabled =
        new Dictionary<Capability, string>
        {
            [Capability.BatchStat] = "扫描走 readdir，无批量 stat",
            [Capability.BatchWrite] = "服务器未启用 ERF agent，小文件逐个传输",
            [Capability.BlockHash] = "需要 ERF agent",
            [Capability.Cdc] = "需要 ERF agent",
            [Capability.ByteResume] = "仅支持文件级续传",
            [Capability.ChangeEvents] = "同步模式需要 ERF agent",
            [Capability.SpaceQuery] = "预检不可用则保守处理",
            [Capability.MultiStream] = "L0 用多会话替代",
            [Capability.Pause] = "暂停将在当前请求完成后生效",
            [Capability.Throttle] = "调速将在当前请求完成后生效",
            [Capability.ServerCopy] = "需要 ERF agent",
            [Capability.Trash] = "SFTP 无通用回收站",
        };
}