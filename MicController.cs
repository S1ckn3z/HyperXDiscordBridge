using NAudio.CoreAudioApi;

namespace HyperXDiscordBridge;

/// <summary>
/// Mutet das QuadCast auf Windows-Endpoint-Ebene (Core Audio) und überwacht
/// zugleich den Mute-Status: Der Touch-Knopf am Mikrofon schaltet denselben
/// Endpoint-Mute, sodass eine manuelle Stummschaltung erkannt werden kann.
///
/// Die Firmware koppelt das Licht an diesen Mute-Status:
/// Endpoint gemutet = Licht aus, Endpoint aktiv = Licht an.
/// </summary>
public class MicController : IDisposable
{
    private readonly string _nameMatch;
    private readonly object _lock = new();

    private MMDeviceEnumerator? _enumerator = new();
    private MMDevice? _device;
    private bool _subscribed;
    private bool _lastKnownMute;
    private DateTime _suppressUntil = DateTime.MinValue; // eigene Schreibvorgänge ausblenden

    /// <summary>Wird ausgelöst, wenn der Mute-Status von außen (Touch-Knopf) geändert wurde.</summary>
    public event Action<bool>? HardwareMuteChanged;

    public string? LastDeviceName { get; private set; }

    public MicController(string nameMatch)
    {
        _nameMatch = nameMatch;
    }

    /// <summary>Namen aller aktiven Aufnahmegeräte (für die Geräteauswahl im Dialog).</summary>
    public static List<string> ListCaptureDeviceNames()
    {
        var names = new List<string>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (dev)
                {
                    names.Add(dev.FriendlyName);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Aufnahmegeräte konnten nicht aufgelistet werden", ex);
        }
        return names;
    }

    /// <summary>Setzt den Mute-Status. Liefert false, wenn kein passendes Gerät gefunden wurde.</summary>
    public bool SetMute(bool mute)
    {
        lock (_lock)
        {
            if (!EnsureDevice())
            {
                return false;
            }

            try
            {
                var epv = _device!.AudioEndpointVolume;
                if (epv.Mute != mute)
                {
                    // Kurzes Fenster, damit die daraus folgende Benachrichtigung
                    // nicht als "vom Nutzer ausgelöst" gewertet wird
                    _suppressUntil = DateTime.UtcNow.AddMilliseconds(600);
                    epv.Mute = mute;
                    Log.Info($"Mikrofon '{_device.FriendlyName}' -> {(mute ? "MUTED (Licht aus)" : "LIVE (Licht an)")}");
                }
                _lastKnownMute = mute;
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("Mute-Umschaltung fehlgeschlagen", ex);
                ReleaseDevice();
                return false;
            }
        }
    }

    /// <summary>
    /// Stellt sicher, dass das Gerät geöffnet und die Mute-Überwachung aktiv ist.
    /// Regelmäßig aufrufen, damit der Touch-Knopf auch im Leerlauf erkannt wird.
    /// </summary>
    public void EnsureConnected()
    {
        lock (_lock)
        {
            EnsureDevice();
        }
    }

    private bool EnsureDevice()
    {
        if (_device != null)
        {
            try
            {
                if (_device.State != DeviceState.Active)
                {
                    ReleaseDevice();
                }
            }
            catch
            {
                ReleaseDevice();
            }
        }

        if (_device != null)
        {
            return true;
        }

        try
        {
            _enumerator ??= new MMDeviceEnumerator();
            foreach (var dev in _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                if (_device == null && dev.FriendlyName.Contains(_nameMatch, StringComparison.OrdinalIgnoreCase))
                {
                    _device = dev;
                    LastDeviceName = dev.FriendlyName;
                    _lastKnownMute = dev.AudioEndpointVolume.Mute;
                    dev.AudioEndpointVolume.OnVolumeNotification += OnVolumeNotification;
                    _subscribed = true;
                    Log.Info($"Mikrofon '{dev.FriendlyName}' wird überwacht (Mute={_lastKnownMute})");
                }
                else
                {
                    dev.Dispose();
                }
            }

            if (_device == null)
            {
                Log.Error($"Kein aktives Aufnahmegerät mit '{_nameMatch}' im Namen gefunden");
            }
            return _device != null;
        }
        catch (Exception ex)
        {
            Log.Error("Mikrofon konnte nicht ermittelt werden", ex);
            return false;
        }
    }

    private void OnVolumeNotification(AudioVolumeNotificationData data)
    {
        bool muted = data.Muted;
        bool external;
        lock (_lock)
        {
            if (muted == _lastKnownMute)
            {
                return; // keine echte Änderung
            }
            _lastKnownMute = muted;
            external = DateTime.UtcNow >= _suppressUntil; // sonst war es unser eigener Schreibvorgang
        }

        if (external)
        {
            Log.Info($"Hardware-Mute erkannt (Touch-Knopf): {(muted ? "MUTED" : "LIVE")}");
            HardwareMuteChanged?.Invoke(muted);
        }
    }

    private void ReleaseDevice()
    {
        if (_device != null)
        {
            try
            {
                if (_subscribed)
                {
                    _device.AudioEndpointVolume.OnVolumeNotification -= OnVolumeNotification;
                }
            }
            catch { }
            try { _device.Dispose(); } catch { }
        }
        _device = null;
        _subscribed = false;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            ReleaseDevice();
            try { _enumerator?.Dispose(); } catch { }
            _enumerator = null;
        }
    }
}
