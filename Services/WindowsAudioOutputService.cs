using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using System.Runtime.InteropServices;
using ShowCuePlayer.Models;

namespace ShowCuePlayer.Services;

/// <summary>
/// Enumerates active Windows render endpoints, switches default render device,
/// and reads/writes Windows system endpoint master volume & mute via Core Audio.
/// </summary>
public static class WindowsAudioOutputService
{
    public static IReadOnlyList<AudioOutputEndpoint> GetActiveOutputs()
    {
        using var enumerator = new MMDeviceEnumerator();
        string? defaultId = null;
        try
        {
            using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            defaultId = defaultDevice.ID;
        }
        catch { /* Windows can temporarily have no default endpoint. */ }

        var outputs = new List<AudioOutputEndpoint>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (device)
            {
                outputs.Add(new AudioOutputEndpoint(
                    device.ID,
                    string.IsNullOrWhiteSpace(device.FriendlyName) ? device.ID : device.FriendlyName,
                    string.Equals(device.ID, defaultId, StringComparison.OrdinalIgnoreCase)));
            }
        }
        return outputs.OrderByDescending(device => device.IsDefault)
            .ThenBy(device => device.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static void SetDefaultOutput(string endpointId)
    {
        if (string.IsNullOrWhiteSpace(endpointId))
            throw new ArgumentException("Audio endpoint is required.", nameof(endpointId));

        var client = (IPolicyConfig)new PolicyConfigClient();
        try
        {
            SetRole(client, endpointId, ERole.Console);
            SetRole(client, endpointId, ERole.Multimedia);
            SetRole(client, endpointId, ERole.Communications);
        }
        finally
        {
            if (Marshal.IsComObject(client)) Marshal.FinalReleaseComObject(client);
        }
    }

    internal static MMDevice? ResolveRenderDevice(MMDeviceEnumerator enumerator, string? endpointId)
    {
        if (!string.IsNullOrWhiteSpace(endpointId))
        {
            try
            {
                var device = enumerator.GetDevice(endpointId);
                if (device.State == DeviceState.Active)
                    return device;
                device.Dispose();
            }
            catch { /* fall back to system default render endpoint */ }
        }

        try
        {
            return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        }
        catch
        {
            try
            {
                return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
            }
            catch
            {
                return null;
            }
        }
    }

    public static bool TryGetEndpointVolume(string? endpointId, out double volume, out bool isMuted)
    {
        volume = 1.0;
        isMuted = false;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = ResolveRenderDevice(enumerator, endpointId);
            if (device is null) return false;
            var ep = device.AudioEndpointVolume;
            volume = Math.Clamp(ep.MasterVolumeLevelScalar, 0.0, 1.0);
            isMuted = ep.Mute;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TrySetEndpointVolume(string? endpointId, double volume, bool unmuteIfPositive = true)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = ResolveRenderDevice(enumerator, endpointId);
            if (device is null) return false;
            var ep = device.AudioEndpointVolume;
            var clamped = (float)Math.Clamp(double.IsFinite(volume) ? volume : 1.0, 0.0, 1.0);
            ep.MasterVolumeLevelScalar = clamped;
            if (unmuteIfPositive && clamped > 0.001f && ep.Mute)
                ep.Mute = false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TrySetEndpointMute(string? endpointId, bool muted)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = ResolveRenderDevice(enumerator, endpointId);
            if (device is null) return false;
            device.AudioEndpointVolume.Mute = muted;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void SetRole(IPolicyConfig client, string endpointId, ERole role)
    {
        var result = client.SetDefaultEndpoint(endpointId, role);
        if (result < 0) Marshal.ThrowExceptionForHR(result);
    }

    private enum ERole
    {
        Console = 0,
        Multimedia = 1,
        Communications = 2
    }

    [ComImport]
    [Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class PolicyConfigClient
    {
    }

    [ComImport]
    [Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId, IntPtr format);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int defaultFormat, IntPtr format);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId, IntPtr endpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int defaultPeriod, IntPtr period, IntPtr minimumPeriod);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string deviceId, IntPtr period);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string deviceId, IntPtr mode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string deviceId, IntPtr mode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string deviceId, IntPtr key, IntPtr value);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string deviceId, IntPtr key, IntPtr value);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, ERole role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int visible);
    }
}

/// <summary>
/// Maintains a live 2-way Core Audio connection to the active Windows render endpoint
/// so dragging the app slider updates PC volume smoothly without COM churn, and external
/// Windows volume keys/taskbar changes sync back into the UI in real time.
/// </summary>
public sealed class WindowsSystemVolumeMonitor : IDisposable
{
    private static readonly Guid SelfEventContext = new("7A91E43B-9C4E-4F21-8B5D-1E7C3A924F08");
    private readonly object _gate = new();
    private MMDeviceEnumerator? _enumerator;
    private DefaultDeviceNotificationBridge? _notificationBridge;
    private MMDevice? _device;
    private AudioEndpointVolume? _endpointVolume;
    private string? _attachedEndpointId;
    private bool _disposed;

    public bool IsAttached
    {
        get { lock (_gate) return !_disposed && _endpointVolume is not null; }
    }

    public double CurrentVolume { get; private set; } = 1.0;
    public bool IsMuted { get; private set; }
    public string? AttachedEndpointId
    {
        get { lock (_gate) return _attachedEndpointId; }
    }

    public event Action<double, bool>? VolumeChanged;

    private void EnsureEnumeratorLocked()
    {
        if (_enumerator is not null) return;
        _enumerator = new MMDeviceEnumerator();
        _notificationBridge = new DefaultDeviceNotificationBridge(this);
        try { _enumerator.RegisterEndpointNotificationCallback(_notificationBridge); }
        catch { /* non-fatal */ }
    }

    public bool TryAttach(string? endpointId = null, bool raiseInitialEvent = true)
    {
        double vol;
        bool muted;
        lock (_gate)
        {
            if (_disposed) return false;
            try
            {
                EnsureEnumeratorLocked();
                DetachEndpointLocked();

                var device = WindowsAudioOutputService.ResolveRenderDevice(_enumerator!, endpointId);
                if (device is null) return false;

                var epVol = device.AudioEndpointVolume;
                epVol.NotificationGuid = SelfEventContext;
                epVol.OnVolumeNotification += OnOsVolumeNotification;

                _device = device;
                _endpointVolume = epVol;
                _attachedEndpointId = device.ID;
                vol = Math.Clamp(epVol.MasterVolumeLevelScalar, 0.0, 1.0);
                muted = epVol.Mute;
                CurrentVolume = vol;
                IsMuted = muted;
            }
            catch
            {
                DetachEndpointLocked();
                return false;
            }
        }

        if (raiseInitialEvent)
            VolumeChanged?.Invoke(vol, muted);
        return true;
    }

    public bool SetVolume(double volume, bool unmuteIfPositive = true)
    {
        var clamped = (float)Math.Clamp(double.IsFinite(volume) ? volume : 1.0, 0.0, 1.0);
        lock (_gate)
        {
            if (_disposed) return false;
            if (_endpointVolume is null)
            {
                // Lazy re-attach on default device if needed
                if (!TryAttachInternalLocked(_attachedEndpointId))
                    return false;
            }

            try
            {
                // Clear mute BEFORE setting volume scalar to prevent a 1-frame muted echo
                if (unmuteIfPositive && clamped > 0.001f && _endpointVolume!.Mute)
                {
                    _endpointVolume.Mute = false;
                    IsMuted = false;
                }
                _endpointVolume!.MasterVolumeLevelScalar = clamped;
                CurrentVolume = clamped;
                return true;
            }
            catch
            {
                DetachEndpointLocked();
                return false;
            }
        }
    }

    public bool SetMute(bool muted)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            if (_endpointVolume is null && !TryAttachInternalLocked(_attachedEndpointId))
                return false;

            try
            {
                _endpointVolume!.Mute = muted;
                IsMuted = muted;
                return true;
            }
            catch
            {
                DetachEndpointLocked();
                return false;
            }
        }
    }

    private bool TryAttachInternalLocked(string? endpointId)
    {
        if (_disposed) return false;
        try
        {
            EnsureEnumeratorLocked();
            DetachEndpointLocked();
            var device = WindowsAudioOutputService.ResolveRenderDevice(_enumerator!, endpointId);
            if (device is null) return false;
            var epVol = device.AudioEndpointVolume;
            epVol.NotificationGuid = SelfEventContext;
            epVol.OnVolumeNotification += OnOsVolumeNotification;
            _device = device;
            _endpointVolume = epVol;
            _attachedEndpointId = device.ID;
            CurrentVolume = Math.Clamp(epVol.MasterVolumeLevelScalar, 0.0, 1.0);
            IsMuted = epVol.Mute;
            return true;
        }
        catch
        {
            DetachEndpointLocked();
            return false;
        }
    }

    private void OnOsVolumeNotification(AudioVolumeNotificationData data)
    {
        if (_disposed) return;
        // Ignore echoes triggered by our own SetVolume/SetMute calls to prevent slider rubber-banding
        if (data.EventContext == SelfEventContext) return;
        var vol = Math.Clamp((double)data.MasterVolume, 0.0, 1.0);
        var muted = data.Muted;
        CurrentVolume = vol;
        IsMuted = muted;
        VolumeChanged?.Invoke(vol, muted);
    }

    private void HandleDefaultRenderDeviceChanged(string? defaultDeviceId)
    {
        if (_disposed) return;
        // Never re-enter Core Audio synchronously inside IMMNotificationClient callback
        _ = Task.Run(() => TryAttach(defaultDeviceId, raiseInitialEvent: true));
    }

    private void DetachEndpointLocked()
    {
        if (_endpointVolume is not null)
        {
            try { _endpointVolume.OnVolumeNotification -= OnOsVolumeNotification; } catch { }
            _endpointVolume = null;
        }
        if (_device is not null)
        {
            try { _device.Dispose(); } catch { }
            _device = null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            DetachEndpointLocked();
            if (_enumerator is not null)
            {
                if (_notificationBridge is not null)
                {
                    try { _enumerator.UnregisterEndpointNotificationCallback(_notificationBridge); } catch { }
                    _notificationBridge = null;
                }
                try { _enumerator.Dispose(); } catch { }
                _enumerator = null;
            }
        }
    }

    private sealed class DefaultDeviceNotificationBridge : IMMNotificationClient
    {
        private readonly WindowsSystemVolumeMonitor _owner;
        public DefaultDeviceNotificationBridge(WindowsSystemVolumeMonitor owner) => _owner = owner;

        public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
        public void OnDeviceAdded(string pwstrDeviceId) { }
        public void OnDeviceRemoved(string deviceId) { }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow == DataFlow.Render && role == Role.Multimedia)
                _owner.HandleDefaultRenderDeviceChanged(defaultDeviceId);
        }
    }
}
