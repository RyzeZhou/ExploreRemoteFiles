// HELLO / HELLO_ACK 控制帧载荷（JSON，草案 §5.1）。
// 语义声明沿用「谁声明，谁定语义」；能力位用 0x 十六进制字符串表达 u64。
using System.Text.Json.Serialization;

namespace ErfProto;

public sealed record Limits(
    [property: JsonPropertyName("max_frame")] uint MaxFrame,
    [property: JsonPropertyName("max_streams")] uint MaxStreams,
    [property: JsonPropertyName("max_batch_files")] uint MaxBatchFiles,
    [property: JsonPropertyName("max_batch_bytes")] uint MaxBatchBytes,
    [property: JsonPropertyName("block_size")] uint BlockSize,
    [property: JsonPropertyName("max_inflight_bytes")] uint MaxInflightBytes = 16777216)
{
    public static Limits Default => new(262144, 8, 256, 8388608, 131072, 16777216);
}

public sealed record NameConstraints(
    [property: JsonPropertyName("max_bytes")] uint MaxBytes,
    [property: JsonPropertyName("forbidden")] string[] Forbidden,
    [property: JsonPropertyName("reserved_names")] string[] ReservedNames);

public sealed record Semantic(
    [property: JsonPropertyName("backend")] string Backend,
    [property: JsonPropertyName("case_sensitive")] bool CaseSensitive,
    [property: JsonPropertyName("permission_model")] string PermissionModel,
    [property: JsonPropertyName("mtime_precision_ns")] uint MtimePrecisionNs,
    [property: JsonPropertyName("uid_mapping")] string UidMapping,
    [property: JsonPropertyName("name_constraints")] NameConstraints NameConstraints,
    [property: JsonPropertyName("collision_policy")] string CollisionPolicy)
{
    public static Semantic UnixDefault => new("unix", true, "posix", 1, "numeric",
        new NameConstraints(255, new[] { "\0", "/" }, Array.Empty<string>()), "error");
}

public sealed record HelloRequest(
    [property: JsonPropertyName("v")] int[] V,
    [property: JsonPropertyName("client")] string Client,
    [property: JsonPropertyName("caps_want")] string CapsWant,
    [property: JsonPropertyName("limits")] Limits Limits);

public sealed record HelloAck(
    [property: JsonPropertyName("v")] int[] V,
    [property: JsonPropertyName("server")] string Server,
    [property: JsonPropertyName("caps")] string Caps,
    [property: JsonPropertyName("semantic")] Semantic Semantic,
    [property: JsonPropertyName("limits")] Limits Limits,
    [property: JsonPropertyName("session_id")] string SessionId,
    [property: JsonPropertyName("temp_namespace")] string TempNamespace);