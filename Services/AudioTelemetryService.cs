using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Arctis7PlusWidget.Services;

public sealed record AppAudioSession(
    uint ProcessId,
    string ProcessName,
    string DisplayName,
    int VolumePercent,
    bool IsMuted,
    float PeakLevel,
    bool IsActive
);

public sealed record AudioTelemetry(
    bool OutputFound,
    bool MicFound,
    string OutputEndpointName,
    float OutputPeak,
    float OutputLeftPeak,
    float OutputRightPeak,
    double OutputDbFs,
    float MicPeak,
    double MicDbFs,
    int SampleRateHz,
    int BitsPerSample,
    int Channels,
    double ActiveAudioKbps,
    double PeakAudioKbps,
    double MaxAudioKbps,
    double TotalStreamedMb,
    int OutputVolumePercent,
    float OutputVolumeDb,
    bool IsOutputMuted,
    int MicVolumePercent,
    float MicVolumeDb,
    bool IsMicMuted,
    IReadOnlyList<AppAudioSession> ActiveSessions
);

/// <summary>
/// Zero-dependency Windows CoreAudio COM service for live Arctis 7+ stereo signal, throughput, and per-app mixer.
/// </summary>
public sealed class AudioTelemetryService : IDisposable
{
    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IAudioMeterInformation = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");
    private static readonly Guid IID_IAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static readonly Guid IID_IAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    private static readonly PROPERTYKEY PKEY_Device_FriendlyName = new(
        new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);

    private static readonly PROPERTYKEY PKEY_AudioEngine_DeviceFormat = new(
        new Guid("F19F064D-082C-4E27-BC73-6882A1BB8E4C"), 0);

    private DateTime _lastSampleUtc = DateTime.UtcNow;
    private DateTime _nextEndpointRefreshUtc = DateTime.MinValue;
    private IMMDevice? _cachedOutputDevice;
    private IMMDevice? _cachedMicDevice;
    private string _cachedOutputName = "Arctis 7+";
    private double _totalStreamedBytes;
    private double _peakAudioKbps;

    private void EnsureEndpoints()
    {
        var now = DateTime.UtcNow;
        if (now < _nextEndpointRefreshUtc) return;

        try
        {
            var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(
                Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator)!)!;
            try
            {
                var newOutput = FindEndpoint(enumerator, EDataFlow.eRender, out string outputName);
                var newMic = FindEndpoint(enumerator, EDataFlow.eCapture, out _);

                if (_cachedOutputDevice is not null) Marshal.ReleaseComObject(_cachedOutputDevice);
                if (_cachedMicDevice is not null) Marshal.ReleaseComObject(_cachedMicDevice);

                _cachedOutputDevice = newOutput;
                _cachedMicDevice = newMic;
                _cachedOutputName = outputName;
            }
            finally
            {
                Marshal.ReleaseComObject(enumerator);
            }
        }
        catch
        {
            // Preserve the last known devices until the next refresh attempt.
        }
        finally
        {
            _nextEndpointRefreshUtc = now.AddSeconds(2);
        }
    }

    public AudioTelemetry Sample(bool includeSessions = true)
    {
        var now = DateTime.UtcNow;
        double dtSec = Math.Clamp((now - _lastSampleUtc).TotalSeconds, 0.01, 2.0);
        _lastSampleUtc = now;

        try
        {
            EnsureEndpoints();
            var outDev = _cachedOutputDevice;
            var micDev = _cachedMicDevice;
            string outName = _cachedOutputName;

            float outPeak = 0, outL = 0, outR = 0;
            int sampleRate = 48000, bits = 24, channels = 2;
            int outVol = 100;
            float outVolDb = 0f;
            bool outMuted = false;
            List<AppAudioSession> sessions = [];

            if (outDev is not null)
            {
                try
                {
                    GetStereoPeaks(outDev, out outPeak, out outL, out outR);
                    GetVolume(outDev, out outVol, out outVolDb, out outMuted);
                    GetFormat(outDev, out sampleRate, out bits, out channels);
                    if (includeSessions)
                    {
                        sessions = GetAudioSessions(outDev);
                    }
                }
                catch
                {
                    // The endpoint may disappear between refreshes; the next refresh will recover it.
                }
            }

            float micPeak = 0;
            int micVol = 100;
            float micVolDb = 0f;
            bool micMuted = false;
            if (micDev is not null)
            {
                try
                {
                    GetStereoPeaks(micDev, out micPeak, out _, out _);
                    GetVolume(micDev, out micVol, out micVolDb, out micMuted);
                }
                catch
                {
                    // The endpoint may disappear between refreshes; the next refresh will recover it.
                }
            }

            double maxKbps = sampleRate * bits * channels / 1000.0;
            double activeOutKbps = outPeak > 0.0002f ? maxKbps : 0.0;
            double activeMicKbps = micPeak > 0.0005f ? (48000 * 16 * 1 / 1000.0) : 0.0;
            double activeTotalKbps = activeOutKbps + activeMicKbps;

            if (activeTotalKbps > _peakAudioKbps) _peakAudioKbps = activeTotalKbps;
            _totalStreamedBytes += (activeTotalKbps * 1000.0 / 8.0) * dtSec;

            return new AudioTelemetry(
                OutputFound: outDev is not null,
                MicFound: micDev is not null,
                OutputEndpointName: outName,
                OutputPeak: Math.Clamp(outPeak, 0f, 1f),
                OutputLeftPeak: Math.Clamp(outL, 0f, 1f),
                OutputRightPeak: Math.Clamp(outR, 0f, 1f),
                OutputDbFs: ToDbFs(outPeak),
                MicPeak: Math.Clamp(micPeak, 0f, 1f),
                MicDbFs: ToDbFs(micPeak),
                SampleRateHz: sampleRate,
                BitsPerSample: bits,
                Channels: channels,
                ActiveAudioKbps: activeTotalKbps,
                PeakAudioKbps: _peakAudioKbps,
                MaxAudioKbps: maxKbps,
                TotalStreamedMb: _totalStreamedBytes / (1024.0 * 1024.0),
                OutputVolumePercent: outVol,
                OutputVolumeDb: outVolDb,
                IsOutputMuted: outMuted,
                MicVolumePercent: micVol,
                MicVolumeDb: micVolDb,
                IsMicMuted: micMuted,
                ActiveSessions: sessions);
        }
        catch
        {
            return new AudioTelemetry(
                false, false, "Arctis 7+", 0, 0, 0, -96, 0, -96,
                48000, 24, 2, 0, _peakAudioKbps, 2304, _totalStreamedBytes / (1024.0 * 1024.0),
                100, 0, false, 100, 0, false, []);
        }
    }

    public void SetSessionVolume(uint processId, int percent)
    {
        WithSession(processId, simpleVol =>
        {
            var ctx = Guid.Empty;
            simpleVol.SetMasterVolume(Math.Clamp(percent / 100f, 0f, 1f), ref ctx);
        });
    }

    public void SetSessionMuted(uint processId, bool muted)
    {
        WithSession(processId, simpleVol =>
        {
            var ctx = Guid.Empty;
            simpleVol.SetMute(muted, ref ctx);
        });
    }

    public void SetOutputVolume(int percent)
    {
        WithEndpoint(EDataFlow.eRender, dev =>
        {
            if (ActivateVolume(dev) is { } vol)
            {
                try
                {
                    var ctx = Guid.Empty;
                    vol.SetMasterVolumeLevelScalar(Math.Clamp(percent / 100f, 0f, 1f), ref ctx);
                }
                finally { Marshal.ReleaseComObject(vol); }
            }
        });
    }

    public void SetOutputMuted(bool muted)
    {
        WithEndpoint(EDataFlow.eRender, dev =>
        {
            if (ActivateVolume(dev) is { } vol)
            {
                try
                {
                    var ctx = Guid.Empty;
                    vol.SetMute(muted, ref ctx);
                }
                finally { Marshal.ReleaseComObject(vol); }
            }
        });
    }

    public void SetMicVolume(int percent)
    {
        WithEndpoint(EDataFlow.eCapture, dev =>
        {
            if (ActivateVolume(dev) is { } vol)
            {
                try
                {
                    var ctx = Guid.Empty;
                    vol.SetMasterVolumeLevelScalar(Math.Clamp(percent / 100f, 0f, 1f), ref ctx);
                }
                finally { Marshal.ReleaseComObject(vol); }
            }
        });
    }

    public void SetMicMuted(bool muted)
    {
        WithEndpoint(EDataFlow.eCapture, dev =>
        {
            if (ActivateVolume(dev) is { } vol)
            {
                try
                {
                    var ctx = Guid.Empty;
                    vol.SetMute(muted, ref ctx);
                }
                finally { Marshal.ReleaseComObject(vol); }
            }
        });
    }

    private static double ToDbFs(float linear) =>
        linear > 0.000015f ? Math.Max(-96.0, 20.0 * Math.Log10(linear)) : -96.0;

    private void WithSession(uint targetPid, Action<ISimpleAudioVolume> action)
    {
        WithEndpoint(EDataFlow.eRender, dev =>
        {
            var iid = IID_IAudioSessionManager2;
            dev.Activate(ref iid, 23, nint.Zero, out var mgrObj);
            if (mgrObj is not IAudioSessionManager2 mgr) return;
            try
            {
                mgr.GetSessionEnumerator(out var enumObj);
                try
                {
                    enumObj.GetCount(out int count);
                    for (int i = 0; i < count; i++)
                    {
                        enumObj.GetSession(i, out var ctrl);
                        try
                        {
                            if (ctrl is IAudioSessionControl2 ctrl2)
                            {
                                ctrl2.GetProcessId(out uint pid);
                                if (pid == targetPid && ctrl is ISimpleAudioVolume simpleVol)
                                {
                                    action(simpleVol);
                                    return;
                                }
                            }
                        }
                        finally { Marshal.ReleaseComObject(ctrl); }
                    }
                }
                finally { Marshal.ReleaseComObject(enumObj); }
            }
            finally { Marshal.ReleaseComObject(mgr); }
        });
    }

    private static List<AppAudioSession> GetAudioSessions(IMMDevice dev)
    {
        var list = new List<AppAudioSession>();
        try
        {
            var iid = IID_IAudioSessionManager2;
            dev.Activate(ref iid, 23, nint.Zero, out var mgrObj);
            if (mgrObj is not IAudioSessionManager2 mgr) return list;

            try
            {
                mgr.GetSessionEnumerator(out var enumObj);
                try
                {
                    enumObj.GetCount(out int count);
                    for (int i = 0; i < count; i++)
                    {
                        enumObj.GetSession(i, out var ctrl);
                        try
                        {
                            if (ctrl is not IAudioSessionControl2 ctrl2) continue;
                            ctrl.GetState(out var state);
                            if (state == AudioSessionState.AudioSessionStateExpired) continue;

                            ctrl2.GetProcessId(out uint pid);
                            if (pid == 0) continue;

                            string procName = "System";
                            try
                            {
                                using var p = Process.GetProcessById((int)pid);
                                procName = p.ProcessName;
                            }
                            catch { }

                            ctrl.GetDisplayName(out string? disp);
                            string label = !string.IsNullOrWhiteSpace(disp) && !disp.StartsWith("@")
                                ? disp
                                : procName;

                            int volPct = 100;
                            bool muted = false;
                            if (ctrl is ISimpleAudioVolume sv)
                            {
                                sv.GetMasterVolume(out float v);
                                sv.GetMute(out muted);
                                volPct = (int)Math.Round(v * 100f);
                            }

                            float peak = 0;
                            if (ctrl is IAudioMeterInformation meter)
                            {
                                meter.GetPeakValue(out peak);
                            }

                            list.Add(new AppAudioSession(
                                ProcessId: pid,
                                ProcessName: procName,
                                DisplayName: label,
                                VolumePercent: volPct,
                                IsMuted: muted,
                                PeakLevel: Math.Clamp(peak, 0f, 1f),
                                IsActive: state == AudioSessionState.AudioSessionStateActive));
                        }
                        finally { Marshal.ReleaseComObject(ctrl); }
                    }
                }
                finally { Marshal.ReleaseComObject(enumObj); }
            }
            finally { Marshal.ReleaseComObject(mgr); }
        }
        catch { }

        return list
            .GroupBy(s => s.ProcessId)
            .Select(g => g.First())
            .OrderByDescending(s => s.IsActive)
            .ThenByDescending(s => s.PeakLevel)
            .Take(8)
            .ToList();
    }

    private void WithEndpoint(EDataFlow flow, Action<IMMDevice> action)
    {
        try
        {
            EnsureEndpoints();
            var dev = flow == EDataFlow.eRender ? _cachedOutputDevice : _cachedMicDevice;
            if (dev is not null) action(dev);
        }
        catch { }
    }

    private static IMMDevice? FindEndpoint(IMMDeviceEnumerator enumerator, EDataFlow flow, out string friendlyName)
    {
        friendlyName = "Arctis 7+";
        enumerator.EnumAudioEndpoints(flow, 0x00000001 /* ACTIVE */, out var collection);
        try
        {
            collection.GetCount(out uint count);
            IMMDevice? fallbackSonar = null;
            string fallbackSonarName = string.Empty;

            for (uint i = 0; i < count; i++)
            {
                collection.Item(i, out var dev);
                string name = GetFriendlyName(dev);
                if (name.Contains("Arctis 7+", StringComparison.OrdinalIgnoreCase))
                {
                    if (fallbackSonar is not null) Marshal.ReleaseComObject(fallbackSonar);
                    friendlyName = name;
                    return dev;
                }

                if (fallbackSonar is null && name.Contains("SteelSeries Sonar", StringComparison.OrdinalIgnoreCase))
                {
                    fallbackSonar = dev;
                    fallbackSonarName = name;
                }
                else
                {
                    Marshal.ReleaseComObject(dev);
                }
            }

            if (fallbackSonar is not null)
            {
                friendlyName = fallbackSonarName;
                return fallbackSonar;
            }
        }
        finally
        {
            Marshal.ReleaseComObject(collection);
        }

        try
        {
            enumerator.GetDefaultAudioEndpoint(flow, ERole.eMultimedia, out var defDev);
            friendlyName = GetFriendlyName(defDev);
            return defDev;
        }
        catch
        {
            return null;
        }
    }

    private static string GetFriendlyName(IMMDevice dev)
    {
        try
        {
            dev.OpenPropertyStore(0, out var store);
            try
            {
                var key = PKEY_Device_FriendlyName;
                store.GetValue(ref key, out var pv);
                try
                {
                    if (pv.vt == 31 && pv.data1 != nint.Zero)
                    {
                        return Marshal.PtrToStringUni(pv.data1) ?? "Audio Device";
                    }
                }
                finally { PropVariantClear(ref pv); }
            }
            finally { Marshal.ReleaseComObject(store); }
        }
        catch { }
        return "Audio Device";
    }

    private static void GetFormat(IMMDevice dev, out int sampleRate, out int bitsPerSample, out int channels)
    {
        sampleRate = 48000;
        bitsPerSample = 24;
        channels = 2;
        try
        {
            dev.OpenPropertyStore(0, out var store);
            try
            {
                var key = PKEY_AudioEngine_DeviceFormat;
                store.GetValue(ref key, out var pv);
                try
                {
                    if (pv.vt == 65 && pv.data2 != nint.Zero)
                    {
                        var wfx = Marshal.PtrToStructure<WAVEFORMATEX>(pv.data2);
                        if (wfx.nSamplesPerSec > 0) sampleRate = (int)wfx.nSamplesPerSec;
                        if (wfx.wBitsPerSample > 0) bitsPerSample = wfx.wBitsPerSample;
                        if (wfx.nChannels > 0) channels = wfx.nChannels;
                    }
                }
                finally { PropVariantClear(ref pv); }
            }
            finally { Marshal.ReleaseComObject(store); }
        }
        catch { }
    }

    private static void GetStereoPeaks(IMMDevice dev, out float masterPeak, out float leftPeak, out float rightPeak)
    {
        masterPeak = 0f;
        leftPeak = 0f;
        rightPeak = 0f;
        var iid = IID_IAudioMeterInformation;
        dev.Activate(ref iid, 23, nint.Zero, out var obj);
        if (obj is IAudioMeterInformation meter)
        {
            try
            {
                meter.GetPeakValue(out masterPeak);
                meter.GetMeteringChannelCount(out uint ch);
                if (ch >= 2)
                {
                    float[] peaks = new float[ch];
                    meter.GetChannelsPeakValues(ch, peaks);
                    leftPeak = peaks[0];
                    rightPeak = peaks[1];
                }
                else
                {
                    leftPeak = masterPeak;
                    rightPeak = masterPeak;
                }
            }
            finally { Marshal.ReleaseComObject(meter); }
        }
    }

    private static IAudioEndpointVolume? ActivateVolume(IMMDevice dev)
    {
        var iid = IID_IAudioEndpointVolume;
        dev.Activate(ref iid, 23, nint.Zero, out var obj);
        return obj as IAudioEndpointVolume;
    }

    public void Dispose()
    {
        if (_cachedOutputDevice is not null)
        {
            Marshal.ReleaseComObject(_cachedOutputDevice);
            _cachedOutputDevice = null;
        }
        if (_cachedMicDevice is not null)
        {
            Marshal.ReleaseComObject(_cachedMicDevice);
            _cachedMicDevice = null;
        }
    }

    private static void GetVolume(IMMDevice dev, out int percent, out float db, out bool muted)
    {
        percent = 100;
        db = 0f;
        muted = false;
        if (ActivateVolume(dev) is { } vol)
        {
            try
            {
                vol.GetMasterVolumeLevelScalar(out float scalar);
                vol.GetMasterVolumeLevel(out db);
                vol.GetMute(out muted);
                percent = (int)Math.Round(scalar * 100f);
            }
            finally { Marshal.ReleaseComObject(vol); }
        }
    }

    #region CoreAudio COM Interop
    private enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }
    private enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }
    private enum AudioSessionState { AudioSessionStateInactive = 0, AudioSessionStateActive = 1, AudioSessionStateExpired = 2 }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
        public PROPERTYKEY(Guid fmtid, uint pid) { this.fmtid = fmtid; this.pid = pid; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public nint data1;
        public nint data2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);
        int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppEndpoint);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        int GetCount(out uint pcDevices);
        int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, uint dwClsCtx, nint pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        int GetCount(out uint cProps);
        int GetAt(uint iProp, out PROPERTYKEY pkey);
        int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        int GetPeakValue(out float pfPeak);
        int GetMeteringChannelCount(out uint pnChannels);
        int GetChannelsPeakValues(uint u32ChannelCount, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] float[] afPeakValues);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(nint pNotify);
        int UnregisterControlChangeNotify(nint pNotify);
        int GetChannelCount(out uint pnChannelCount);
        int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        int GetMasterVolumeLevel(out float pfLevelDB);
        int GetMasterVolumeLevelScalar(out float pfLevel);
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        int GetAudioSessionControl(nint AudioSessionGuid, uint StreamFlags, out nint SessionControl);
        int GetSimpleAudioVolume(nint AudioSessionGuid, uint StreamFlags, out nint AudioVolume);
        int GetSessionEnumerator(out IAudioSessionEnumerator SessionEnum);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        int GetCount(out int SessionCount);
        int GetSession(int SessionCount, out IAudioSessionControl Session);
    }

    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        int GetState(out AudioSessionState pRetVal);
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
        int GetGroupingParam(out Guid pRetVal);
        int SetGroupingParam(ref Guid Override, ref Guid EventContext);
        int RegisterAudioSessionNotification(nint NewNotifications);
        int UnregisterAudioSessionNotification(nint NewNotifications);
    }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        int GetState(out AudioSessionState pRetVal);
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
        int GetGroupingParam(out Guid pRetVal);
        int SetGroupingParam(ref Guid Override, ref Guid EventContext);
        int RegisterAudioSessionNotification(nint NewNotifications);
        int UnregisterAudioSessionNotification(nint NewNotifications);
        int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        int GetProcessId(out uint pRetVal);
        int IsSystemSoundsSession();
        int SetDuckingPreference(bool optOut);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        int SetMasterVolume(float fLevel, ref Guid EventContext);
        int GetMasterVolume(out float pfLevel);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid EventContext);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }
    #endregion
}
