using System.Text;

namespace Juicebar.Core.Sources;

// Razer mice and keyboards (VID 0x1532), wired, on their wireless dongle or on the charging dock. Synapse is not needed
// (close it if reads fail: it can hold the device).
// Protocol documented by OpenRazer: 90-byte feature report, report ID 0 (91-byte buffer with the ID in front).
//   byte 0 status (request 00; answer 02 ok, 01 busy, 03 failure, 04 timeout = device asleep/off, 05 not supported)
//   byte 1 transaction ID, bytes 2-3 remaining packets, byte 4 protocol, byte 5 data size, byte 6 class, byte 7 command,
//   bytes 8-87 arguments, byte 88 XOR of bytes 2-87
//   class 07 / id 80: battery level, argument 1 = 0-255        class 07 / id 84: charging, argument 1 = 1
// The buffers below carry the report ID first, so packet byte N is at index N + 1.
// Transaction IDs and waits per model come from OpenRazer's razermouse_driver / razerkbd_driver.
// Read-only: only "get" commands are sent. On Linux OpenRazer provides it (system source).
public sealed class RazerSource : IBatterySource
{
    public const ushort Vid = 0x1532;
    const int PacketLen = 90;
    const int Arg1 = 1 + 8 + 1;   // report ID + header + argument 1
    const byte StatusOk = 0x02, StatusBusy = 0x01, StatusTimeout = 0x04;

    // Models without a charging command (AA batteries or not supported).
    static readonly HashSet<ushort> NoCharging = new() { 0x0062, 0x0083, 0x0094, 0x0095, 0x00E0, 0x009C, 0x00B4, 0x00B8, 0x00B9, 0x00D3, 0x00D4, 0x00CB };

    // (transaction ID, wait in ms between set and get) per product.
    static readonly Dictionary<ushort, (byte Tid, int Wait)> Models = Build();

    static Dictionary<ushort, (byte, int)> Build()
    {
        var m = new Dictionary<ushort, (byte, int)>();
        void Add(byte tid, int wait, params ushort[] pids) { foreach (ushort p in pids) m[p] = (tid, wait); }
        Add(0x3F, 1, 0x0059, 0x005A);                                         // Lancehead
        Add(0x3F, 31, 0x0072, 0x0073);                                        // Mamba Wireless
        Add(0x3F, 60, 0x007C, 0x007D);                                         // DeathAdder V2 Pro
        Add(0xFF, 1, 0x003F, 0x0044, 0x0045);                                 // Naga Epic Chroma, Mamba Chroma
        Add(0xFF, 31, 0x0083);                                                 // Basilisk X HyperSpeed
        Add(0xFF, 60, 0x007A, 0x007B);                                         // Viper Ultimate
        Add(0x1F, 31, 0x008F, 0x0090, 0x0086, 0x0088, 0x006F, 0x0070, 0x0077, 0x0080, 0x009A, 0x009C,
            0x00A5, 0x00A6, 0x00A7, 0x00A8, 0x00AA, 0x00AB, 0x00CB, 0x00AF, 0x00B0, 0x00B4, 0x00B6, 0x00B7,
            0x00C2, 0x00C3, 0x00C4, 0x00C5, 0x00B9, 0x00BE, 0x00BF, 0x00C7, 0x00C8, 0x00D0, 0x00D1, 0x00CC,
            0x00CD, 0x00D6, 0x00D7, 0x00D3, 0x00D4, 0x00DA, 0x00DB);            // newer mice
        Add(0x1F, 60, 0x009E, 0x009F, 0x00B3, 0x00B8, 0x00C0, 0x00C1, 0x00DE, 0x00DF, 0x00E5, 0x00E6);   // Viper Mini SE, Viper V3, V4 Pro
        Add(0x1F, 400, 0x0062, 0x0094, 0x0095, 0x00E0);                        // Atheris, Orochi V2
        Add(0x9F, 5, 0x025C, 0x0271, 0x02BA, 0x0290, 0x0296, 0x02D5, 0x02D2); // keyboards on their dongle
        Add(0x3F, 1, 0x025A);                                                  // BlackWidow V3 Pro on cable
        Add(0x1F, 1, 0x0258, 0x02B9, 0x0292, 0x0298, 0x02D7, 0x02D4, 0x02CD); // keyboards on cable, Joro
        return m;
    }

    static readonly byte[] UnknownTids = { 0x1F, 0x3F, 0xFF, 0x9F };

    public string Name => "Razer (native protocol)";
    public string Platforms => "Windows and macOS (on Linux through OpenRazer)";
    public bool IsSupported => !OperatingSystem.IsLinux();
    public TimeSpan Interval => TimeSpan.FromSeconds(30);

    // What worked for each device (interface and transaction ID), so later polls send one request.
    readonly Dictionary<ushort, (string Path, byte Tid)> known = new();
    readonly HashSet<ushort> withBattery = new();

    public IReadOnlyList<DeviceReading> Poll(HidInventory hid, StringBuilder? log)
    {
        var result = new List<DeviceReading>();
        var all = hid.Vendor(Vid).ToList();
        var candidates = all.Where(c => c.MaxFeature >= PacketLen + 1 || c.Features.Any(f => f.Length >= PacketLen));
        foreach (var group in candidates.GroupBy(c => c.Pid))
        {
            // The mouse collection first: on Windows that is where the control report lives.
            var ordered = group.OrderByDescending(c => c.HasUsage(0x0001, 0x0002)).ThenBy(c => c.Interface).ToList();
            BatteryReading? reading = Read(group.Key, ordered, log);
            if (reading == null) continue;   // no battery (wired-only model) or not a Razer control interface
            result.Add(new DeviceReading
            {
                Id = $"razer:{group.Key:x4}",
                Name = ModelName(group.First().Product),
                Kind = KindOf(group.First().Product, all.Where(c => c.Pid == group.Key)),
                Source = Name,
                Battery = reading,
                Vid = Vid,
                Pid = group.Key,
            });
        }
        return result;
    }

    BatteryReading? Read(ushort pid, List<HidCollection> group, StringBuilder? log)
    {
        int wait = Models.TryGetValue(pid, out var model) ? Math.Max(model.Wait, 1) : 80;

        // Fast path: the interface and transaction ID that answered last time.
        if (known.TryGetValue(pid, out var k) && group.FirstOrDefault(c => c.Path == k.Path) is { } kc)
        {
            try
            {
                var (st, r) = Battery(kc, pid, k.Tid, wait, log);
                if (st == StatusOk && r != null) return r;
                if (st == StatusTimeout) return Asleep();
            }
            catch (Exception ex) { log?.AppendLine($"  {kc} error: {ex.Message}"); }
            known.Remove(pid);
        }

        byte[] tids = Models.ContainsKey(pid) ? new[] { model.Tid } : UnknownTids;
        bool asleep = false;
        string? error = null;
        foreach (HidCollection c in group)
            foreach (byte tid in tids)
            {
                byte status;
                BatteryReading? r;
                try { (status, r) = Battery(c, pid, tid, wait, log); }
                catch (Exception ex) { error = ex.Message; log?.AppendLine($"  {c} tid {tid:X2} error: {ex.Message}"); break; }
                if (status == StatusOk && r != null)
                {
                    known[pid] = (c.Path, tid);
                    if (r.HasPercent) withBattery.Add(pid);
                    return r;
                }
                if (status == StatusTimeout) asleep = true;
            }

        if (!withBattery.Contains(pid)) return null;   // never gave a level: do not list it
        if (asleep) return Asleep();
        return BatteryReading.Fail(error != null ? Loc.F("unavailable_err", error) : Loc.T("no_reply"));
    }

    static BatteryReading Asleep() => BatteryReading.Fail(Loc.T("asleep_move"), asleep: true);

    // Status of the answer and, when it is OK, the reading.
    static (byte Status, BatteryReading? Reading) Battery(HidCollection c, ushort pid, byte tid, int wait, StringBuilder? log)
    {
        using HidFeature f = HidFeature.Open(c);
        byte[]? level = Query(f, tid, 0x07, 0x80, wait);
        log?.AppendLine($"  {c} tid {tid:X2} battery (07 80): {Short(level)}");
        if (level == null) return (0, null);
        if (level[1] != StatusOk) return (level[1], null);
        // A receiver answers "ok" with level 0 while its mouse sleeps.
        if (level[Arg1] == 0) return (StatusOk, Asleep());

        bool charging = false;
        if (!NoCharging.Contains(pid))
        {
            byte[]? charge = Query(f, tid, 0x07, 0x84, wait);
            log?.AppendLine($"  {c} tid {tid:X2} charging (07 84): {Short(charge)}");
            charging = charge != null && charge[1] == StatusOk && charge[Arg1] == 1;
        }
        int pct = (int)Math.Round(level[Arg1] * 100 / 255.0);
        return (StatusOk, BatteryReading.Level(pct, charging, full: charging && pct >= 100));
    }

    // Sends a "get" command and returns the answer (report ID at index 0, packet from index 1), or null.
    static byte[]? Query(HidFeature f, byte tid, byte cls, byte id, int wait)
    {
        var req = new byte[PacketLen + 1];
        req[1 + 1] = tid;
        req[1 + 5] = 0x02;      // data size: the device answers with 2 bytes of arguments
        req[1 + 6] = cls;
        req[1 + 7] = id;
        byte crc = 0;
        for (int i = 2; i < 88; i++) crc ^= req[1 + i];
        req[1 + 88] = crc;
        f.Set(req);

        Thread.Sleep(wait);
        for (int attempt = 0; attempt < 6; attempt++)
        {
            if (attempt > 0) Thread.Sleep(Math.Max(10, wait / 2));
            byte[] r = f.Get(0x00, PacketLen + 1);
            if (r.Length < PacketLen + 1) return null;
            if (r[1] == StatusBusy || r[1] == 0x00) continue;    // still working on it
            // Must be the answer to this request (Synapse shares the same mailbox): same transaction,
            // no remaining packets, same size, class and command, valid checksum. Otherwise keep waiting.
            byte sum = 0;
            for (int i = 2; i < 88; i++) sum ^= r[1 + i];
            if (r[1 + 1] != tid || r[1 + 2] != 0 || r[1 + 3] != 0 || r[1 + 5] != 0x02 ||
                r[1 + 6] != cls || r[1 + 7] != id || r[1 + 88] != sum) continue;
            return r;
        }
        return null;
    }

    static string Short(byte[]? r) => r == null ? "(no response)" : HidIo.Hex(r.Take(12).ToArray()) + " ...";

    static string ModelName(string product)
    {
        string s = product.Replace("Wireless Receiver", "", StringComparison.OrdinalIgnoreCase)
                          .Replace("Dongle", "", StringComparison.OrdinalIgnoreCase)
                          .Replace("Receiver", "", StringComparison.OrdinalIgnoreCase).Trim();
        return s.Length > 0 ? s : Loc.T("name_razer");
    }

    static DeviceKind KindOf(string product, IEnumerable<HidCollection> siblings)
    {
        DeviceKind k = Run.KindFromName(product);
        if (k != DeviceKind.Other) return k;
        string p = product.ToLowerInvariant();
        if (p.Contains("blackwidow") || p.Contains("huntsman") || p.Contains("ornata") || p.Contains("cynosa") || p.Contains("deathstalker") || p.Contains("joro"))
            return DeviceKind.Keyboard;
        // A dongle that only has a keyboard collection is a keyboard; anything else is most likely a mouse.
        var usages = siblings.SelectMany(c => c.Usages).ToHashSet();
        return usages.Contains(0x00010006) && !usages.Contains(0x00010002) ? DeviceKind.Keyboard : DeviceKind.Mouse;
    }
}
