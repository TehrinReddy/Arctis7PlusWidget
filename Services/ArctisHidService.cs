using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Arctis7PlusWidget.Services;

public sealed record ArctisStatus(
    bool DongleConnected,
    bool HeadsetOnline,
    int BatteryStep,
    int BatteryPercent,
    double EstimatedHoursRemaining,
    bool IsCharging,
    int ChatMixGamePercent,
    int ChatMixChatPercent,
    string FirmwareVersion,
    double RttMs,
    double RttMinMs,
    double RttAvgMs,
    double RttMaxMs,
    double JitterMs,
    long PacketsSent,
    long PacketsReceived,
    long PacketsDropped,
    double HidThroughputBytesPerSec,
    double LinkReliabilityPercent,
    string UsbLocationInfo,
    string DevicePath,
    string RawB0Hex
);

public sealed record ArctisAudioSettings(
    double[] EqualizerBandsDb,
    int SidetoneLevel,
    int InactiveMinutes,
    string Raw20Hex
);

/// <summary>
/// Direct Win32 HID communication service for SteelSeries Arctis 7+ (VID 0x1038, PIDs 0x220E/0x2212/0x2216/0x2236).
/// </summary>
public sealed class ArctisHidService : IDisposable
{
    private const ushort VendorId = 0x1038;
    private static readonly ushort[] SupportedProductIds = [0x220E, 0x2212, 0x2216, 0x2236];
    private const ushort TargetUsagePage = 0xFFC0;
    private const ushort TargetUsage = 0x0001;
    private const int ReportLength = 65;
    private const byte EqualizerBaseline = 0x18;

    private readonly object _ioLock = new();
    private SafeFileHandle? _handle;
    private string _devicePath = string.Empty;
    private string _usbLocation = "Port_#0001.Hub_#0001";
    private string _cachedFirmware = "--";
    private long _packetsSent;
    private long _packetsReceived;
    private long _packetsDropped;
    private long _bytesTransferredWindow;
    private DateTime _throughputWindowStart = DateTime.UtcNow;
    private double _lastThroughputBps;

    private double _rttMinMs = double.MaxValue;
    private double _rttMaxMs;
    private double _rttSumMs;
    private double _lastRttMs;
    private double _jitterMs;

    public static readonly int[] EqFrequenciesHz = [32, 64, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];

    public static readonly IReadOnlyDictionary<string, double[]> EqPresets = new Dictionary<string, double[]>
    {
        ["Flat"] = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
        ["Bass Boost"] = [3.5, 4.0, 1.0, -1.5, -1.5, -1.0, -1.0, -1.0, -1.0, 5.5],
        ["Smiley"] = [3.0, 1.5, -1.5, -4.0, -4.0, -2.5, 1.5, 3.0, 4.0, 3.5],
        ["Focus"] = [-5.0, -1.0, -3.5, -2.5, 4.0, 6.0, 3.5, -3.5, 0.0, -3.5],
    };

    public bool EnsureConnected()
    {
        lock (_ioLock)
        {
            if (_handle is { IsInvalid: false, IsClosed: false })
            {
                return true;
            }

            CloseHandleUnsafe();
            if (TryFindDevice(out var path, out var location))
            {
                var h = CreateFileW(
                    path,
                    GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    nint.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_OVERLAPPED,
                    nint.Zero);

                if (!h.IsInvalid)
                {
                    _handle = h;
                    _devicePath = path;
                    _usbLocation = location;
                    return true;
                }
                h.Dispose();
            }

            return false;
        }
    }

    public ArctisStatus ReadStatus()
    {
        lock (_ioLock)
        {
            if (!EnsureConnected())
            {
                return new ArctisStatus(
                    DongleConnected: false,
                    HeadsetOnline: false,
                    BatteryStep: 0,
                    BatteryPercent: 0,
                    EstimatedHoursRemaining: 0,
                    IsCharging: false,
                    ChatMixGamePercent: 50,
                    ChatMixChatPercent: 50,
                    FirmwareVersion: _cachedFirmware,
                    RttMs: 0,
                    RttMinMs: _rttMinMs == double.MaxValue ? 0 : _rttMinMs,
                    RttAvgMs: _packetsReceived > 0 ? _rttSumMs / _packetsReceived : 0,
                    RttMaxMs: _rttMaxMs,
                    JitterMs: _jitterMs,
                    PacketsSent: _packetsSent,
                    PacketsReceived: _packetsReceived,
                    PacketsDropped: _packetsDropped,
                    HidThroughputBytesPerSec: 0,
                    LinkReliabilityPercent: 0,
                    UsbLocationInfo: _usbLocation,
                    DevicePath: string.Empty,
                    RawB0Hex: "--");
            }

            _packetsSent++;
            var sw = Stopwatch.StartNew();
            byte[] cmd = new byte[ReportLength];
            cmd[0] = 0x00;
            cmd[1] = 0xB0;

            if (!WriteReportUnsafe(cmd) || !ReadReportUnsafe(out var resp, 400))
            {
                _packetsDropped++;
                CloseHandleUnsafe();
                UpdateThroughput(0);
                double relFail = _packetsSent > 0 ? (_packetsReceived * 100.0 / _packetsSent) : 0;
                return new ArctisStatus(
                    DongleConnected: false,
                    HeadsetOnline: false,
                    BatteryStep: 0,
                    BatteryPercent: 0,
                    EstimatedHoursRemaining: 0,
                    IsCharging: false,
                    ChatMixGamePercent: 50,
                    ChatMixChatPercent: 50,
                    FirmwareVersion: _cachedFirmware,
                    RttMs: 0,
                    RttMinMs: _rttMinMs == double.MaxValue ? 0 : _rttMinMs,
                    RttAvgMs: _packetsReceived > 0 ? _rttSumMs / _packetsReceived : 0,
                    RttMaxMs: _rttMaxMs,
                    JitterMs: _jitterMs,
                    PacketsSent: _packetsSent,
                    PacketsReceived: _packetsReceived,
                    PacketsDropped: _packetsDropped,
                    HidThroughputBytesPerSec: _lastThroughputBps,
                    LinkReliabilityPercent: relFail,
                    UsbLocationInfo: _usbLocation,
                    DevicePath: _devicePath,
                    RawB0Hex: "TIMEOUT / READ ERROR");
            }

            sw.Stop();
            double rtt = sw.Elapsed.TotalMilliseconds;
            _packetsReceived++;
            _rttSumMs += rtt;
            if (rtt < _rttMinMs) _rttMinMs = rtt;
            if (rtt > _rttMaxMs) _rttMaxMs = rtt;
            if (_packetsReceived > 1)
            {
                double delta = Math.Abs(rtt - _lastRttMs);
                _jitterMs = (_jitterMs * 0.75) + (delta * 0.25);
            }
            _lastRttMs = rtt;

            UpdateThroughput(ReportLength * 2);

            bool online = resp[2] != 0x01;
            int batStep = Math.Clamp((int)resp[3], 0, 4);
            int batPct = Math.Clamp(batStep * 25, 0, 100);
            double estHours = batStep * 7.5; // Arctis 7+ rated ~30h total
            bool charging = resp[4] == 0x01;
            int gamePct = Math.Clamp((int)resp[5], 0, 100);
            int chatPct = Math.Clamp((int)resp[6], 0, 100);

            string fwCandidate = Encoding.ASCII.GetString(resp, 7, 7).TrimEnd('\0', ' ');
            if (fwCandidate.Length >= 5 && fwCandidate.All(c => char.IsDigit(c) || c == '.'))
            {
                _cachedFirmware = fwCandidate;
            }

            double rel = _packetsSent > 0 ? (_packetsReceived * 100.0 / _packetsSent) : 100.0;
            string rawHex = ToHexString(resp, 20);

            return new ArctisStatus(
                DongleConnected: true,
                HeadsetOnline: online,
                BatteryStep: batStep,
                BatteryPercent: batPct,
                EstimatedHoursRemaining: estHours,
                IsCharging: charging,
                ChatMixGamePercent: gamePct,
                ChatMixChatPercent: chatPct,
                FirmwareVersion: _cachedFirmware,
                RttMs: rtt,
                RttMinMs: _rttMinMs == double.MaxValue ? rtt : _rttMinMs,
                RttAvgMs: _rttSumMs / _packetsReceived,
                RttMaxMs: _rttMaxMs,
                JitterMs: _jitterMs,
                PacketsSent: _packetsSent,
                PacketsReceived: _packetsReceived,
                PacketsDropped: _packetsDropped,
                HidThroughputBytesPerSec: _lastThroughputBps,
                LinkReliabilityPercent: rel,
                UsbLocationInfo: _usbLocation,
                DevicePath: _devicePath,
                RawB0Hex: rawHex);
        }
    }

    public ArctisAudioSettings? ReadAudioSettings()
    {
        lock (_ioLock)
        {
            if (!EnsureConnected()) return null;

            byte[] cmd = new byte[ReportLength];
            cmd[0] = 0x00;
            cmd[1] = 0x20;
            if (!WriteReportUnsafe(cmd)) return null;

            for (int attempt = 0; attempt < 8; attempt++)
            {
                if (!ReadReportUnsafe(out var resp, 400)) return null;
                UpdateThroughput(ReportLength);
                if (resp[1] == 0xB0) continue;
                if (resp[1] != 0x20) continue;

                var bands = new double[10];
                for (int i = 0; i < 10; i++)
                {
                    bands[i] = Math.Clamp((resp[2 + i] - EqualizerBaseline) / 2.0, -12.0, 12.0);
                }

                int inactiveMin = Math.Clamp((int)resp[12], 0, 90);
                int sidetone = Math.Clamp((int)resp[14], 0, 3);
                string raw20 = ToHexString(resp, 20);
                return new ArctisAudioSettings(bands, sidetone, inactiveMin, raw20);
            }

            return null;
        }
    }

    public bool SetEqualizer(double[] bandsDb)
    {
        if (bandsDb.Length != 10) throw new ArgumentException("Exactly 10 EQ bands required.", nameof(bandsDb));

        lock (_ioLock)
        {
            if (!EnsureConnected()) return false;

            byte[] cmd = new byte[ReportLength];
            cmd[0] = 0x00;
            cmd[1] = 0x33;
            for (int i = 0; i < 10; i++)
            {
                double clamped = Math.Clamp(Math.Round(bandsDb[i] * 2.0) / 2.0, -12.0, 12.0);
                cmd[2 + i] = (byte)(EqualizerBaseline + (int)(clamped * 2.0));
            }
            cmd[12] = 0x00;

            return WriteReportUnsafe(cmd) && SaveStateUnsafe();
        }
    }

    public bool SetSidetone(int level0To3)
    {
        int clamped = Math.Clamp(level0To3, 0, 3);
        lock (_ioLock)
        {
            if (!EnsureConnected()) return false;
            byte[] cmd = new byte[ReportLength];
            cmd[0] = 0x00;
            cmd[1] = 0x39;
            cmd[2] = (byte)clamped;
            return WriteReportUnsafe(cmd) && SaveStateUnsafe();
        }
    }

    public bool SetInactiveTime(int minutes)
    {
        int clamped = Math.Clamp(minutes, 0, 90);
        lock (_ioLock)
        {
            if (!EnsureConnected()) return false;
            byte[] cmd = new byte[ReportLength];
            cmd[0] = 0x00;
            cmd[1] = 0xA3;
            cmd[2] = (byte)clamped;
            return WriteReportUnsafe(cmd) && SaveStateUnsafe();
        }
    }

    private bool SaveStateUnsafe()
    {
        byte[] save = new byte[ReportLength];
        save[0] = 0x00;
        save[1] = 0x09;
        return WriteReportUnsafe(save);
    }

    private static string ToHexString(byte[] bytes, int count)
    {
        count = Math.Min(count, bytes.Length);
        var builder = new StringBuilder(count * 3);
        for (int i = 0; i < count; i++)
        {
            if (i > 0) builder.Append(' ');
            builder.Append(bytes[i].ToString("X2"));
        }
        return builder.ToString();
    }

    private void UpdateThroughput(int bytes)
    {
        _bytesTransferredWindow += bytes;
        var now = DateTime.UtcNow;
        double elapsed = (now - _throughputWindowStart).TotalSeconds;
        if (elapsed >= 1.0)
        {
            _lastThroughputBps = _bytesTransferredWindow / elapsed;
            _bytesTransferredWindow = 0;
            _throughputWindowStart = now;
        }
    }

    private bool WriteReportUnsafe(byte[] report)
    {
        if (_handle is null || _handle.IsInvalid) return false;

        using var evt = new ManualResetEvent(false);
        var ov = new NativeOverlapped { EventHandle = evt.SafeWaitHandle.DangerousGetHandle() };
        bool ok = WriteFile(_handle, report, report.Length, out _, ref ov);
        if (!ok)
        {
            int err = Marshal.GetLastWin32Error();
            if (err != ERROR_IO_PENDING) return false;
            if (!evt.WaitOne(300))
            {
                CancelIo(_handle);
                return false;
            }
            return GetOverlappedResult(_handle, ref ov, out _, false);
        }
        return true;
    }

    private bool ReadReportUnsafe(out byte[] report, int timeoutMs)
    {
        report = new byte[ReportLength];
        if (_handle is null || _handle.IsInvalid) return false;

        using var evt = new ManualResetEvent(false);
        var ov = new NativeOverlapped { EventHandle = evt.SafeWaitHandle.DangerousGetHandle() };
        bool ok = ReadFile(_handle, report, report.Length, out uint bytesRead, ref ov);
        if (!ok)
        {
            int err = Marshal.GetLastWin32Error();
            if (err != ERROR_IO_PENDING) return false;
            if (!evt.WaitOne(timeoutMs))
            {
                CancelIo(_handle);
                return false;
            }
            if (!GetOverlappedResult(_handle, ref ov, out bytesRead, false))
            {
                return false;
            }
        }

        return bytesRead >= 16;
    }

    private void CloseHandleUnsafe()
    {
        _handle?.Dispose();
        _handle = null;
    }

    private static bool TryFindDevice(out string foundPath, out string locationInfo)
    {
        foundPath = string.Empty;
        locationInfo = "Port_#0001.Hub_#0001";

        HidD_GetHidGuid(out var hidGuid);
        nint devInfo = SetupDiGetClassDevsW(ref hidGuid, nint.Zero, nint.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devInfo == nint.Zero || devInfo == new nint(-1)) return false;

        try
        {
            var ifaceData = new SP_DEVICE_INTERFACE_DATA
            {
                cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>()
            };

            uint idx = 0;
            while (SetupDiEnumDeviceInterfaces(devInfo, nint.Zero, ref hidGuid, idx++, ref ifaceData))
            {
                SetupDiGetDeviceInterfaceDetailW(devInfo, ref ifaceData, nint.Zero, 0, out uint requiredSize, nint.Zero);
                if (requiredSize == 0) continue;

                nint detailBuf = Marshal.AllocHGlobal((int)requiredSize);
                try
                {
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    var devInfoData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                    if (!SetupDiGetDeviceInterfaceDetailW(devInfo, ref ifaceData, detailBuf, requiredSize, out _, ref devInfoData))
                        continue;

                    string? path = Marshal.PtrToStringUni(detailBuf + 4);
                    if (string.IsNullOrEmpty(path)) continue;

                    string lower = path.ToLowerInvariant();
                    if (!lower.Contains($"vid_{VendorId:x4}")) continue;
                    if (!SupportedProductIds.Any(pid => lower.Contains($"pid_{pid:x4}"))) continue;

                    using var testHandle = CreateFileW(
                        path,
                        0,
                        FILE_SHARE_READ | FILE_SHARE_WRITE,
                        nint.Zero,
                        OPEN_EXISTING,
                        0,
                        nint.Zero);

                    if (testHandle.IsInvalid) continue;
                    if (!HidD_GetPreparsedData(testHandle, out nint preparsed)) continue;
                    try
                    {
                        if (HidP_GetCaps(preparsed, out var caps) >= 0 &&
                            caps.UsagePage == TargetUsagePage &&
                            caps.Usage == TargetUsage)
                        {
                            foundPath = path;
                            string? loc = TryGetLocationInfo(devInfo, ref devInfoData);
                            if (!string.IsNullOrWhiteSpace(loc)) locationInfo = loc;
                            return true;
                        }
                    }
                    finally
                    {
                        HidD_FreePreparsedData(preparsed);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }

        return false;
    }

    private static string? TryGetLocationInfo(nint devInfo, ref SP_DEVINFO_DATA devInfoData)
    {
        byte[] buf = new byte[512];
        if (SetupDiGetDeviceRegistryPropertyW(devInfo, ref devInfoData, SPDRP_LOCATION_INFORMATION, out _, buf, (uint)buf.Length, out _))
        {
            string s = Encoding.Unicode.GetString(buf).TrimEnd('\0');
            if (!string.IsNullOrWhiteSpace(s)) return s;
        }
        return null;
    }

    public void Dispose()
    {
        lock (_ioLock)
        {
            CloseHandleUnsafe();
        }
    }

    #region Win32 Interop
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    private const int ERROR_IO_PENDING = 997;
    private const uint DIGCF_PRESENT = 0x02;
    private const uint DIGCF_DEVICEINTERFACE = 0x10;
    private const uint SPDRP_LOCATION_INFORMATION = 0x0D;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public nuint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public nuint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll")]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle hidDeviceObject, out nint preparsedData);

    [DllImport("hid.dll")]
    private static extern bool HidD_FreePreparsedData(nint preparsedData);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(nint preparsedData, out HIDP_CAPS capabilities);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SetupDiGetClassDevsW(ref Guid classGuid, nint enumerator, nint hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(nint deviceInfoSet, nint deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(nint deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, nint deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, nint deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(nint deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, nint deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(nint deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, uint property, out uint propertyRegDataType, byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize);

    [DllImport("setupapi.dll")]
    private static extern bool SetupDiDestroyDeviceInfoList(nint deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, nint lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, nint hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle hFile, byte[] lpBuffer, int nNumberOfBytesToWrite, out uint lpNumberOfBytesWritten, ref NativeOverlapped lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle hFile, byte[] lpBuffer, int nNumberOfBytesToRead, out uint lpNumberOfBytesRead, ref NativeOverlapped lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResult(SafeFileHandle hFile, ref NativeOverlapped lpOverlapped, out uint lpNumberOfBytesTransferred, bool bWait);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIo(SafeFileHandle hFile);
    #endregion
}
