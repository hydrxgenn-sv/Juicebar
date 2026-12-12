using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Juicebar.Core;

// Feature reports (set / get) on a HID interface.
// Windows opens mouse and keyboard collections exclusively, so asking for read/write access fails there.
// Feature reports do not need that access: the interface is opened with access 0, as hidapi does.
// Other systems go through HidSharp.
public sealed class HidFeature : IDisposable
{
    readonly HidCollection c;
    readonly SafeFileHandle? win;
    readonly HidSharp.HidStream? stream;

    HidFeature(HidCollection c, SafeFileHandle? win, HidSharp.HidStream? stream)
    {
        this.c = c;
        this.win = win;
        this.stream = stream;
    }

    public static HidFeature Open(HidCollection c)
    {
        if (OperatingSystem.IsWindows()) return new HidFeature(c, Win.Open(c.Path), null);
        return new HidFeature(c, null, c.Device.Open());
    }

    // Buffer length for a feature report: exactly the collection's maximum on Windows, 'length' elsewhere.
    int Size(int length) => OperatingSystem.IsWindows() && c.MaxFeature > 0 ? c.MaxFeature : length;

    // data[0] is the report ID.
    public void Set(byte[] data)
    {
        var buf = new byte[Size(data.Length)];
        Array.Copy(data, buf, Math.Min(data.Length, buf.Length));
        if (win != null)
        {
            if (OperatingSystem.IsWindows() && !Win.HidD_SetFeature(win, buf, buf.Length))
                throw new IOException($"SetFeature failed ({Marshal.GetLastWin32Error()})");
        }
        else stream!.SetFeature(buf);
    }

    public byte[] Get(byte reportId, int length)
    {
        var buf = new byte[Size(length)];
        buf[0] = reportId;
        if (win != null)
        {
            if (OperatingSystem.IsWindows() && !Win.HidD_GetFeature(win, buf, buf.Length))
                throw new IOException($"GetFeature failed ({Marshal.GetLastWin32Error()})");
        }
        else stream!.GetFeature(buf);
        return buf;
    }

    // Asks for an input report (Windows only: HidD_GetInputReport). Null when unsupported or refused.
    public byte[]? GetInput(byte reportId, int length)
    {
        if (win == null || !OperatingSystem.IsWindows()) return null;
        var buf = new byte[Math.Max(length, c.MaxIn)];
        buf[0] = reportId;
        return Win.HidD_GetInputReport(win, buf, buf.Length) ? buf : null;
    }

    public void Dispose()
    {
        win?.Dispose();
        stream?.Dispose();
    }

    [SupportedOSPlatform("windows")]
    static class Win
    {
        const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [DllImport("hid.dll", SetLastError = true)]
        public static extern bool HidD_SetFeature(SafeFileHandle device, byte[] buffer, int length);

        [DllImport("hid.dll", SetLastError = true)]
        public static extern bool HidD_GetFeature(SafeFileHandle device, byte[] buffer, int length);

        [DllImport("hid.dll", SetLastError = true)]
        public static extern bool HidD_GetInputReport(SafeFileHandle device, byte[] buffer, int length);

        public static SafeFileHandle Open(string path)
        {
            SafeFileHandle h = CreateFileW(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                h.Dispose();
                throw new IOException($"cannot open the device ({err})");
            }
            return h;
        }
    }
}
