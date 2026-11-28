using System.Runtime.InteropServices;

namespace TrackpadCtl;

internal sealed record Trackpad(string Id, string Model, string Transport, bool Present, bool? Started,
    uint? ProblemCode, string? Service, string[] Filters)
{
    public string[] PotentialConflicts => Filters.Append(Service)
        .Where(name => name is not null && !name.Equals("HidUsb", StringComparison.OrdinalIgnoreCase) &&
                       !name.Equals("HidBth", StringComparison.OrdinalIgnoreCase))
        .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public object Status() => new
    {
        id = Id, model = Model, transport = Transport, present = Present, started = Started,
        problemCode = ProblemCode, service = Service, filters = Filters,
        potentialConflicts = PotentialConflicts, batteryPercent = (int?)null, batteryStatus = "unavailable"
    };
}

internal static unsafe partial class Devices
{
    private const uint PresentOnly = 0x100;
    private const uint BufferSmall = 0x1a;
    private const uint NoSuchDevnode = 0x0d;
    private const uint NoSuchValue = 0x25;
    private const uint HardwareId = 2, Service = 5, UpperFilters = 0x12, LowerFilters = 0x13;
    private const string BluetoothHid = @"BTHENUM\{00001124-0000-1000-8000-00805F9B34FB}_";

    public static Trackpad[] List()
    {
        for (int retry = 0; retry < 5; ++retry)
        {
            uint result = ListSize(out uint chars, null, PresentOnly);
            Check(result, "size the present-device list");
            if (chars == 0)
                return [];
            char[] buffer = new char[chars];
            fixed (char* ids = buffer)
                result = ListIds(null, ids, chars, PresentOnly);
            if (result == BufferSmall)
                continue;
            Check(result, "read the present-device list");
            return Split(buffer).Where(Candidate).Select(id => Locate(id, allowDisconnected: false)).OfType<Trackpad>()
                .OrderBy(device => device.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        throw new CliError("Windows device inventory changed repeatedly during discovery. Retry the command.");
    }

    public static Trackpad Require(string id)
    {
        if (id.Length >= 200 || id.Contains('\0') || !Candidate(id) || Locate(id, allowDisconnected: true) is not { } device)
            throw new CliError("No supported Magic Trackpad with that device instance ID is known to Windows.");
        return device;
    }

    private static bool Candidate(string id) => id.StartsWith(@"USB\VID_05AC&PID_", StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith(BluetoothHid, StringComparison.OrdinalIgnoreCase);

    private static Trackpad? Locate(string id, bool allowDisconnected)
    {
        uint result = LocateNode(out uint node, id, 0);
        bool present = result == 0;
        if (result == NoSuchDevnode && allowDisconnected)
            result = LocateNode(out node, id, 1);
        if (result == NoSuchDevnode)
            return null;
        Check(result, "locate a trackpad device node");

        foreach (string hardwareId in Property(node, HardwareId))
        {
            (string model, string transport) = hardwareId.ToUpperInvariant() switch
            {
                @"USB\VID_05AC&PID_0265&MI_01" => ("Lightning", "usb"),
                @"USB\VID_05AC&PID_0324&MI_01" => ("USB-C", "usb"),
                BluetoothHid + "VID&000205AC_PID&030E" => ("2011 AA", "bluetooth"),
                BluetoothHid + "VID&0001004C_PID&0265" => ("Lightning", "bluetooth"),
                BluetoothHid + "VID&0001004C_PID&0324" => ("USB-C", "bluetooth"),
                _ => ("", "")
            };
            if (model.Length == 0)
                continue;

            bool? started = null;
            uint? problem = null;
            if (present)
            {
                result = NodeStatus(out uint status, out uint code, node, 0);
                if (result == NoSuchDevnode)
                    return null;
                Check(result, "read trackpad device status");
                started = (status & 8) != 0;
                problem = code;
            }
            return new(id, model, transport, present, started, problem, Property(node, Service).FirstOrDefault(),
                [.. Property(node, UpperFilters), .. Property(node, LowerFilters)]);
        }
        return null;
    }

    private static string[] Property(uint node, uint property)
    {
        uint bytes = 0;
        for (int retry = 0; retry < 3; ++retry)
        {
            char[] buffer = new char[(bytes + 1) / 2];
            uint result;
            fixed (char* value = buffer)
                result = NodeProperty(node, property, out _, value, ref bytes, 0);
            if (result is NoSuchValue or NoSuchDevnode)
                return [];
            if (result == BufferSmall)
                continue;
            Check(result, "read a trackpad device property");
            return Split(buffer.AsSpan(0, checked((int)(bytes / 2))));
        }
        throw new CliError("A Windows device property changed repeatedly during discovery. Retry the command.");
    }

    private static string[] Split(ReadOnlySpan<char> buffer) =>
        buffer.ToString().Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private static void Check(uint result, string operation)
    {
        if (result != 0)
            throw new CliError($"Windows could not {operation} (Configuration Manager 0x{result:X}).");
    }

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_ID_List_SizeW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint ListSize(out uint length, string? filter, uint flags);

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_ID_ListW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint ListIds(string? filter, char* buffer, uint length, uint flags);

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Locate_DevNodeW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint LocateNode(out uint node, string id, uint flags);

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_DevNode_Status")]
    private static partial uint NodeStatus(out uint status, out uint problem, uint node, uint flags);

    [LibraryImport("cfgmgr32.dll", EntryPoint = "CM_Get_DevNode_Registry_PropertyW")]
    private static partial uint NodeProperty(uint node, uint property, out uint type, char* value, ref uint bytes, uint flags);
}
