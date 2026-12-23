using ModSync.Utility;

namespace ModSync.Test;

using SyncPathModFiles = Dictionary<string, Dictionary<string, ModFile>>;

/// <summary>
/// Locks down the JSON contract with the server.
///
/// This is not incidental coverage. SPT 5.0 removed the Newtonsoft-backed `SPT.Common.Utils.Json`
/// helper, so ModSync now deserializes every response with `System.Text.Json` - and STJ binds
/// differently from Newtonsoft in exactly the places this mod relies on:
/// <list type="bullet">
///   <item><c>ModFile</c> is built by a parameterized constructor with public fields, not by
///   property setters.</item>
///   <item><c>SyncPath</c> has a single constructor whose every parameter has a default, and its
///   members are readonly fields rather than properties.</item>
///   <item>The server serializes with <c>IncludeFields = true</c>, so the wire keys are the
///   lowercase field names.</item>
/// </list>
/// If any of that stops lining up, every sync silently sees "no remote files" and ModSync offers to
/// uninstall the player's whole modset - the worst possible failure mode - so it gets a test.
/// </summary>
[TestFixture]
public class JsonTests
{
    /// <summary>Exactly what the server's `/modsync/paths` returns (trimmed to one entry).</summary>
    private const string ServerPathsJson =
        "[{\"path\":\"BepInEx\\\\plugins\\\\Corter-ModSync\",\"name\":\"(Builtin) ModSync Plugin\","
        + "\"enabled\":true,\"optional\":false,\"enforced\":true,\"silent\":true,\"restartRequired\":true,"
        + "\"headless\":true,\"baseFiles\":[]},"
        + "{\"path\":\"BepInEx\\\\plugins\\\\Optional\",\"name\":\"Optional Mod\",\"enabled\":false,"
        + "\"optional\":true,\"enforced\":false,\"silent\":false,\"restartRequired\":false,\"headless\":false,"
        + "\"baseFiles\":[\"EscapeFromTarkov_Data\\\\Plugins\\\\x86_64\\\\nvngx_dlss.dll\"]}]";

    [Test]
    public void DeserializePaths_MatchesServerWireShape()
    {
        var paths = Json.Deserialize<List<SyncPath>>(ServerPathsJson);

        Assert.That(paths, Has.Count.EqualTo(2));

        var builtin = paths![0];
        Assert.That(builtin.path, Is.EqualTo(@"BepInEx\plugins\Corter-ModSync"));
        Assert.That(builtin.name, Is.EqualTo("(Builtin) ModSync Plugin"));
        Assert.That(builtin.enabled, Is.True);
        Assert.That(builtin.enforced, Is.True);
        Assert.That(builtin.restartRequired, Is.True);
        Assert.That(builtin.baseFiles, Is.Empty);

        var optional = paths[1];
        Assert.That(optional.path, Is.EqualTo(@"BepInEx\plugins\Optional"));
        Assert.That(optional.enabled, Is.False);
        Assert.That(optional.optional, Is.True);
        Assert.That(optional.headless, Is.False);
        Assert.That(optional.baseFiles, Is.EqualTo(new List<string> { @"EscapeFromTarkov_Data\Plugins\x86_64\nvngx_dlss.dll" }));
    }

    [Test]
    public void DeserializeModFiles_KeepsHashesAndDirectoryFlags()
    {
        const string json =
            "{\"BepInEx\\\\plugins\\\\A\":{"
            + "\"BepInEx\\\\plugins\\\\A\\\\A.dll\":{\"hash\":\"0123456789abcdef\",\"directory\":false},"
            + "\"BepInEx\\\\plugins\\\\A\\\\Empty\":{\"hash\":\"\",\"directory\":true}}}";

        var hashes = Json.Deserialize<SyncPathModFiles>(json);

        var files = hashes!["BepInEx\\plugins\\A"];
        Assert.That(files[@"BepInEx\plugins\A\A.dll"].hash, Is.EqualTo("0123456789abcdef"));
        Assert.That(files[@"BepInEx\plugins\A\A.dll"].directory, Is.False);
        Assert.That(files[@"BepInEx\plugins\A\Empty"].directory, Is.True);
    }

    /// <summary>
    /// PreviousSync.json round-trip. The plugin writes this on every sync and reads it back on the
    /// next boot, and it is the only thing that licenses a removal - so a serializer that drops
    /// `hash` (which is exactly what happened when ModFile used readonly fields) would make every
    /// file look changed, and drop every removal record.
    /// </summary>
    [Test]
    public void ModuleFile_RoundTrips()
    {
        SyncPathModFiles original = new(StringComparer.OrdinalIgnoreCase)
        {
            [@"BepInEx\plugins\A"] = new Dictionary<string, ModFile>(StringComparer.OrdinalIgnoreCase)
            {
                [@"BepInEx\plugins\A\A.dll"] = new("deadbeefcafebabe"),
                [@"BepInEx\plugins\A\Folder"] = new("", directory: true),
            },
        };

        var text = Json.Serialize(original);
        var back = Json.Deserialize<SyncPathModFiles>(text);

        Assert.That(back!["BepInEx\\plugins\\A"][@"BepInEx\plugins\A\A.dll"].hash, Is.EqualTo("deadbeefcafebabe"));
        Assert.That(back[@"BepInEx\plugins\A"][@"BepInEx\plugins\A\Folder"].directory, Is.True);
    }

    [Test]
    public void DeserializeJsonc_SkipsCommentsAndTrailingCommas()
    {
        // Exclusions.jsonc ships with a comment header and is meant to be hand-edited.
        const string jsonc = """
            // personal denylist
            [
              "BepInEx/plugins/NoInsurance.dll", // no insurance
              "BepInEx/plugins/HollywoodGraphics/**",
            ]
            """;

        var exclusions = Json.Deserialize<List<string>>(jsonc);

        Assert.That(exclusions, Is.EqualTo(new List<string> { "BepInEx/plugins/NoInsurance.dll", "BepInEx/plugins/HollywoodGraphics/**" }));
    }
}
