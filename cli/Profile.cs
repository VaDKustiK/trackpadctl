using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TrackpadCtl;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct CoreSettings(uint Flags, uint PointerPercent, uint WheelPercent,
    uint TapMs, uint TapSlop, uint ScrollSlop, uint ThreeFingerButton, uint DoubleTapMs, uint LockMs);

internal sealed class Profile
{
    private static readonly Dictionary<string, string> Defaults = new(StringComparer.Ordinal)
    {
        ["click.middle"] = "on", ["click.swap"] = "off", ["tap.enabled"] = "on",
        ["tap.duration-ms"] = "180", ["tap.travel"] = "16",
        ["pointer.gain"] = "100", ["scroll.gain"] = "100", ["scroll.travel"] = "24",
        ["scroll.vertical"] = "on", ["scroll.horizontal"] = "off",
        ["scroll.invert-vertical"] = "off", ["scroll.invert-horizontal"] = "off",
        ["scroll.vertical-resolution"] = "fine", ["scroll.horizontal-resolution"] = "fine",
        ["drag.three-finger"] = "off", ["drag.double-tap"] = "off",
        ["drag.double-tap-ms"] = "300", ["drag.lock-ms"] = "0"
    };

    private readonly SortedDictionary<string, string> settings = new(Defaults, StringComparer.Ordinal);

    public object Document() => new { schemaVersion = 1, settings };

    public void Set(string key, string value)
    {
        string? normalizedNumber = null;
        bool InRange(int min, int max)
        {
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ||
                number < min || number > max)
                return false;
            normalizedNumber = number.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        bool valid = key switch
        {
            "pointer.gain" or "scroll.gain" => InRange(25, 400),
            "tap.duration-ms" or "drag.double-tap-ms" => InRange(1, 1000),
            "tap.travel" or "scroll.travel" => InRange(0, 1000),
            "drag.lock-ms" => InRange(0, 5000),
            "drag.three-finger" => value is "off" or "primary" or "secondary" or "both" or "middle",
            "scroll.vertical-resolution" or "scroll.horizontal-resolution" => value is "fine" or "detent",
            _ when Defaults.ContainsKey(key) => value is "on" or "off",
            _ => throw new CliError($"Unknown setting '{key}'.")
        };
        if (!valid)
            throw new CliError($"Invalid value '{value}' for {key}. See the settings table in README.md.");
        settings[key] = normalizedNumber ?? value;
    }

    public static Profile Load(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length > 65536)
            throw new CliError("Profile exceeds 64 KiB.");
        using var json = JsonDocument.Parse(file);
        var profile = new Profile();
        var root = JsonFields.Object(json.RootElement, "profile");
        if (root.Count != 2 || !root.TryGetValue("schemaVersion", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int number) || number != 1 ||
            !root.TryGetValue("settings", out var field))
            throw new CliError("A profile requires schemaVersion 1 and a settings object.");
        foreach (var (key, value) in JsonFields.Object(field, "settings"))
        {
            if (value.ValueKind != JsonValueKind.String)
                throw new CliError($"Setting '{key}' must be a string.");
            profile.Set(key, value.GetString()!);
        }
        return profile;
    }

    public CoreSettings ToCore()
    {
        uint Flag(string key, uint bit, string enabled = "on") => settings[key] == enabled ? bit : 0;
        uint Number(string key) => uint.Parse(settings[key], CultureInfo.InvariantCulture);
        uint flags = Flag("tap.enabled", 1) | Flag("click.swap", 2) | Flag("click.middle", 4) |
                     Flag("scroll.vertical", 8) | Flag("scroll.horizontal", 16) |
                     Flag("scroll.invert-vertical", 32) | Flag("scroll.invert-horizontal", 64) |
                     Flag("scroll.vertical-resolution", 128, "fine") |
                     Flag("scroll.horizontal-resolution", 256, "fine") | Flag("drag.double-tap", 512);
        uint button = settings["drag.three-finger"] switch
        {
            "primary" => 1, "secondary" => 2, "both" => 3, "middle" => 4, _ => 0
        };
        return new(flags, Number("pointer.gain"), Number("scroll.gain"), Number("tap.duration-ms"),
            Number("tap.travel"), Number("scroll.travel"), button, Number("drag.double-tap-ms"),
            Number("drag.lock-ms"));
    }
}

internal sealed class DeviceProfiles(string instanceId)
{
    private static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "trackpadctl", "profiles");
    private readonly string path = Path.Combine(DirectoryPath,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(instanceId.ToUpperInvariant()))) + ".json");

    public Profile Read()
    {
        try { return Profile.Load(path); }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    public void Update(Func<Profile> getProfile)
    {
        Directory.CreateDirectory(DirectoryPath);
        // A file lock covers read/modify/write across CLI processes, including different sessions.
        using var fileLock = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None);
        JsonFiles.Write(path, getProfile().Document(), replace: true);
    }
}

internal static class JsonFields
{
    public static Dictionary<string, JsonElement> Object(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new CliError($"{name} must be a JSON object.");
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in element.EnumerateObject())
            if (!fields.TryAdd(field.Name, field.Value))
                throw new CliError($"Duplicate {name} field '{field.Name}'.");
        return fields;
    }
}

internal static class JsonFiles
{
    public static void Write(string path, object document, bool replace = false)
    {
        using var file = new AtomicOutput(path);
        JsonSerializer.Serialize(file.Stream, document, new JsonSerializerOptions { WriteIndented = true });
        file.Stream.WriteByte((byte)'\n');
        file.Commit(replace);
    }
}

internal sealed class AtomicOutput : IDisposable
{
    private readonly string destination;
    private readonly string temporary;
    private bool committed;
    public FileStream Stream { get; }

    public AtomicOutput(string path)
    {
        destination = Path.GetFullPath(path);
        temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".trackpadctl-{Guid.NewGuid():N}.tmp");
        Stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    }

    public void Commit(bool replace = false)
    {
        Stream.Flush(flushToDisk: true);
        Stream.Dispose();
        File.Move(temporary, destination, overwrite: replace);
        committed = true;
    }

    public void Dispose()
    {
        Stream.Dispose();
        if (!committed)
            File.Delete(temporary);
    }
}
