using System.Text.Json.Serialization;

namespace Mfr.Protocol.Dto;

/// <summary>v2 API DTOs of the dev-branch client (3.3.x), field names verbatim.</summary>
public sealed record ChannelList(
    [property: JsonPropertyName("channels")] IReadOnlyList<ChannelDto> Channels);

public sealed record ChannelDto(
    [property: JsonPropertyName("id")] string Id);

/// <summary>`{ "id": "..." }` — active version id of a line / launcher.</summary>
public sealed record VersionId(
    [property: JsonPropertyName("id")] string Id);

/// <summary>`/v1/game/files` — links to the protobuf manifests.</summary>
public sealed record GameSchemaResponse(
    [property: JsonPropertyName("host")] string Host,
    [property: JsonPropertyName("files")] string Files,
    [property: JsonPropertyName("schema")] string Schema,
    [property: JsonPropertyName("compressed_files")] string? CompressedFiles,
    [property: JsonPropertyName("compressed_schema")] string? CompressedSchema);

/// <summary>`/v3/launcher/files` — дистрибутив и данные для проверки.</summary>
public sealed record LauncherDistributionResponse(
    [property: JsonPropertyName("host")] string Host,
    [property: JsonPropertyName("launcher_storage")] string LauncherStorage,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("size")] long Size);

public enum Region
{
    RU,
    EU,
}
