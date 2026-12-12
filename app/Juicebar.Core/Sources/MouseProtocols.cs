namespace Juicebar.Core.Sources;

// Battery protocols of wireless mice and keyboards from many brands, read straight from their receivers.
// Every request below only asks for status. Byte layouts were taken from these open-source projects
// (protocol facts only, no code): BatteryHub (krisgfx9/Wireless-Device-Battery-Monitor), mouse_m908,
// m913-ctl, OpenMouse-Project/mouse-protocol, korkje/mxw and rivalcfg.
public static class MouseProtocols
{
    static (ushort, ushort)[] Ids(ushort vid, params ushort[] pids) => pids.Select(p => (vid, p)).ToArray();

    // 17-byte frame of the Areson / Compx family: [08][cmd][0 ...][0x55 - sum(bytes 0..15)].
    static byte[] Frame17(byte cmd)
    {
        var p = new byte[17];
        p[0] = 0x08;
        p[1] = cmd;
        p[16] = (byte)(0x55 - Hx.Sum(p, 0, 16));
        return p;
    }

    public static IReadOnlyList<VendorProtocol> All { get; } = new[]
    {
        // Redragon M913 Impact Elite, M808 Storm Pro, M915RGB-WL, M686 (Areson receivers, VID 25A7).
        // Feature report 08 on FF02:0002; the receiver answers with input report 09 on FF01:0000:
        //   [09][04][..][..][..][..][level 0-10][charging][..][checksum], the 17 bytes sum to 0x55.
        new VendorProtocol
        {
            Key = "areson", Name = "Redragon wireless mouse", Kind = DeviceKind.Mouse, GenericProductName = true,
            Devices = Ids(0x25A7, 0xFA07, 0xFA08, 0xFA34, 0xFA35),
            Collection = c => c.HasUsage(0xFF02, 0x0002) && c.MaxFeature >= 17,
            Read = x =>
            {
                var readers = x.Siblings.Where(c => c.HasUsage(0xFF01, 0x0000) && c.MaxIn >= 17).ToList();
                if (readers.Count == 0) readers = x.Siblings.Where(c => c.MaxIn >= 17).ToList();
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    byte[]? r = Hx.FeatureThenInput(x.C, readers, Frame17(0x04), 1800, b =>
                        b.Length >= 17 && b[0] == 0x09 && b[1] == 0x04 && b[2] == 0 && (Hx.Sum(b, 0, 17) & 0xFF) == 0x55 && b[6] <= 10);
                    x.Trace("GetPower 08 04", r);
                    if (r != null) return BatteryReading.Level(r[6] * 10, charging: r[7] != 0);
                    Thread.Sleep(200);
                }
                return null;
            },
        },

        // Redragon M693 and Fantech Helios Go XD5 (25A7:FA7B cable, FA7C receiver): same request,
        // but the answer carries a plain percentage: [08][04][..][..][..][..][percent][charging].
        new VendorProtocol
        {
            Key = "fantech", Name = "Redragon / Fantech wireless mouse", Kind = DeviceKind.Mouse, GenericProductName = true,
            Devices = Ids(0x25A7, 0xFA7B, 0xFA7C),
            Collection = c => c.MaxFeature >= 17,
            Read = x =>
            {
                static bool Ok(byte[] b) => b.Length >= 8 && b[1] == 0x04 && b[6] >= 1 && b[6] <= 100 && b[7] <= 1;
                var readers = x.Siblings.Where(c => c.MaxIn >= 6).ToList();
                byte[]? r = Hx.FeatureThenInput(x.C, readers, Frame17(0x04), 1500, Ok);
                x.Trace("battery 08 04", r);
                if (r == null)
                {
                    // Some firmware answers in the feature report itself.
                    using var f = HidFeature.Open(x.C);
                    byte[] g = f.Get(0x08, 17);
                    x.Trace("feature 08", g);
                    if (Ok(g)) r = g;
                }
                return r == null ? null : BatteryReading.Level(r[6], charging: r[7] == 1);
            },
        },

        // Redragon M690 Pro, M602-KS (Sinowealth receiver 258A:002F / 002E, a PID other brands share too, so the
        // answers are validated). Feature report 05 on FF00:0001, 8 bytes, no input or output reports:
        //   05 80 -> link, byte 2 = 1 when the mouse is linked     05 90 -> byte 2 = 0x11, byte 3 = percent
        new VendorProtocol
        {
            Key = "sinowealth", Name = "Redragon wireless mouse", Kind = DeviceKind.Mouse, GenericProductName = true,
            Devices = Ids(0x258A, 0x002F),   // 002E (cable) answers differently and has another report layout
            Collection = c => c.HasUsage(0xFF00, 0x0001) && c.MaxFeature == 8 && c.MaxIn == 0 && c.MaxOut == 0,
            Read = x =>
            {
                byte[] link = Hx.Feature(x.C, Hx.Packet(8, 0x05, 0x80), 100, 0x05, 8);
                x.Trace("link 05 80", link);
                if (link[0] != 0x05 || link[1] != 0x80) return null;
                if (link[2] != 1) return Hx.Asleep();
                byte[] bat = Hx.Feature(x.C, Hx.Packet(8, 0x05, 0x90), 100, 0x05, 8);
                x.Trace("battery 05 90", bat);
                return bat[0] == 0x05 && bat[1] == 0x90 && bat[2] == 0x11 && bat[3] <= 100 ? BatteryReading.Level(bat[3]) : null;
            },
        },

        // Evision receivers (VID 320F): Redragon K1NG M999 (226F), ATK / VGN keyboards (5088, 5055), AJAZZ AK992 (50C3).
        // Output report 04 on FF1C:0092: [04][seq lo][seq hi][1A][02][0 ...]
        // Input report 04:                [04][seq lo][seq hi][1A][02][00][00][..][percent][state 1/2 = charging]
        new VendorProtocol
        {
            Key = "evision", Name = "Redragon wireless mouse", Kind = DeviceKind.Mouse,
            Devices = Ids(0x320F, 0x226F, 0x5088, 0x5055, 0x50C3),
            KindOf = pid => pid == 0x226F ? DeviceKind.Mouse : DeviceKind.Keyboard,
            GenericProductName = false,
            Collection = c => c.HasUsage(0xFF1C, 0x0092) && c.MaxOut >= 10,
            Read = x =>
            {
                // Byte 4 depends on the receiver: 02 Redragon M999, 06 VGN / VXE keyboards, 00 ATK and AJAZZ.
                // Keyboard receivers answer about a second later.
                string product = x.C.Product.ToUpperInvariant();
                byte sub = x.Pid == 0x226F ? (byte)0x02 : product.StartsWith("VGN") || product.StartsWith("VXE") ? (byte)0x06 : (byte)0x00;
                int timeout = x.Pid == 0x226F ? 1000 : 2500;
                ushort seq = (ushort)Random.Shared.Next(1, 0xFFFF);
                byte lo = (byte)seq, hi = (byte)(seq >> 8);
                byte[]? r = Hx.OutIn(x.C, Hx.Packet(32, 0x04, lo, hi, 0x1A, sub), timeout, b =>
                    b.Length >= 10 && b[0] == 0x04 && b[1] == lo && b[2] == hi && b[3] == 0x1A && b[5] == 0 && b[6] == 0);
                x.Trace($"battery 04 1A {sub:X2}", r);
                if (r == null || r[8] > 100 || r[9] > 2) return null;
                return BatteryReading.Level(r[8], charging: r[9] == 1 || r[9] == 2);
            },
        },

        // Glorious Model O / O- / D / D- Wireless (Sinowealth based, VID 258A), interface 2.
        // Feature report 0, 65 bytes: [00][00][00][02][02][00][83]; answer [1] = A1 awake / A4 asleep / A0, A3 waking,
        // [6] = 83, [7] = charging, [8] = percent.
        new VendorProtocol
        {
            Key = "glorious", Name = "Glorious wireless mouse", Kind = DeviceKind.Mouse,
            Devices = Ids(0x258A, 0x2011, 0x2012, 0x2013, 0x2014, 0x2022, 0x2023, 0x2024, 0x2025, 0x2033, 0x2034, 0x2036, 0x201A),
            Collection = c => c.OnInterface(2) && c.MaxFeature >= 65,
            Read = x =>
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    byte[] r = Hx.Feature(x.C, Hx.Packet(65, 0x00, 0x00, 0x00, 0x02, 0x02, 0x00, 0x83), 50, 0x00, 65);
                    x.Trace("battery 83", r);
                    if (r.Length < 9 || r[6] != 0x83) return null;
                    if (r[1] == 0xA1) return BatteryReading.Level(r[8], charging: r[7] != 0);
                    if (r[1] == 0xA4) return Hx.Asleep();
                    Thread.Sleep(400);   // A0 / A3: waking up
                }
                return Hx.Asleep();
            },
        },

        // SteelSeries Aerox 3 / 5 / 9 Wireless, Prime and Prime Mini Wireless (rivalcfg), interface 3.
        // Output report: 92 on the cable, D2 through the receiver. Answer byte 1 (hidapi offsets):
        // bit 7 = charging, (bits 0-6 - 1) * 5 = percent; out of range = mouse off.
        new VendorProtocol
        {
            Key = "steelseries-mouse", Name = "SteelSeries wireless mouse", Kind = DeviceKind.Mouse,
            Devices = Ids(0x1038, 0x183A, 0x187A, 0x1854, 0x1842, 0x184A, 0x1838, 0x1878, 0x1852, 0x1858, 0x1840, 0x1848),
            Collection = c => c.OnInterface(3) && c.MaxOut >= 2 && c.MaxIn >= 2,
            Read = x =>
            {
                bool viaReceiver = x.Pid is 0x1838 or 0x1878 or 0x1852 or 0x1858 or 0x1840 or 0x1848;
                byte cmd = (byte)(viaReceiver ? 0xD2 : 0x92);
                // The answer echoes the command; 40 FF means the receiver cannot reach the mouse.
                byte[]? d = Hx.OutInStripped(x.C, new byte[] { 0x00, cmd }, 300, b => b.Length >= 2 && (b[0] == cmd || (b[0] == 0x40 && b[1] == 0xFF)));
                x.Trace($"battery {cmd:X2}", d);
                if (d == null) return null;
                if (d[0] == 0x40) return Hx.Off();
                int pct = ((d[1] & 0x7F) - 1) * 5;
                return pct is < 0 or > 100 ? Hx.Off() : BatteryReading.Level(pct, charging: (d[1] & 0x80) != 0);
            },
        },

        // SteelSeries Rival 3 Wireless (rivalcfg), interface 3: output AA 01; answer byte 0 = percent, byte 2 = charging.
        new VendorProtocol
        {
            Key = "steelseries-rival3", Name = "SteelSeries Rival 3 Wireless", Kind = DeviceKind.Mouse,
            Devices = Ids(0x1038, 0x1830, 0x1872),
            Collection = c => c.OnInterface(3) && c.MaxOut >= 3 && c.MaxIn >= 3,
            Read = x =>
            {
                byte[]? d = Hx.OutInStripped(x.C, new byte[] { 0x00, 0xAA, 0x01 }, 300, b => b.Length >= 3);
                x.Trace("battery AA 01", d);
                if (d == null) return null;
                return d[0] > 100 ? Hx.Off() : BatteryReading.Level(d[0], charging: d[2] != 0);
            },
        },
    };
}
