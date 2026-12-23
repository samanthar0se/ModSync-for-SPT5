namespace ModSync.Utility;

/// <summary>
/// One file in the sync manifest: a sampled hash, or the marker for a directory.
///
/// `hash`/`directory` used to be public readonly FIELDS. That worked under Newtonsoft but not
/// under System.Text.Json, which refuses to populate readonly fields when deserializing - so
/// PreviousSync.json came back with every hash empty. They're `init` properties now: still
/// immutable after construction, but assignable by the deserializer. The JSON keys are unchanged
/// (both platforms map by name), so on-disk files stay compatible.
///
/// Primary constructor: `new ModFile(hash)` or `new ModFile(hash, directory: true)`.
/// </summary>
public class ModFile(string hash, bool directory = false)
{
    public string hash { get; init; } = hash;
    public bool directory { get; init; } = directory;
}
