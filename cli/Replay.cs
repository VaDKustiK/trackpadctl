using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace TrackpadCtl;

internal static unsafe partial class Replay
{
    private const int ReportSize = 8;
    private const int MaxReports = 264;

    public static void Run(string path, Profile profile, string? outputPath)
    {
        using var input = new StreamReader(path, new UTF8Encoding(false, true));
        if (outputPath is null)
        {
            Run(input, Console.Out, profile.ToCore());
            return;
        }

        using var output = new AtomicOutput(outputPath);
        using (var writer = new StreamWriter(output.Stream, new UTF8Encoding(false), leaveOpen: true) { NewLine = "\n" })
            Run(input, writer, profile.ToCore());
        output.Commit();
    }

    private static void Run(TextReader input, TextWriter output, CoreSettings settings)
    {
        byte[] reports = new byte[ReportSize * MaxReports];
        void* state = NativeMemory.Alloc(StateSize());
        int lineNumber = 1;
        try
        {
            using var header = Parse(input.ReadLine() ?? "");
            var fields = JsonFields.Object(header.RootElement, "trace header");
            if (fields.Count != 2 || !fields.TryGetValue("schemaVersion", out var version) ||
                version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int schema) || schema != 1 ||
                !fields.TryGetValue("transport", out var transport) || transport.ValueKind != JsonValueKind.String)
                throw new CliError("Expected a schemaVersion 1 trace header with transport.");
            uint format = transport.GetString() switch
            {
                "usb" => 1, "bluetooth" => 2,
                _ => throw new CliError("Expected 'usb' or 'bluetooth' transport for a rechargeable model.")
            };
            if (Init(state, format, &settings) != 1)
                throw new CliError("The native core rejected the profile.");

            ulong lastMs = 0;
            while (input.ReadLine() is { } line)
            {
                ++lineNumber;
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                using var entry = Parse(line);
                var fieldsAtTime = JsonFields.Object(entry.RootElement, "trace event");
                if (fieldsAtTime.Count != 2 || !fieldsAtTime.TryGetValue("ms", out var time) ||
                    time.ValueKind != JsonValueKind.Number || !time.TryGetUInt64(out ulong ms))
                    throw new CliError("Expected a nonnegative integer ms and one report or event.");

                int count;
                fixed (byte* events = reports)
                {
                    if (fieldsAtTime.TryGetValue("report", out var raw) && raw.ValueKind == JsonValueKind.String)
                    {
                        string hex = raw.GetString()!;
                        if (hex.Length is < 2 or > 294)
                            throw new CliError("Unexpected report length.");
                        byte[] packet = Convert.FromHexString(hex);
                        fixed (byte* bytes = packet)
                            count = Feed(state, ms, bytes, (nuint)packet.Length, events);
                    }
                    else if (fieldsAtTime.TryGetValue("event", out var kind) && kind.ValueKind == JsonValueKind.String)
                    {
                        int disconnect = kind.GetString() switch
                        {
                            "tick" => 0, "disconnect" => 1,
                            _ => throw new CliError("Expected a 'tick' or 'disconnect' event.")
                        };
                        count = Advance(state, ms, disconnect, events);
                    }
                    else
                        throw new CliError("Expected a hex report string or an event name.");
                }

                if (count == -1)
                    throw new CliError("Unexpected report ID, report length, or duplicate contact ID.");
                if (count == -2)
                    throw new CliError("Event timestamps must be nondecreasing.");
                Write(output, reports, ms, count);
                lastMs = ms;
            }

            fixed (byte* events = reports)
                Write(output, reports, lastMs, Advance(state, lastMs, 1, events));
        }
        catch (Exception ex) when (ex is CliError or JsonException or FormatException or DecoderFallbackException)
        {
            throw new CliError($"Trace line {lineNumber}: {ex.Message}");
        }
        finally
        {
            NativeMemory.Free(state);
        }
    }

    private static JsonDocument Parse(string line)
    {
        if (line.Length > 4096)
            throw new CliError("Trace lines are limited to 4096 characters.");
        return JsonDocument.Parse(line);
    }

    private static void Write(TextWriter output, byte[] reports, ulong ms, int count)
    {
        for (int index = 0; index < count; ++index)
        {
            var report = reports.AsSpan(index * ReportSize, ReportSize);
            output.WriteLine(JsonSerializer.Serialize(new
            {
                ms, buttons = report[1], dx = (sbyte)report[2], dy = (sbyte)report[3],
                vertical = BinaryPrimitives.ReadInt16LittleEndian(report[4..]),
                horizontal = BinaryPrimitives.ReadInt16LittleEndian(report[6..]),
                report = Convert.ToHexString(report)
            }));
        }
    }

    [LibraryImport("trackpadcore", EntryPoint = "tp_state_size")]
    private static partial nuint StateSize();

    [LibraryImport("trackpadcore", EntryPoint = "tp_init")]
    private static partial int Init(void* state, uint transport, CoreSettings* settings);

    [LibraryImport("trackpadcore", EntryPoint = "tp_feed")]
    private static partial int Feed(void* state, ulong ms, byte* packet, nuint length, byte* reports);

    [LibraryImport("trackpadcore", EntryPoint = "tp_advance")]
    private static partial int Advance(void* state, ulong ms, int disconnect, byte* reports);
}
