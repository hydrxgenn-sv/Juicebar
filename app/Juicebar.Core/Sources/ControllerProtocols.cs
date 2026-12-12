namespace Juicebar.Core.Sources;

// Game controllers whose battery travels inside their regular input reports, so it is read by just listening.
// Offsets from the Linux kernel's hid-playstation driver (report ID at index 0).
public static class ControllerProtocols
{
    // DualSense status byte: low nibble 0-10 level, high nibble 0 discharging / 1 charging / 2 full.
    static BatteryReading DualSense(byte s)
    {
        int n = s & 0x0F, state = s >> 4;
        int pct = Math.Min(100, n * 10 + 5);
        return state switch
        {
            0 => BatteryReading.Level(pct, approximate: true),
            1 => BatteryReading.Level(pct, charging: true, approximate: true),
            2 => BatteryReading.Level(100, full: true),
            _ => BatteryReading.Fail(Loc.T("unavailable")),
        };
    }

    // DualShock 4 status byte: bit 4 = cable connected, low nibble = level.
    static BatteryReading DualShock(byte s)
    {
        bool cable = (s & 0x10) != 0;
        int n = s & 0x0F;
        if (!cable) return BatteryReading.Level(n < 10 ? n * 10 + 5 : 100, approximate: true);
        if (n < 10) return BatteryReading.Level(n * 10 + 5, charging: true, approximate: true);
        if (n == 10) return BatteryReading.Level(100, charging: true);
        if (n == 11) return BatteryReading.Level(100, full: true);
        return BatteryReading.Fail(Loc.T("unavailable"));
    }

    public static IReadOnlyList<VendorProtocol> All { get; } = new[]
    {
        // DualSense and DualSense Edge: USB report 01 byte 53, Bluetooth report 31 byte 54.
        new VendorProtocol
        {
            Key = "dualsense", Name = "DualSense", Kind = DeviceKind.Controller,
            Devices = new (ushort, ushort)[] { (0x054C, 0x0CE6), (0x054C, 0x0DF2) },
            Collection = c => c.HasUsage(0x0001, 0x0005),
            Read = x =>
            {
                // Over Bluetooth report 01 is the short one (no battery); Windows still pads it to the full length.
                bool usb = x.C.MaxIn <= 64;
                byte[]? r = Hx.Listen(x.C, 600, b => (b[0] == 0x01 && usb && b.Length >= 54) || (b[0] == 0x31 && b.Length >= 55));
                x.Trace("input report", r?.Take(56).ToArray());
                return r == null ? null : DualSense(r[0] == 0x01 ? r[53] : r[54]);
            },
        },
        // DualShock 4 (v1, v2, wireless adapter): USB report 01 byte 30, Bluetooth report 11 byte 32.
        // On the wireless adapter, bit 2 of byte 31 set means no controller is linked.
        new VendorProtocol
        {
            Key = "dualshock4", Name = "DualShock 4", Kind = DeviceKind.Controller,
            Devices = new (ushort, ushort)[] { (0x054C, 0x05C4), (0x054C, 0x09CC), (0x054C, 0x0BA0) },
            Collection = c => c.HasUsage(0x0001, 0x0005),
            Read = x =>
            {
                bool usb = x.C.MaxIn <= 64;
                byte[]? r = Hx.Listen(x.C, 600, b => (b[0] == 0x01 && usb && b.Length >= 32) || (b[0] == 0x11 && b.Length >= 33));
                x.Trace("input report", r?.Take(34).ToArray());
                if (r == null) return null;
                if (r[0] == 0x01 && x.Pid == 0x0BA0 && (r[31] & 0x04) != 0) return Hx.Off();
                // On a USB cable the cable bit must be set; when it is not, it is a pad imitating a DualShock 4.
                if (r[0] == 0x01 && x.Pid != 0x0BA0 && (r[30] & 0x10) == 0) return null;
                return DualShock(r[0] == 0x01 ? r[30] : r[32]);
            },
        },
    };
}
