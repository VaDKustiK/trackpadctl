using System.Text.Json;
using TrackpadCtl;

try
{
    return Commands.Run(args);
}
catch (Exception error) when (error is CliError or IOException or UnauthorizedAccessException or JsonException or
                              ArgumentException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
{
    Console.Error.WriteLine($"trackpadctl: {error.Message}");
    return 1;
}

namespace TrackpadCtl
{
    internal sealed class CliError(string message) : Exception(message);

    internal static class Commands
    {
        public static int Run(string[] args)
        {
            if (args is [] or ["help"] or ["--help"] or ["-h"])
            {
                Console.WriteLine("""
                    trackpadctl offline development build

                    devices list [--json]
                    device status --device <id>
                    config show --device <id>
                    config set --device <id> <key> <value>
                    profile defaults --output <profile.json>
                    profile export --device <id> --output <profile.json>
                    profile apply --device <id> --file <profile.json>
                    bluetooth diagnose --device <id>
                    diagnostics collect --output <report.json>
                    driver status
                    driver install | uninstall
                    capture probe [--device <id>]
                    capture record [--device <id>] --seconds <1-120> --output <capture.ndjson>
                    capture extract --file <capture.ndjson> [--source <number>] --output <replay.ndjson>
                    replay run --file <trace.ndjson> [--profile <profile.json>] [--output <events.ndjson>]

                    Driver installation and removal are unavailable in this build.
                    """);
                return 0;
            }

            if (args.Length < 2)
                throw new CliError("Expected a command and operation. Run trackpadctl --help.");
            var options = new Options(args[2..]);
            switch (args[0], args[1])
            {
                case ("devices", "list"):
                {
                    bool json = options.Flag("--json");
                    options.End();
                    var devices = Devices.List();
                    if (json)
                        Print(devices.Select(device => device.Status()));
                    else if (devices.Length == 0)
                        Console.WriteLine("No supported Magic Trackpad devices are present.");
                    else
                        foreach (var device in devices)
                            Console.WriteLine($"{device.Model}\t{device.Transport}\t{device.Id}");
                    break;
                }
                case ("device", "status"):
                case ("bluetooth", "diagnose"):
                {
                    string id = options.Required("--device");
                    options.End();
                    var device = Devices.Require(id);
                    if (args[0] == "bluetooth" && device.Transport != "bluetooth")
                        throw new CliError("Select the trackpad's Bluetooth device instance ID.");
                    Print(device.Status());
                    break;
                }
                case ("config", "show"):
                case ("config", "set"):
                case ("profile", "export"):
                case ("profile", "apply"):
                    ChangeDeviceProfile(args[1], options);
                    break;
                case ("profile", "defaults"):
                {
                    string path = options.Required("--output");
                    options.End();
                    JsonFiles.Write(path, new Profile().Document());
                    break;
                }
                case ("driver", "status"):
                    options.End();
                    Print(DriverStatus(Devices.List()));
                    break;
                case ("driver", "install"):
                case ("driver", "uninstall"):
                    options.End();
                    if (args[1] == "install")
                    {
                        string[] conflicts = Devices.List().SelectMany(device => device.PotentialConflicts)
                            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                        if (conflicts.Length != 0)
                            throw new CliError($"Potential driver conflict on a trackpad: {string.Join(", ", conflicts)}. " +
                                               "Driver installation is unavailable in this build.");
                    }
                    throw new CliError($"Driver {args[1]} is unavailable in the offline build.");
                case ("diagnostics", "collect"):
                {
                    string output = options.Required("--output");
                    options.End();
                    var devices = Devices.List();
                    JsonFiles.Write(output, new
                    {
                        schemaVersion = 1,
                        windowsVersion = Environment.OSVersion.Version.ToString(),
                        driver = DriverStatus(devices),
                        devices = devices.Select(device => new
                        {
                            model = device.Model, transport = device.Transport, started = device.Started,
                            problemCode = device.ProblemCode, service = device.Service, filters = device.Filters
                        })
                    });
                    break;
                }
                case ("replay", "run"):
                {
                    string input = options.Required("--file");
                    string? profile = options.Value("--profile");
                    string? output = options.Value("--output");
                    options.End();
                    Replay.Run(input, profile is null ? new Profile() : Profile.Load(profile), output);
                    break;
                }
                case ("capture", "probe"):
                {
                    string? id = options.Value("--device");
                    options.End();
                    Print(Capture.Probe(id));
                    break;
                }
                case ("capture", "record"):
                {
                    string? id = options.Value("--device");
                    string seconds = options.Required("--seconds");
                    string output = options.Required("--output");
                    options.End();
                    if (!uint.TryParse(seconds, out uint duration) || duration is < 1 or > 120)
                        throw new CliError("Capture duration must be between 1 and 120 seconds.");
                    Print(Capture.Record(id, duration, output));
                    break;
                }
                case ("capture", "extract"):
                {
                    string input = options.Required("--file");
                    string? source = options.Value("--source");
                    string output = options.Required("--output");
                    options.End();
                    uint? selectedSource = null;
                    if (source is not null)
                    {
                        if (!uint.TryParse(source, out uint index) || index == 0)
                            throw new CliError("Capture source must be a positive integer.");
                        selectedSource = index;
                    }
                    Print(Capture.Extract(input, selectedSource, output));
                    break;
                }
                default:
                    throw new CliError("Unknown command. Run trackpadctl --help.");
            }
            return 0;
        }

        private static void ChangeDeviceProfile(string operation, Options options)
        {
            string id = options.Required("--device");
            string? path = operation switch
            {
                "export" => options.Required("--output"), "apply" => options.Required("--file"), _ => null
            };
            string[] positionals = options.End(operation == "set" ? 2 : 0);
            var store = new DeviceProfiles(Devices.Require(id).Id);
            switch (operation)
            {
                case "show": Print(store.Read().Document()); break;
                case "export": JsonFiles.Write(path!, store.Read().Document()); break;
                case "apply":
                    var imported = Profile.Load(path!);
                    store.Update(() => imported);
                    break;
                case "set":
                    store.Update(() =>
                    {
                        Profile profile = store.Read();
                        profile.Set(positionals[0], positionals[1]);
                        return profile;
                    });
                    break;
            }
        }

        private static object DriverStatus(Trackpad[] devices) => new
        {
            state = "unavailable", operatingMode = "offline-replay", presentTrackpads = devices.Length,
            potentialConflicts = devices.SelectMany(device => device.PotentialConflicts)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        };

        private static void Print(object value) => Console.WriteLine(JsonSerializer.Serialize(value,
            new JsonSerializerOptions { WriteIndented = true }));
    }

    internal sealed class Options(string[] arguments)
    {
        private readonly List<string> remaining = [.. arguments];

        public string Required(string name) => Value(name) ?? throw new CliError($"Missing {name}.");

        public string? Value(string name)
        {
            int index = remaining.IndexOf(name);
            if (index < 0)
                return null;
            if (index + 1 == remaining.Count || remaining[index + 1].StartsWith("--", StringComparison.Ordinal))
                throw new CliError($"Missing value for {name}.");
            string value = remaining[index + 1];
            remaining.RemoveRange(index, 2);
            return value;
        }

        public bool Flag(string name) => remaining.Remove(name);

        public string[] End(int count = 0)
        {
            if (remaining.Count != count || remaining.Any(value => value.StartsWith("--", StringComparison.Ordinal)))
                throw new CliError("Unexpected or missing arguments. Run trackpadctl --help.");
            return [.. remaining];
        }
    }
}
