using System.Text.Json;
using System.Text.Json.Serialization;

namespace ModSync.Utility;

/// <summary>
/// One JSON policy for the whole mod.
///
/// SPT 4.1 shipped a Newtonsoft-backed `SPT.Common.Utils.Json` helper and ModSync leaned on it
/// for every file it wrote and every response it read. SPT 5.0 moved the client to System.Text.Json
/// (Newtonsoft only exists inside IL2CPP now and is not usable from a mod), so the helper lives
/// here instead. Keeping a single wrapper rather than sprinkling `JsonSerializerOptions` around
/// means the on-disk format and the wire format can never drift apart.
///
/// The options are load-bearing:
/// <list type="bullet">
///   <item><c>IncludeFields</c> - SyncPath/ModFile are made of public fields, and the server
///   serializes with the same switch, so keys stay `hash`/`directory`/`path`.</item>
///   <item><c>PropertyNameCaseInsensitive</c> - a hand-edited Exclusions.jsonc shouldn't be
///   rejected over casing, and it matches how Newtonsoft behaved.</item>
///   <item><c>ReadCommentHandling.Skip</c> + <c>AllowTrailingCommas</c> - Exclusions.jsonc is
///   JSON with comments by design (the file ships with an explainer header).</item>
/// </list>
/// </summary>
public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        IncludeFields = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    // `!`: a malformed file should throw the deserializer's exception at the call site, and every
    // caller already handles that - annotating the return as nullable here would only push
    // CS8600 warnings into the server project, which enables the nullable context.
    public static T Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options)!;
}
