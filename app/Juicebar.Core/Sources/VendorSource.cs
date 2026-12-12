using System.Diagnostics;
using System.Text;
using HidSharp;

namespace Juicebar.Core.Sources;

// What a vendor protocol's reader gets: the collection to talk to, the other collections of the same device,
// and the diagnostics log.
public sealed class VendorContext
{
    public required HidCollection C { get; init; }
    public required IReadOnlyList<HidCollection> Siblings { get; init; }
    public StringBuilder? Log { get; init; }
    public ushort Pid => C.Pid;
    public void Trace(string what, byte[]? r) => Log?.AppendLine($"  {C} [{C.Pages}] {what}: {HidIo.Hex(r)}");
}

// One battery protocol of one vendor: which devices and which HID collection, and how to read it.
// Read returns null when the device did not answer (asleep, off or not this protocol).
public sealed class VendorProtocol
{
    public required string Key { get; init; }                  // device id prefix, e.g. "areson"
    public required string Name { get; init; }                 // used when the HID product name is empty or generic
    public DeviceKind Kind { get; init; }
    public required (ushort Vid, ushort Pid)[] Devices { get; init; }
    public Func<HidCollection, bool> Collection { get; init; } = _ => true;
    public required Func<VendorContext, BatteryReading?> Read { get; init; }
    public bool GenericProductName { get; init; }              // the HID product string says nothing ("2.4G Receiver")
    public Func<ushort, DeviceKind>? KindOf { get; init; }     // when the kind depends on the product id
}

// Polls a list of vendor protocols. A device is listed once it has answered at least once; after that,
// silence means asleep or off. Requests are read-only: every protocol here only asks for status.
public sealed class VendorSource : IBatterySource
{
    readonly IReadOnlyList<VendorProtocol> protocols;
    readonly HashSet<string> answered = new();

    public VendorSource(string name, IReadOnlyList<VendorProtocol> protocols)
    {
        Name = name;
        this.protocols = protocols;
    }

    public string Name { get; }
    public string Platforms => "Windows, Linux (with the udev rule), macOS";
    public bool IsSupported => true;
    public TimeSpan Interval => TimeSpan.FromSeconds(30);

    public IReadOnlyList<DeviceReading> Poll(HidInventory hid, StringBuilder? log)
    {
        var result = new List<DeviceReading>();
        var claimed = new HashSet<(ushort, ushort)>();
        foreach (VendorProtocol p in protocols)
            foreach (var (vid, pid) in p.Devices)
            {
                if (claimed.Contains((vid, pid))) continue;
                var all = hid.All.Where(c => c.Vid == vid && c.Pid == pid).ToList();
                var targets = all.Where(p.Collection).ToList();
                if (targets.Count == 0) continue;

                string id = $"{p.Key}:{vid:x4}:{pid:x4}";
                BatteryReading? reading = null;
                foreach (HidCollection c in targets)
                {
                    try { reading = p.Read(new VendorContext { C = c, Siblings = all, Log = log }); }
                    catch (Exception ex) { log?.AppendLine($"  {c} {p.Key} error: {ex.Message}"); }
                    if (reading != null) break;
                }
                if (reading is { HasPercent: true }) answered.Add(id);
                if (!answered.Contains(id)) continue;   // never answered: maybe not this protocol, show nothing
                reading ??= BatteryReading.Fail(Loc.T("asleep_off"), asleep: true);

                claimed.Add((vid, pid));
                string product = all[0].Product;
                result.Add(new DeviceReading
                {
                    Id = id,
                    Name = p.GenericProductName || product.Length == 0 ? p.Name : product,
                    Kind = p.KindOf?.Invoke(pid) ?? p.Kind,
                    Source = Name,
                    Battery = reading,
                    Vid = vid,
                    Pid = pid,
                });
            }
        return result;
    }
}

// Request helpers shared by the vendor protocols.
public static class Hx
{
    public static byte[] Packet(int length, params byte[] head)
    {
        var p = new byte[Math.Max(length, head.Length)];
        Array.Copy(head, p, head.Length);
        return p;
    }

    // Writes an output report and returns the first input report that 'match' accepts (raw: report ID at index 0).
    public static byte[]? OutIn(HidCollection c, byte[] request, int timeoutMs, Func<byte[], bool> match) =>
        HidIo.Exchange(c, request, timeoutMs, match);

    // Same, with hidapi-style buffers (see HidCollection.Strip) for protocols ported from hidapi projects.
    public static byte[]? OutInStripped(HidCollection c, byte[] request, int timeoutMs, Func<byte[], bool> match)
    {
        byte[]? r = HidIo.Exchange(c, request, timeoutMs, b => match(c.Strip(b)));
        return r == null ? null : c.Strip(r);
    }

    // Sets a feature report, waits, and gets one back (report ID at index 0).
    public static byte[] Feature(HidCollection c, byte[] request, int waitMs, byte getId, int getLength)
    {
        using HidFeature f = HidFeature.Open(c);
        f.Set(request);
        Thread.Sleep(waitMs);
        return f.Get(getId, getLength);
    }

    // Sets a feature report on one collection and waits for the answer as an input report on others
    // (receivers that answer on a different collection than the one they are asked on).
    public static byte[]? FeatureThenInput(HidCollection cmd, IEnumerable<HidCollection> readers, byte[] request, int timeoutMs, Func<byte[], bool> match)
    {
        var streams = new List<HidStream>();
        try
        {
            foreach (HidCollection r in readers)
            {
                try { streams.Add(r.Device.Open()); } catch { /* not readable: skip */ }
            }
            if (streams.Count == 0) return null;
            using (HidFeature f = HidFeature.Open(cmd)) f.Set(request);

            var sw = Stopwatch.StartNew();
            var buf = new byte[256];
            while (sw.ElapsedMilliseconds < timeoutMs)
                foreach (HidStream s in streams)
                {
                    s.ReadTimeout = 40;
                    int n;
                    try { n = s.Read(buf, 0, buf.Length); }
                    catch (TimeoutException) { continue; }
                    catch (IOException) { continue; }
                    if (n <= 0) continue;
                    byte[] r = buf.AsSpan(0, n).ToArray();
                    if (match(r)) return r;
                }
            return null;
        }
        finally { foreach (HidStream s in streams) s.Dispose(); }
    }

    // Waits for an input report the device sends by itself (controllers, some dongles).
    public static byte[]? Listen(HidCollection c, int timeoutMs, Func<byte[], bool> match)
    {
        using HidStream s = c.Device.Open();
        var sw = Stopwatch.StartNew();
        var buf = new byte[Math.Max(64, c.MaxIn)];
        while (true)
        {
            int left = timeoutMs - (int)sw.ElapsedMilliseconds;
            if (left <= 0) return null;
            s.ReadTimeout = left;
            int n;
            try { n = s.Read(buf, 0, buf.Length); }
            catch (TimeoutException) { return null; }
            if (n <= 0) continue;
            byte[] r = buf.AsSpan(0, n).ToArray();
            if (match(r)) return r;
        }
    }

    public static int Sum(byte[] b, int from, int count)
    {
        int s = 0;
        for (int i = from; i < from + count && i < b.Length; i++) s += b[i];
        return s;
    }

    // Linear interpolation over (millivolts, percent) points sorted from high to low voltage.
    public static int FromCurve(int mv, (int Mv, int Pct)[] curve)
    {
        if (mv >= curve[0].Mv) return 100;
        for (int i = 1; i < curve.Length; i++)
            if (mv >= curve[i].Mv)
            {
                var (hiMv, hiPct) = curve[i - 1];
                var (loMv, loPct) = curve[i];
                return loPct + (hiPct - loPct) * (mv - loMv) / Math.Max(1, hiMv - loMv);
            }
        return 0;
    }

    public static BatteryReading Off() => BatteryReading.Fail(Loc.T("off_or_range"), asleep: true);
    public static BatteryReading Asleep() => BatteryReading.Fail(Loc.T("asleep_move"), asleep: true);
}
