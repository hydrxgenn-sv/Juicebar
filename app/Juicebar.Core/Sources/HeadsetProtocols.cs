namespace Juicebar.Core.Sources;

// Battery protocols of wireless headsets, read straight from their USB dongles (no vendor software, no HeadsetControl).
// Byte layouts come from HeadsetControl (Sapd/HeadsetControl, lib/devices) and BatteryHub; only the protocol facts
// were used, not their code. All requests are status queries. Offsets marked "hidapi" apply to buffers without
// the leading 0 of unnumbered reports (HidCollection.Strip), as in HeadsetControl.
public static class HeadsetProtocols
{
    static (ushort, ushort)[] Ids(ushort vid, params ushort[] pids) => pids.Select(p => (vid, p)).ToArray();

    // Logitech G headsets: HID++ with fixed feature indexes, answer = battery voltage in mV ([4..5]), [6] = 3 when charging.
    static readonly (int, int)[] G533Curve = { (4200, 100), (3850, 50), (3790, 30), (3750, 20), (3680, 5), (3330, 0) };
    static readonly (int, int)[] G535Curve = { (4175, 100), (3817, 50), (3766, 30), (3730, 20), (3664, 5), (3310, 0) };
    static readonly (int, int)[] G933Curve = { (4100, 100), (3950, 80), (3850, 60), (3750, 40), (3650, 20), (3500, 10), (3300, 5), (3150, 0) };
    static readonly (int, int)[] GProCurve = { (4150, 100), (3830, 50), (3780, 30), (3740, 20), (3670, 5), (3320, 0) };

    static readonly Dictionary<ushort, (byte Feature, byte Function, (int, int)[] Curve)> Logitech = new()
    {
        [0x0A66] = (0x07, 0x01, G533Curve),                                    // G533
        [0x0AC4] = (0x05, 0x0D, G535Curve),                                    // G535
        [0x0A5C] = (0x08, 0x0A, G933Curve), [0x0A89] = (0x08, 0x0A, G933Curve), // G633, G635
        [0x0A5B] = (0x08, 0x0A, G933Curve), [0x0A87] = (0x08, 0x0A, G933Curve), // G933, G935
        [0x0AB5] = (0x08, 0x0A, G933Curve), [0x0AFE] = (0x08, 0x0A, G933Curve), [0x0B1F] = (0x08, 0x0A, G933Curve), // G733
        [0x0AA7] = (0x06, 0x0D, GProCurve), [0x0AAA] = (0x06, 0x0D, GProCurve), [0x0ABA] = (0x06, 0x0D, GProCurve), // G PRO / PRO X
        [0x0AFB] = (0x06, 0x0D, GProCurve), [0x0AFC] = (0x06, 0x0D, GProCurve),
    };

    // SteelSeries Arctis Nova 7 models that report 0-4 steps instead of a percentage.
    static readonly HashSet<ushort> NovaSteps = new() { 0x2202, 0x2206, 0x220A, 0x223A, 0x227A, 0x22A4 };

    // HyperX Cloud Flight: battery voltage to percent (HeadsetControl's fitted curve).
    static int FlightPercent(int mv)
    {
        if (mv <= 3648) return (int)Math.Round(0.00125 * mv);
        if (mv > 3975) return 100;
        double v = mv;
        double p = 2.547505e-8 * v * v * v * v - 3.900299e-4 * v * v * v + 2.238321 * v * v - 5706.256 * v + 5452299;
        return (int)Math.Round(Math.Clamp(p, 0, 100));
    }

    public static IReadOnlyList<VendorProtocol> All { get; } = new[]
    {
        // ---- SteelSeries (VID 1038) ----

        // Arctis 1, 1 Xbox, 7X, 7P: output 06 12 on FF43:0202 (interface 3); [2] = 1 offline, [3] = percent.
        new VendorProtocol
        {
            Key = "arctis", Name = "SteelSeries Arctis", Kind = DeviceKind.Headset,
            Devices = Ids(0x1038, 0x12B3, 0x12B6, 0x12D7, 0x12D5),
            Collection = c => c.HasUsage(0xFF43, 0x0202),
            Read = x =>
            {
                byte[]? r = Hx.OutIn(x.C, new byte[] { 0x06, 0x12 }, 1000, b => b.Length >= 4 && b[0] == 0x06);
                x.Trace("battery 06 12", r);
                if (r == null) return null;
                return r[2] == 1 || r[3] > 100 ? Hx.Off() : BatteryReading.Level(r[3]);
            },
        },
        // Arctis 7, 7 2019, Pro 2019, Pro GameDAC: output 06 18 on FF43:0202 (interface 5); [2] = percent.
        new VendorProtocol
        {
            Key = "arctis", Name = "SteelSeries Arctis 7", Kind = DeviceKind.Headset,
            Devices = Ids(0x1038, 0x1260, 0x12AD, 0x1252, 0x1280),
            Collection = c => c.HasUsage(0xFF43, 0x0202),
            Read = x =>
            {
                byte[]? r = Hx.OutIn(x.C, new byte[] { 0x06, 0x18 }, 1000, b => b.Length >= 3 && b[0] == 0x06);
                x.Trace("battery 06 18", r);
                if (r == null) return null;
                return r[2] > 100 ? Hx.Off() : BatteryReading.Level(r[2]);
            },
        },
        // Arctis 9 (interface 0): output 00 20; hidapi [3] = 0x64..0x9A -> 0..100 %, [4] = 1 charging.
        new VendorProtocol
        {
            Key = "arctis", Name = "SteelSeries Arctis 9", Kind = DeviceKind.Headset,
            Devices = Ids(0x1038, 0x12C2),
            Collection = c => c.OnInterface(0) && c.MaxOut >= 2 && c.MaxIn >= 5,
            Read = x =>
            {
                byte[]? d = Hx.OutInStripped(x.C, new byte[] { 0x00, 0x20 }, 1000, b => b.Length >= 5);
                x.Trace("battery 00 20", d);
                if (d == null) return null;
                if (d[3] < 0x64) return Hx.Off();
                int pct = (Math.Min((int)d[3], 0x9A) - 0x64) * 100 / (0x9A - 0x64);
                return BatteryReading.Level(pct, charging: d[4] == 1);
            },
        },
        // Arctis 7+ family (FFC0:0001): output 00 B0; hidapi [1] = 1 offline, [2] = 0-4 steps, [3] = 1 charging.
        new VendorProtocol
        {
            Key = "arctis", Name = "SteelSeries Arctis 7+", Kind = DeviceKind.Headset,
            Devices = Ids(0x1038, 0x220E, 0x2212, 0x2216, 0x2236),
            Collection = c => c.HasUsage(0xFFC0, 0x0001),
            Read = x =>
            {
                byte[]? d = Hx.OutInStripped(x.C, new byte[] { 0x00, 0xB0 }, 1000, b => b.Length >= 4);
                x.Trace("battery 00 B0", d);
                if (d == null) return null;
                if (d[1] == 1) return Hx.Off();
                return BatteryReading.Level(Math.Min(100, d[2] * 25), charging: d[3] == 1, approximate: true);
            },
        },
        // Arctis Nova 7 family (FFC0:0001): output 00 B0; hidapi [3] = 0 offline, 1/2 charging; [2] = percent or 0-4 steps.
        new VendorProtocol
        {
            Key = "arctis", Name = "SteelSeries Arctis Nova 7", Kind = DeviceKind.Headset,
            Devices = Ids(0x1038, 0x2202, 0x22A1, 0x227E, 0x2206, 0x2258, 0x229E, 0x22AD, 0x223A, 0x22A9, 0x227A, 0x22A4, 0x22A5, 0x220A, 0x22A7, 0x2298),
            Collection = c => c.HasUsage(0xFFC0, 0x0001),
            Read = x =>
            {
                byte[]? d = Hx.OutInStripped(x.C, new byte[] { 0x00, 0xB0 }, 1000, b => b.Length >= 4);
                x.Trace("battery 00 B0", d);
                if (d == null) return null;
                if (d[3] == 0) return Hx.Off();
                bool steps = NovaSteps.Contains(x.Pid);
                int pct = steps ? Math.Min(100, d[2] * 25) : d[2];
                return BatteryReading.Level(pct, charging: d[3] is 1 or 2, approximate: steps);
            },
        },
        // Arctis Nova 5 / 5X / 3P / 3X (FFC0:0001): output 00 B0; hidapi [1] = 2 offline, [3] = percent, [4] = 1 charging.
        new VendorProtocol
        {
            Key = "arctis", Name = "SteelSeries Arctis Nova", Kind = DeviceKind.Headset,
            Devices = Ids(0x1038, 0x2232, 0x2253, 0x2269, 0x226D),
            Collection = c => c.HasUsage(0xFFC0, 0x0001),
            Read = x =>
            {
                byte[]? d = Hx.OutInStripped(x.C, new byte[] { 0x00, 0xB0 }, 1000, b => b.Length >= 5);
                x.Trace("battery 00 B0", d);
                if (d == null) return null;
                if (d[1] == 2 || d[3] > 100) return Hx.Off();
                return BatteryReading.Level(d[3], charging: d[4] == 1);
            },
        },
        // Arctis Nova Pro Wireless base station (interface 4): output 06 B0, 31 bytes; [15] 1 offline, 2 charging;
        // [6] = 0-8 steps.
        new VendorProtocol
        {
            Key = "arctis", Name = "SteelSeries Arctis Nova Pro Wireless", Kind = DeviceKind.Headset,
            Devices = Ids(0x1038, 0x12E0, 0x12E5),
            Collection = c => c.OnInterface(4) && c.MaxOut >= 31,
            Read = x =>
            {
                byte[]? r = Hx.OutIn(x.C, Hx.Packet(31, 0x06, 0xB0), 1000, b => b.Length >= 16 && b[0] == 0x06 && b[1] == 0xB0);
                x.Trace("battery 06 B0", r);
                if (r == null) return null;
                if (r[15] == 1) return Hx.Off();
                return BatteryReading.Level(Math.Min(100, r[6] * 100 / 8), charging: r[15] == 2, approximate: true);
            },
        },

        // ---- HyperX ----

        // Cloud II Wireless (HP VID 03F0), FF90:0303: 06 FF BB <cmd>; answer echoes the header,
        // cmd 02 -> [7] = percent, cmd 03 -> [4] = 1 charging.
        new VendorProtocol
        {
            Key = "hyperx", Name = "HyperX Cloud II Wireless", Kind = DeviceKind.Headset,
            Devices = Ids(0x03F0, 0x0696, 0x018B),
            Collection = c => c.HasUsage(0xFF90, 0x0303),
            Read = x =>
            {
                byte[]? Ask(byte cmd) => Hx.OutIn(x.C, Hx.Packet(52, 0x06, 0xFF, 0xBB, cmd, 0x00), 1000,
                    b => b.Length >= 8 && b[0] == 0x06 && b[1] == 0xFF && b[2] == 0xBB && b[3] == cmd);
                byte[]? level = Ask(0x02);
                x.Trace("battery 06 FF BB 02", level);
                if (level == null || level[7] > 100) return null;
                byte[]? charge = Ask(0x03);
                x.Trace("charging 06 FF BB 03", charge);
                return BatteryReading.Level(level[7], charging: charge != null && charge[4] == 1);
            },
        },
        // Cloud Alpha Wireless (03F0:098D): 21 BB 03 -> [3] = 1 offline; 21 BB 0C -> [3] = 1 charging; 21 BB 0B -> [3] = percent.
        new VendorProtocol
        {
            Key = "hyperx", Name = "HyperX Cloud Alpha Wireless", Kind = DeviceKind.Headset,
            Devices = Ids(0x03F0, 0x098D),
            Collection = c => c.MaxOut >= 31 && c.MaxIn >= 4,
            Read = x =>
            {
                byte[]? Ask(byte cmd) => Hx.OutIn(x.C, Hx.Packet(31, 0x21, 0xBB, cmd), 1000,
                    b => b.Length >= 4 && b[0] == 0x21 && b[1] == 0xBB && b[2] == cmd);
                byte[]? conn = Ask(0x03);
                x.Trace("link 21 BB 03", conn);
                if (conn == null) return null;
                if (conn[3] == 1) return Hx.Off();
                byte[]? charge = Ask(0x0C);
                byte[]? level = Ask(0x0B);
                x.Trace("battery 21 BB 0B", level);
                if (level == null || level[3] > 100) return null;
                return BatteryReading.Level(level[3], charging: charge != null && charge[3] == 1);
            },
        },
        // Cloud Flight (0951:16C4, 1723): 21 FF 05 -> millivolts at [3..4]; above 4107 mV it is charging.
        new VendorProtocol
        {
            Key = "hyperx", Name = "HyperX Cloud Flight", Kind = DeviceKind.Headset,
            Devices = Ids(0x0951, 0x16C4, 0x1723),
            Collection = c => c.MaxOut >= 20 && c.MaxIn >= 5,
            Read = x =>
            {
                byte[]? r = Hx.OutInStripped(x.C, Hx.Packet(20, 0x21, 0xFF, 0x05), 1000, b => b.Length >= 5);
                x.Trace("voltage 21 FF 05", r);
                if (r == null) return null;
                int mv = (r[3] << 8) | r[4];
                if (mv == 0) return Hx.Off();
                if (mv > 0x100B) return new BatteryReading { Charging = true, Status = Loc.T("charging") };
                return BatteryReading.Level(FlightPercent(mv), approximate: true);
            },
        },
        // Cloud Alpha 2 Wireless (03F0:08BE), FF13:FF00: 52 01 -> answer 53 01, [2] = 0 offline;
        // 50 02 -> answer 51 02, [2] = percent, [3] = charging.
        new VendorProtocol
        {
            Key = "hyperx", Name = "HyperX Cloud Alpha 2 Wireless", Kind = DeviceKind.Headset,
            Devices = Ids(0x03F0, 0x08BE),
            Collection = c => c.HasUsage(0xFF13, 0xFF00),
            Read = x =>
            {
                byte[]? conn = Hx.OutIn(x.C, Hx.Packet(Math.Max(2, x.C.MaxOut), 0x52, 0x01), 1000, b => b.Length >= 3 && b[0] == 0x53 && b[1] == 0x01);
                x.Trace("link 52 01", conn);
                if (conn == null) return null;
                if (conn[2] == 0) return Hx.Off();
                byte[]? r = Hx.OutIn(x.C, Hx.Packet(Math.Max(2, x.C.MaxOut), 0x50, 0x02), 1000, b => b.Length >= 4 && b[0] == 0x51 && b[1] == 0x02);
                x.Trace("battery 50 02", r);
                return r == null || r[2] > 100 ? null : BatteryReading.Level(r[2], charging: r[3] != 0);
            },
        },

        // ---- Logitech G (VID 046D) ----

        // HID++ long report 11 FF <feature> <function>; [2] = FF means the headset is off.
        new VendorProtocol
        {
            Key = "logitech-headset", Name = "Logitech G headset", Kind = DeviceKind.Headset,
            Devices = Ids(0x046D, Logitech.Keys.ToArray()),
            Collection = c => c.HasUsage(0xFF43, 0x0202) || (c.Pid == 0x0AC4 && c.HasUsage(0x000C, 0x0001) && c.OnInterface(3) && c.MaxOut >= 20),
            Read = x =>
            {
                var (feature, function, curve) = Logitech[x.Pid];
                byte[]? r = Hx.OutIn(x.C, Hx.Packet(20, 0x11, 0xFF, feature, function), 1000,
                    b => b.Length >= 7 && b[0] == 0x11 && b[1] == 0xFF && ((b[2] == feature && b[3] == function) || b[2] == 0xFF));
                x.Trace($"battery 11 FF {feature:X2} {function:X2}", r);
                if (r == null) return null;
                if (r[2] == 0xFF) return Hx.Off();
                int mv = (r[4] << 8) | r[5];
                if (mv < curve[^1].Item1) return Hx.Off();   // below the curve: off or not a real reading
                return BatteryReading.Level(Hx.FromCurve(mv, curve), charging: r[6] == 3, approximate: true);
            },
        },
        // Astro A50 gen 5 (046D:0B1C), FF32:0074: 02 0C 03 00 06 0C -> [6] = percent, [8] = docked / charging.
        new VendorProtocol
        {
            Key = "astro", Name = "Astro A50", Kind = DeviceKind.Headset,
            Devices = Ids(0x046D, 0x0B1C),
            Collection = c => c.HasUsage(0xFF32, 0x0074),
            Read = x =>
            {
                byte[]? r = Hx.OutIn(x.C, Hx.Packet(Math.Max(6, x.C.MaxOut), 0x02, 0x0C, 0x03, 0x00, 0x06, 0x0C), 1000,
                    b => b.Length >= 9 && b[0] == 0x02 && b[1] == 0x0C && b[2] > 3 && b[4] == 0x06);
                x.Trace("battery 02 0C 06", r);
                return r == null || r[6] > 100 ? null : BatteryReading.Level(r[6], charging: r[8] != 0);
            },
        },

        // ---- Corsair (VID 1B1C) ----

        // Void Wireless V2, Virtuoso MAX, HS80 MAX receivers (interface 4): 00 02 09 02 0F;
        // hidapi [4..5] = battery in tenths of a percent (1-1000). Sometimes needs a second ask.
        new VendorProtocol
        {
            Key = "corsair-v2", Name = "Corsair wireless headset", Kind = DeviceKind.Headset,
            Devices = Ids(0x1B1C, 0x2A08, 0x2A02, 0x0A97),
            Collection = c => c.OnInterface(4) && c.MaxOut >= 6 && c.MaxIn >= 6,
            Read = x =>
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    // Answer from target 09: [1] = 01, [2] = 02, [3] = 00 (status OK).
                    byte[]? d = Hx.OutInStripped(x.C, Hx.Packet(65, 0x00, 0x02, 0x09, 0x02, 0x0F), 1000,
                        b => b.Length >= 6 && b[1] == 0x01 && b[2] == 0x02 && b[3] == 0x00);
                    x.Trace("battery 02 09 02 0F", d);
                    if (d == null) return null;
                    int v = d[4] | (d[5] << 8);
                    if (v > 0 && v <= 1000) return BatteryReading.Level((v + 5) / 10);
                }
                return null;
            },
        },

        // ---- Sony INZONE (VID 054C) ----

        // H5 (0EBF, FF04:0002) and H9 II (0FA8, FF04:0001): 02 0C 01 00 FC 08 96 C3 41 04 01 <tid> 00 <sum of bytes 6-12>;
        // answer [13] = charging, [14] = percent (FF = headset off).
        new VendorProtocol
        {
            Key = "inzone", Name = "Sony INZONE", Kind = DeviceKind.Headset,
            Devices = Ids(0x054C, 0x0EBF, 0x0FA8),
            Collection = c => c.HasUsage(0xFF04, 0x0002) || c.HasUsage(0xFF04, 0x0001),
            Read = x =>
            {
                byte[] req = Hx.Packet(Math.Max(14, x.C.MaxOut), 0x02, 0x0C, 0x01, 0x00, 0xFC, 0x08, 0x96, 0xC3, 0x41, 0x04, 0x01, 0x02, 0x00);
                req[13] = (byte)Hx.Sum(req, 6, 7);
                // Only the answer to this request: the dongle also pushes other events (volume, chat mix) on report 02.
                byte[]? r = Hx.OutIn(x.C, req, 1500, b => b.Length >= 15 && b[0] == 0x02 && b[2] == 0x04 && b[3] == 0xFF &&
                    b[6] == 0x96 && b[7] == 0xC3 && (b[8] >> 4) == 1 && b[9] == 0x04 && (b[10] == 0x10 || b[10] == 0xA0) &&
                    b[11] == 0x02 && b[12] == 0x00);
                x.Trace("battery 02 0C", r);
                if (r == null) return null;
                if (r[14] == 0xFF) return Hx.Off();
                return r[14] > 100 ? null : BatteryReading.Level(r[14], charging: r[13] != 0);
            },
        },

        // ---- Budget 2.4 GHz headsets: the "55 65" dongle protocol ----

        // MCHOSE X9 / V9 Turbo+, ATK N9 V2, VXE V1, Havit H2039BG. Report 55 on FF90:0001, 64 bytes each way.
        // 55 65 01 -> 55 65 <percent> <state: 02 battery, 03 charging, 04 full, 1A headset gone>; 55 0A = headset off.
        new VendorProtocol
        {
            Key = "h5565", Name = "Wireless headset", Kind = DeviceKind.Headset,
            Devices = new (ushort, ushort)[] { (0x3837, 0x6045), (0x3837, 0x600A), (0x373B, 0x1262), (0x373B, 0x12D4), (0x373B, 0x12D6), (0x10D6, 0x0016), (0x10D6, 0xB011) },
            Collection = c => c.HasUsage(0xFF90, 0x0001) && c.MaxIn >= 64 && c.MaxOut >= 64,
            Read = x =>
            {
                byte[]? r = Hx.OutIn(x.C, Hx.Packet(64, 0x55, 0x65, 0x01), 1500,
                    b => b.Length >= 4 && b[0] == 0x55 && (b[1] == 0x0A || (b[1] == 0x65 && b[3] is 0x02 or 0x03 or 0x04 or 0x1A)));
                x.Trace("battery 55 65", r);
                if (r == null) return null;
                if (r[1] == 0x0A || r[3] == 0x1A) return Hx.Off();
                if (r[3] == 0x04) return BatteryReading.Level(r[2] is > 0 and <= 100 ? r[2] : 100, full: true);
                if (r[3] is 0x02 or 0x03 && r[2] <= 100) return BatteryReading.Level(r[2], charging: r[3] == 0x03);
                return null;
            },
        },
    };
}
