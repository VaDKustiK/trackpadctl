using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace TrackpadCtl;

internal static unsafe partial class Capture
{
    private const string TraceKind = "trackpadctl-capture";
    private const uint VendorPage = 0xff00;
    private enum Kind : uint { Collection = 1, Hid, Mouse, Removed, Poll }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct CollectionInfo(uint Type, ushort UsagePage, ushort Usage, uint Observable,
        uint RegistrationError);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct MouseEvent(int X, int Y, ushort MovementFlags, ushort ButtonFlags,
        short Vertical, short Horizontal);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct CaptureEnd(uint Reason, uint ReadErrors, ulong ElapsedUs);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Observer(Kind kind, uint source, ulong us, void* data, uint size);

    public static object Probe(string? id)
    {
        Trackpad device = SelectDevice(id);
        var collections = new List<object>();
        Exception? failure = null;

        int Observe(Kind kind, uint source, ulong us, void* data, uint size)
        {
            try
            {
                if (kind == Kind.Collection)
                    collections.Add(Describe(source, Read<CollectionInfo>(data, size)));
                return 0;
            }
            catch (Exception error)
            {
                failure = error;
                return 1;
            }
        }

        uint result = ProbeNative(device.Id, Observe);
        Check(result, failure);
        return new
        {
            schemaVersion = 1, model = device.Model, transport = device.Transport, service = device.Service,
            filters = device.Filters, collections
        };
    }

    public static object Record(string? id, uint seconds, string path)
    {
        Trackpad device = SelectDevice(id);
        uint format = ReplayFormat(device.Model, device.Transport);
        using var destination = new AtomicOutput(path);
        using var cancelled = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, args) => { args.Cancel = true; cancelled.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            var vendorSources = new HashSet<uint>();
            int mouseEvents = 0, hidReports = 0, appleReportCandidates = 0;
            ulong lastTick = 0;
            Exception? failure = null;
            CaptureEnd end;
            string reason;
            using (var writer = new StreamWriter(destination.Stream, new UTF8Encoding(false), 32768, leaveOpen: true)
                   { NewLine = "\n" })
            {
                Write(writer, new
                {
                    schemaVersion = 1, kind = TraceKind, model = device.Model, transport = device.Transport,
                    timeUnit = "us", windowsVersion = Environment.OSVersion.Version.ToString(),
                    service = device.Service, filters = device.Filters
                });

                int Observe(Kind kind, uint source, ulong us, void* data, uint size)
                {
                    if (cancelled.IsCancellationRequested)
                        return 1;
                    try
                    {
                        switch (kind)
                        {
                            case Kind.Collection:
                                var info = Read<CollectionInfo>(data, size);
                                if (info.UsagePage >= VendorPage)
                                    vendorSources.Add(source);
                                Write(writer, new { kind = "collection", us, source, deviceType = TypeName(info),
                                    usagePage = info.UsagePage, usage = info.Usage, observable = info.Observable != 0,
                                    registrationError = info.RegistrationError });
                                break;
                            case Kind.Hid:
                                var bytes = new ReadOnlySpan<byte>(data, checked((int)size));
                                bool candidate = vendorSources.Contains(source) && IsReplayReport(format, bytes);
                                Write(writer, new { kind = "hid", us, source, report = Convert.ToHexString(bytes),
                                    appleReportCandidate = candidate });
                                ++hidReports;
                                if (candidate)
                                    ++appleReportCandidates;
                                break;
                            case Kind.Mouse:
                                var mouse = Read<MouseEvent>(data, size);
                                Write(writer, new { kind = "mouse", us, source, x = mouse.X, y = mouse.Y,
                                    movementFlags = mouse.MovementFlags, buttonFlags = mouse.ButtonFlags,
                                    vertical = mouse.Vertical, horizontal = mouse.Horizontal });
                                ++mouseEvents;
                                break;
                            case Kind.Removed:
                                Write(writer, new { kind = "removed", us, source });
                                break;
                            case Kind.Poll when us - lastTick >= 10000:
                                Write(writer, new { kind = "tick", us });
                                lastTick = us;
                                break;
                        }
                        return 0;
                    }
                    catch (Exception error)
                    {
                        failure = error;
                        return 1;
                    }
                }

                Console.Error.WriteLine($"Recording {device.Model} over {device.Transport} for up to {seconds} seconds. Press Ctrl+C to finish early.");
                uint result = RecordNative(device.Id, seconds * 1000, Observe, out end);
                Check(result, failure);
                reason = end.Reason switch
                {
                    1 => "duration", 2 => "interrupted", 3 => "collection-removed",
                    _ => throw new CliError("Capture returned an unknown end reason.")
                };
                Write(writer, new { kind = "summary", us = end.ElapsedUs, reason, mouseEvents, hidReports,
                    appleReportCandidates, readErrors = end.ReadErrors });
            }
            destination.Commit();
            return new
            {
                output = Path.GetFullPath(path), reason, mouseEvents, hidReports, appleReportCandidates,
                readErrors = end.ReadErrors
            };
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    public static object Extract(string input, uint? selectedSource, string path)
    {
        using var reader = new StreamReader(input, new UTF8Encoding(false, true));
        using var destination = new AtomicOutput(path);
        int lineNumber = 1, reports = 0;
        uint? source = selectedSource;
        var collections = new Dictionary<uint, uint>();
        ulong last = 0;
        bool ended = false, removed = false;
        try
        {
            using var header = Parse(reader.ReadLine() ?? "");
            var fields = JsonFields.Object(header.RootElement, "capture header");
            if (RequiredText(fields, "kind") != TraceKind || RequiredNumber(fields, "schemaVersion") != 1 ||
                RequiredText(fields, "timeUnit") != "us")
                throw new CliError("Expected a schemaVersion 1 trackpadctl capture in microseconds.");
            string transport = RequiredText(fields, "transport");
            uint format = ReplayFormat(RequiredText(fields, "model"), transport);
            if (format == 0)
                throw new CliError("Replay extraction supports rechargeable Lightning and USB-C captures.");

            using var writer = new StreamWriter(destination.Stream, new UTF8Encoding(false), leaveOpen: true)
                { NewLine = "\n" };
            Write(writer, new { schemaVersion = 1, transport });
            while (reader.ReadLine() is { } line)
            {
                ++lineNumber;
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                if (ended)
                    throw new CliError("Capture contains events after its summary.");
                using var entry = Parse(line);
                var data = JsonFields.Object(entry.RootElement, "capture entry");
                ulong us = RequiredNumber(data, "us");
                if (us < last)
                    throw new CliError("Capture timestamps must be nondecreasing.");
                last = us;
                switch (RequiredText(data, "kind"))
                {
                    case "collection":
                        uint collection = RequiredSource(data);
                        ulong page = RequiredNumber(data, "usagePage");
                        if (page > ushort.MaxValue || !collections.TryAdd(collection, (uint)page))
                            throw new CliError("Invalid usage page or duplicate capture source.");
                        break;
                    case "hid":
                        if (removed)
                            throw new CliError("Capture contains input after the selected device was removed.");
                        uint current = RequiredSource(data);
                        if (!collections.TryGetValue(current, out uint usagePage))
                            throw new CliError("HID event refers to an undeclared capture source.");
                        if (usagePage < VendorPage || (selectedSource.HasValue && selectedSource != current))
                            break;
                        string hex = RequiredText(data, "report");
                        if (hex.Length is < 2 or > 294 || !IsReplayReport(format, Convert.FromHexString(hex)))
                            break;
                        if (source.HasValue && source != current)
                            throw new CliError("Multiple sources expose replay-compatible reports. Select one with --source.");
                        source = current;
                        Write(writer, new { ms = us / 1000, report = hex });
                        ++reports;
                        break;
                    case "mouse":
                        break;
                    case "tick":
                        if (reports != 0 && !removed)
                            Write(writer, new { ms = us / 1000, @event = "tick" });
                        break;
                    case "removed":
                        Write(writer, new { ms = us / 1000, @event = "disconnect" });
                        removed = true;
                        break;
                    case "summary":
                        ended = true;
                        break;
                    default:
                        throw new CliError("Unknown capture entry kind.");
                }
            }

            if (!ended)
                throw new CliError("Capture is missing its closing summary.");
            if (reports == 0)
                throw new CliError("Capture has no replay-compatible Apple reports on the requested source(s). Its Windows mouse events can still serve as a reference.");
            if (!removed)
                Write(writer, new { ms = last / 1000, @event = "disconnect" });
        }
        catch (Exception error) when (error is CliError or JsonException or FormatException or DecoderFallbackException)
        {
            throw new CliError($"Capture line {lineNumber}: {error.Message}");
        }
        destination.Commit();
        return new { output = Path.GetFullPath(path), source, reports };
    }

    private static Trackpad SelectDevice(string? id)
    {
        if (id is not null)
        {
            var selected = Devices.Require(id);
            if (!selected.Present)
                throw new CliError("Connect the selected trackpad before inspecting its live collections.");
            return selected;
        }
        return Devices.List() switch
        {
            [var device] => device,
            [] => throw new CliError("No supported Magic Trackpad is present for capture."),
            _ => throw new CliError("More than one trackpad is present. Select one with --device from devices list.")
        };
    }

    private static uint ReplayFormat(string model, string transport) => (model, transport) switch
    {
        ("Lightning" or "USB-C", "usb") => 1,
        ("Lightning" or "USB-C", "bluetooth") => 2,
        _ => 0
    };

    private static object Describe(uint source, CollectionInfo info) => new
    {
        source, deviceType = TypeName(info), usagePage = info.UsagePage,
        usage = info.Usage, observable = info.Observable != 0
    };

    private static string TypeName(CollectionInfo info) => info.Type == 0 ? "mouse" : "hid";

    private static T Read<T>(void* data, uint size) where T : unmanaged
    {
        if (size != sizeof(T))
            throw new CliError("Unexpected capture event size from the native library.");
        return *(T*)data;
    }

    private static bool IsReplayReport(uint format, ReadOnlySpan<byte> bytes)
    {
        fixed (byte* report = bytes)
            return format != 0 && ValidateReport(format, report, (nuint)bytes.Length) == 1;
    }

    private static uint RequiredSource(Dictionary<string, JsonElement> fields)
    {
        ulong value = RequiredNumber(fields, "source");
        if (value is 0 or > uint.MaxValue)
            throw new CliError("Capture sources must be positive 32-bit integers.");
        return (uint)value;
    }

    private static string RequiredText(Dictionary<string, JsonElement> fields, string name) =>
        fields.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! :
            throw new CliError($"Expected a string '{name}' field.");

    private static ulong RequiredNumber(Dictionary<string, JsonElement> fields, string name) =>
        fields.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out ulong result)
            ? result : throw new CliError($"Expected an unsigned integer '{name}' field.");

    private static JsonDocument Parse(string line)
    {
        if (line.Length > 140000)
            throw new CliError("Capture line exceeds the input size limit.");
        return JsonDocument.Parse(line);
    }

    private static void Write(TextWriter writer, object value) => writer.WriteLine(JsonSerializer.Serialize(value));

    private static void Check(uint result, Exception? failure)
    {
        if (failure is not null)
            throw new CliError(failure.Message);
        if (result == 232)
            throw new CliError("Windows exposed no observable Raw Input collections for this trackpad. Run capture probe for details.");
        if (result != 0)
            throw new CliError($"Raw Input capture failed (Windows error {result}: {new Win32Exception((int)result).Message}).");
    }

    [DllImport("trackpadcore", EntryPoint = "tp_windows_probe", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl,
        ExactSpelling = true)]
    private static extern uint ProbeNative(string id, Observer observer);

    [DllImport("trackpadcore", EntryPoint = "tp_windows_capture", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl,
        ExactSpelling = true)]
    private static extern uint RecordNative(string id, uint durationMs, Observer observer, out CaptureEnd result);

    [LibraryImport("trackpadcore", EntryPoint = "tp_is_replay_report")]
    private static partial int ValidateReport(uint format, byte* report, nuint size);
}
