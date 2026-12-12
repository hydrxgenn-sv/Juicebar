using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using HidSharp.Reports;

namespace Juicebar.Core.Sources;

// Any brand: devices that publish their battery with the standard HID usages, the same ones the Linux kernel reads.
//   Generic Device Controls (0x06) / Battery Strength (0x20)
//   Battery System (0x85) / Relative State of Charge (0x64), Absolute State of Charge (0x65), Charging (0x44)
// Feature reports are requested directly; input reports are requested on Windows (HidD_GetInputReport).
// Bluetooth interfaces are skipped (the system source already reads them), and so are UPS units (page 0x84).
// On Linux the kernel already turns these into power supplies, read through UPower.
public sealed class StandardHidSource : IBatterySource
{
    const uint BatteryStrength = 0x00060020, RelativeCharge = 0x00850064, AbsoluteCharge = 0x00850065, Charging = 0x00850044;

    public string Name => "Standard HID battery (any brand)";
    public string Platforms => "Windows and macOS (on Linux the kernel provides it)";
    public bool IsSupported => !OperatingSystem.IsLinux();
    public TimeSpan Interval => TimeSpan.FromSeconds(30);

    readonly HashSet<(ushort, ushort)> answered = new();

    public IReadOnlyList<DeviceReading> Poll(HidInventory hid, StringBuilder? log)
    {
        var result = new List<DeviceReading>();
        foreach (HidCollection c in hid.All)
        {
            if (c.Descriptor == null || c.UsagePages.Contains(0x84) || IsBluetooth(c.Path)) continue;
            var reports = c.Descriptor.Reports.Where(r => r.ReportType is ReportType.Feature or ReportType.Input && HasBattery(r)).ToList();
            if (reports.Count == 0) continue;

            BatteryReading reading = BatteryReading.Fail(Loc.T("no_reply"));
            try
            {
                using HidFeature f = HidFeature.Open(c);
                foreach (Report r in reports.OrderBy(r => r.ReportType == ReportType.Feature ? 0 : 1))
                {
                    byte[]? buf = r.ReportType == ReportType.Feature ? f.Get(r.ReportID, r.Length) : f.GetInput(r.ReportID, r.Length);
                    log?.AppendLine($"  {c} {r.ReportType} report {r.ReportID:X2}: {HidIo.Hex(buf)}");
                    if (buf != null && Parse(r, buf) is { } b) { reading = b; break; }
                }
            }
            catch (Exception ex)
            {
                log?.AppendLine($"  {c} error: {ex.Message}");
                reading = BatteryReading.Fail(Loc.F("unavailable_err", ex.Message));
            }
            if (result.Any(d => d.Vid == c.Vid && d.Pid == c.Pid)) continue;   // one entry per device
            if (reading.HasPercent) answered.Add((c.Vid, c.Pid));
            else if (!answered.Contains((c.Vid, c.Pid))) continue;              // declares a battery but never gave a value
            result.Add(new DeviceReading
            {
                Id = $"hid:{c.Vid:x4}:{c.Pid:x4}",
                Name = c.Product.Length > 0 ? c.Product : Loc.F("name_hid_device", $"{c.Vid:X4}:{c.Pid:X4}"),
                Kind = KindOf(c, hid),
                Source = Name,
                Battery = reading,
                Vid = c.Vid,
                Pid = c.Pid,
            });
        }
        return result;
    }

    static bool HasBattery(Report r) =>
        r.DataItems.Any(d => d.IsVariable && !d.IsConstant && (d.Usages.ContainsValue(BatteryStrength) ||
                             d.Usages.ContainsValue(RelativeCharge) || d.Usages.ContainsValue(AbsoluteCharge)));

    static bool IsBluetooth(string path)
    {
        string p = path.ToLowerInvariant();
        return p.Contains("00001124-0000-1000-8000-00805f9b34fb") || p.Contains("00001812-0000-1000-8000-00805f9b34fb");
    }

    // Percent from the report, or null when the value is missing or outside its declared range.
    static BatteryReading? Parse(Report r, byte[] buf)
    {
        int pct = -1;
        bool charging = false;
        r.Read(buf, 0, (buffer, bitOffset, item, _) =>
        {
            for (int e = 0; e < item.ElementCount; e++)
            {
                uint usage = item.Usages.GetValuesFromIndex(Math.Min(e, item.Usages.Count - 1)).FirstOrDefault();
                int v = item.ReadLogical(buffer, bitOffset, e);
                if (usage is BatteryStrength or RelativeCharge or AbsoluteCharge && pct < 0)
                {
                    int min = item.LogicalMinimum, max = item.LogicalMaximum;
                    if (max > min && v >= min && v <= max) pct = (int)Math.Round((v - min) * 100.0 / (max - min));
                }
                else if (usage == Charging) charging = v != 0;
            }
        });
        return pct < 0 ? null : BatteryReading.Level(pct, charging);
    }

    static DeviceKind KindOf(HidCollection c, HidInventory hid)
    {
        DeviceKind k = Run.KindFromName(c.Product);
        if (k != DeviceKind.Other) return k;
        var usages = hid.All.Where(x => x.Vid == c.Vid && x.Pid == c.Pid).SelectMany(x => x.Usages).ToHashSet();
        if (usages.Contains(0x00010002)) return DeviceKind.Mouse;
        if (usages.Contains(0x00010004) || usages.Contains(0x00010005)) return DeviceKind.Controller;
        if (usages.Contains(0x00010006)) return DeviceKind.Keyboard;
        if (usages.Contains(0x000B0005)) return DeviceKind.Headset;   // Telephony: headset
        return DeviceKind.Other;
    }
}

// Windows: Xbox and other XInput controllers, through XInput (part of Windows, no driver or app needed).
// XInput only gives four steps (empty, low, medium, full), so the level is approximate.
public sealed class XInputSource : IBatterySource
{
    public string Name => "XInput controllers (Xbox)";
    public string Platforms => "Windows";
    public bool IsSupported => OperatingSystem.IsWindows();
    public TimeSpan Interval => TimeSpan.FromSeconds(30);

    public IReadOnlyList<DeviceReading> Poll(HidInventory hid, StringBuilder? log)
    {
        var result = new List<DeviceReading>();
        if (!OperatingSystem.IsWindows()) return result;
        for (uint i = 0; i < 4; i++)
        {
            if (!Win.Battery(i, out byte type, out byte level)) continue;
            log?.AppendLine($"  slot {i}: type {type}, level {level}");
            if (type == 0 || type == 1) continue;   // disconnected or wired (no battery)
            int pct = level switch { 0 => 5, 1 => 25, 2 => 60, _ => 100 };
            result.Add(new DeviceReading
            {
                Id = $"xinput:{i}",
                Name = Loc.F("name_xinput", i + 1),
                Kind = DeviceKind.Controller,
                Source = Name,
                Battery = BatteryReading.Level(pct, approximate: true),
            });
        }
        return result;
    }

    [SupportedOSPlatform("windows")]
    static class Win
    {
        [StructLayout(LayoutKind.Sequential)]
        struct XINPUT_BATTERY_INFORMATION { public byte BatteryType; public byte BatteryLevel; }

        [DllImport("xinput1_4.dll")]
        static extern uint XInputGetBatteryInformation(uint userIndex, byte devType, out XINPUT_BATTERY_INFORMATION info);

        public static bool Battery(uint index, out byte type, out byte level)
        {
            type = level = 0;
            try
            {
                if (XInputGetBatteryInformation(index, 0, out var info) != 0) return false;   // 0 = gamepad
                type = info.BatteryType;
                level = info.BatteryLevel;
                return true;
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
        }
    }
}
