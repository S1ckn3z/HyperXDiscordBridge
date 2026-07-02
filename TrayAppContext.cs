using System.Diagnostics;
using System.Drawing.Drawing2D;
using Microsoft.Win32;

namespace HyperXDiscordBridge;

public class TrayAppContext : ApplicationContext
{
    private const string AutostartRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AutostartValueName = "HyperXDiscordBridge";

    private readonly NotifyIcon _trayIcon;
    private readonly Control _marshal = new(); // zum Umschalten auf den UI-Thread
    private readonly AppConfig _config;
    private readonly QuadCastLightController _light = new();
    private readonly HardwareMuteWatcher _hwWatcher = new();
    private readonly System.Windows.Forms.Timer _lightRefreshTimer;
    private MicController _mic;
    private DiscordRpcClient? _rpc;

    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _enabledItem;
    private readonly ToolStripMenuItem _autostartItem;

    private readonly Icon _iconLive;
    private readonly Icon _iconMuted;
    private readonly Icon _iconOffline;

    private bool _enabled = true;
    private bool _muted;      // zuletzt bestätigter Discord-Zustand
    private bool _connected;
    private bool _settingsOpen;
    private int _tickCount;
    private DateTime _lastNgenuityNotice = DateTime.MinValue;

    public TrayAppContext()
    {
        _marshal.CreateControl();

        _config = AppConfig.Load();
        _mic = CreateMic();
        _light.UnmutedColor = _config.GetUnmutedColor();
        _light.MutedColor = _config.GetMutedColor();

        // Touch-Knopf des QuadCast S per Vendor-HID auslesen (der Knopf meldet
        // sich nicht über den Windows-Mute) und nach Discord übertragen
        _hwWatcher.MutedValue = _config.HardwareMutedValue;
        _hwWatcher.MuteChanged += muted => RunOnUiThread(() => OnHardwareMute(muted));
        _hwWatcher.Start();

        _iconLive = CreateIcon(Color.FromArgb(46, 204, 113), crossed: false);
        _iconMuted = CreateIcon(Color.FromArgb(231, 76, 60), crossed: true);
        _iconOffline = CreateIcon(Color.FromArgb(130, 130, 130), crossed: false);

        _statusItem = new ToolStripMenuItem("Starte…") { Enabled = false };
        _enabledItem = new ToolStripMenuItem("Aktiv", null, (_, _) => ToggleEnabled()) { Checked = true };
        _autostartItem = new ToolStripMenuItem("Mit Windows starten", null, (_, _) => ToggleAutostart())
        {
            Checked = IsAutostartEnabled()
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_enabledItem);
        menu.Items.Add(_autostartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Einstellungen…", null, (_, _) => OpenSettings()));
        menu.Items.Add(new ToolStripMenuItem("Log öffnen", null, (_, _) => OpenFile(Log.LogPath)));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Beenden", null, (_, _) => ExitApp()));

        _trayIcon = new NotifyIcon
        {
            Icon = _iconOffline,
            Text = "HyperX Discord Bridge",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _trayIcon.DoubleClick += (_, _) => OpenSettings();

        // Im "Nur Licht"-Modus fällt die Firmware ohne regelmäßige Pakete auf ihr
        // eigenes Leuchtmuster zurück -> Zustand zyklisch neu senden
        _lightRefreshTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _lightRefreshTimer.Tick += (_, _) => OnTimerTick();
        _lightRefreshTimer.Start();

        if (_config.LightOnlyMode)
        {
            // Falls eine frühere Sitzung (Vollmodus) das Mikro gemutet zurückließ
            _mic.SetMute(false);
        }

        if (!_config.IsComplete)
        {
            SetStatus("Konfiguration unvollständig");
            // Dialog erst zeigen, wenn die Message-Loop läuft
            _marshal.BeginInvoke(() =>
            {
                MessageBox.Show(
                    "Willkommen! Es fehlen noch die Discord-Zugangsdaten.\n\n" +
                    "Lege unter https://discord.com/developers/applications eine Application an, " +
                    "trage unter OAuth2 die Redirect-URI http://127.0.0.1 ein und übernimm " +
                    "Client ID und Client Secret in den folgenden Einstellungen.",
                    "HyperX Discord Bridge", MessageBoxButtons.OK, MessageBoxIcon.Information);
                OpenSettings();
            });
            return;
        }

        StartRpc();
    }

    private MicController CreateMic()
    {
        var mic = new MicController(_config.MicrophoneNameMatch);
        mic.HardwareMuteChanged += muted => RunOnUiThread(() => OnHardwareMute(muted));
        return mic;
    }

    private void OnTimerTick()
    {
        if (!_enabled)
        {
            return;
        }

        // Mute-Überwachung aktiv halten, damit der Touch-Knopf erkannt wird
        if (_config.SyncHardwareMuteToDiscord)
        {
            _mic.EnsureConnected();
        }

        // Nur wenn Discord verbunden ist, greifen wir aktiv ein: Licht steuern
        // und ggf. NGENUITY beenden. Ist Discord aus, bleibt alles unangetastet.
        if (_config.LightOnlyMode && _connected)
        {
            if (++_tickCount % 5 == 0)
            {
                CheckNgenuityConflict();
            }
            _light.SetState(_muted);
        }
    }

    /// <summary>Touch-Knopf am Mikrofon betätigt -> Discord entsprechend self-muten.</summary>
    private void OnHardwareMute(bool muted)
    {
        if (!_config.SyncHardwareMuteToDiscord || !_enabled || !_connected || _rpc == null)
        {
            return;
        }
        if (muted == _muted)
        {
            return; // Discord ist bereits in diesem Zustand
        }
        Log.Info($"Übertrage Hardware-Mute nach Discord: {muted}");
        _rpc.RequestSelfMute(muted);
    }

    private void StartRpc()
    {
        _rpc = new DiscordRpcClient(_config);
        _rpc.StatusChanged += status => RunOnUiThread(() => SetStatus(status));
        _rpc.ConnectedChanged += connected => RunOnUiThread(() => OnConnectedChanged(connected));
        _rpc.MuteChanged += muted => RunOnUiThread(() => OnMuteChanged(muted));
        _rpc.Start();
        SetStatus("Suche Discord…");
    }

    private void OnConnectedChanged(bool connected)
    {
        if (_connected == connected) return;
        _connected = connected;
        if (!connected)
        {
            // Failsafe: Zustand unbekannt -> niemals "gemutet" anzeigen.
            // Lieber Licht an/Mikro frei, als fälschlich Mute signalisieren.
            _muted = false;
        }
        ApplyState();
    }

    private void OnMuteChanged(bool muted)
    {
        _muted = muted;
        ApplyState();
    }

    /// <summary>
    /// Wendet den aktuellen Soll-Zustand auf Mikrofon bzw. Licht an.
    /// Failsafe-Prinzip: "gemutet" wird nur dargestellt, wenn der Zustand
    /// frisch von Discord bestätigt wurde (verbunden + aktiv), sonst gilt
    /// immer der Unmuted-Zustand (Licht an).
    /// </summary>
    private void ApplyState()
    {
        bool showMuted = _enabled && _connected && _muted;

        if (_config.LightOnlyMode)
        {
            // Mikro hier bewusst nicht anfassen: es bleibt für andere Apps nutzbar,
            // auch ein manuelles Tap-Mute am Mikro wird nicht überschrieben
            _light.SetState(showMuted);
        }
        else
        {
            _mic.SetMute(showMuted);
        }

        UpdateIcon(showMuted);
    }

    private void ToggleEnabled()
    {
        _enabled = !_enabled;
        _enabledItem.Checked = _enabled;
        ApplyState();
    }

    private void OpenSettings()
    {
        if (_settingsOpen) return;
        _settingsOpen = true;
        try
        {
            bool wasLightOnly = _config.LightOnlyMode;
            using var form = new SettingsForm(_config, _light);
            if (form.ShowDialog() != DialogResult.OK)
            {
                return;
            }

            _config.Save();
            Log.Info("Einstellungen gespeichert" + (form.CredentialsChanged ? " (Zugangsdaten geändert)" : ""));

            _mic.Dispose();
            _mic = CreateMic();
            _light.UnmutedColor = _config.GetUnmutedColor();
            _light.MutedColor = _config.GetMutedColor();
            _hwWatcher.MutedValue = _config.HardwareMutedValue;

            if (wasLightOnly && !_config.LightOnlyMode)
            {
                // Licht-Modus verlassen: Licht nicht dunkel zurücklassen
                _light.SetColor(_light.UnmutedColor);
            }
            else if (!wasLightOnly && _config.LightOnlyMode)
            {
                // In den Licht-Modus gewechselt: unseren Endpoint-Mute freigeben
                _mic.SetMute(false);
            }

            if (_rpc == null)
            {
                if (_config.IsComplete) StartRpc();
            }
            else if (form.CredentialsChanged)
            {
                TokenStore.Delete();
                Application.Restart();
                return;
            }

            ApplyState();
        }
        finally
        {
            _settingsOpen = false;
        }
    }

    /// <summary>
    /// NGENUITY sendet laufend eigene Farbpakete und überschreibt unsere.
    /// Im "Nur Licht"-Modus wird es daher erkannt und je nach Einstellung
    /// automatisch beendet oder der Nutzer gewarnt.
    /// </summary>
    private void CheckNgenuityConflict()
    {
        try
        {
            var processes = Process.GetProcesses()
                .Where(p => p.ProcessName.Contains("NGENUITY", StringComparison.OrdinalIgnoreCase))
                .ToList();
            try
            {
                if (processes.Count == 0)
                {
                    return;
                }

                if (_config.AutoCloseNgenuity)
                {
                    foreach (var process in processes)
                    {
                        try
                        {
                            process.Kill();
                            Log.Info($"NGENUITY automatisch beendet (PID {process.Id})");
                        }
                        catch (Exception ex)
                        {
                            Log.Error("Konnte NGENUITY nicht beenden", ex);
                        }
                    }
                    if (DateTime.Now - _lastNgenuityNotice > TimeSpan.FromMinutes(10))
                    {
                        _lastNgenuityNotice = DateTime.Now;
                        _trayIcon.ShowBalloonTip(5000, "HyperX Discord Bridge",
                            "NGENUITY wurde automatisch beendet (übersteuert sonst die Lichtfarben).",
                            ToolTipIcon.Info);
                    }
                }
                else if (DateTime.Now - _lastNgenuityNotice > TimeSpan.FromMinutes(10))
                {
                    _lastNgenuityNotice = DateTime.Now;
                    _trayIcon.ShowBalloonTip(10000, "HyperX Discord Bridge",
                        "NGENUITY läuft und überschreibt die Lichtfarben. Bitte beenden — " +
                        "oder in den Einstellungen \"NGENUITY automatisch beenden\" aktivieren.",
                        ToolTipIcon.Warning);
                }
            }
            finally
            {
                foreach (var process in processes)
                {
                    process.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("NGENUITY-Prüfung fehlgeschlagen", ex);
        }
    }

    private void UpdateIcon(bool showMuted)
    {
        if (!_enabled || !_connected)
        {
            _trayIcon.Icon = _iconOffline;
        }
        else
        {
            _trayIcon.Icon = showMuted ? _iconMuted : _iconLive;
        }
    }

    private void SetStatus(string status)
    {
        _statusItem.Text = status;
        string text = "HyperX Discord Bridge – " + status;
        _trayIcon.Text = text.Length > 127 ? text[..127] : text;
    }

    private void RunOnUiThread(Action action)
    {
        if (_marshal.InvokeRequired)
        {
            _marshal.BeginInvoke(action);
        }
        else
        {
            action();
        }
    }

    private static bool IsAutostartEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(AutostartRegKey);
        return key?.GetValue(AutostartValueName) != null;
    }

    private void ToggleAutostart()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(AutostartRegKey);
            if (IsAutostartEnabled())
            {
                key.DeleteValue(AutostartValueName, throwOnMissingValue: false);
            }
            else
            {
                key.SetValue(AutostartValueName, $"\"{Application.ExecutablePath}\"");
            }
            _autostartItem.Checked = IsAutostartEnabled();
        }
        catch (Exception ex)
        {
            Log.Error("Autostart-Umschaltung fehlgeschlagen", ex);
        }
    }

    private static void OpenFile(string path)
    {
        try
        {
            if (!File.Exists(path)) File.WriteAllText(path, "");
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error($"Konnte {path} nicht öffnen", ex);
        }
    }

    private void ExitApp()
    {
        _lightRefreshTimer.Stop();
        _rpc?.Dispose();

        // Failsafe beim Beenden: nichts gemutet/dunkel zurücklassen
        if (_config.LightOnlyMode)
        {
            _light.SetColor(_light.UnmutedColor);
        }
        else
        {
            _mic.SetMute(false);
        }
        _hwWatcher.Dispose();
        _mic.Dispose();
        _light.Dispose();

        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        Application.Exit();
    }

    private static Icon CreateIcon(Color color, bool crossed)
    {
        using var bmp = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(color);
            g.FillEllipse(brush, 2, 2, 12, 12);
            if (crossed)
            {
                using var pen = new Pen(Color.White, 2f);
                g.DrawLine(pen, 5, 11, 11, 5);
            }
        }
        return Icon.FromHandle(bmp.GetHicon());
    }
}
