using System.Text.Json;
using System.Text.Json.Serialization;
using Saku_Overclock.Shared.Models;

namespace Saku_Overclock.Core.Helpers;

[JsonSourceGenerationOptions(IncludeFields = true)]
[JsonSerializable(typeof(Preset))]
internal partial class CloneJsonContext : JsonSerializerContext { }

internal static class PresetCloner
{
    public static Preset Clone(Preset src) =>
        JsonSerializer.Deserialize(
            JsonSerializer.SerializeToUtf8Bytes(src, CloneJsonContext.Default.Preset),
            CloneJsonContext.Default.Preset)!;
}