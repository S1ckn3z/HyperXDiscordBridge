using System.Diagnostics;

namespace HyperXDiscordBridge;

/// <summary>
/// Einstellungsdialog. Schreibt bei OK direkt in das übergebene AppConfig-Objekt
/// (Speichern übernimmt der Aufrufer). CredentialsChanged zeigt an, ob die
/// Discord-Zugangsdaten geändert wurden (erfordert Neuverbindung).
/// </summary>
public class SettingsForm : Form
{
    private readonly AppConfig _config;
    private readonly QuadCastLightController _light;

    private readonly TextBox _clientId;
    private readonly TextBox _clientSecret;
    private readonly ComboBox _micName;
    private readonly CheckBox _syncHardware;
    private readonly RadioButton _modeFull;
    private readonly RadioButton _modeLight;
    private readonly Panel _unmutedPreview;
    private readonly Panel _mutedPreview;
    private readonly CheckBox _mutedOff;
    private readonly Button _unmutedPick;
    private readonly Button _mutedPick;
    private readonly Button _testButton;
    private readonly CheckBox _autoCloseNgenuity;

    public bool CredentialsChanged { get; private set; }

    public SettingsForm(AppConfig config, QuadCastLightController light)
    {
        _config = config;
        _light = light;

        Text = "HyperX Discord Bridge – Einstellungen";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(460, 620);
        Font = new Font("Segoe UI", 9f);

        // --- Discord ---
        var discordGroup = new GroupBox { Text = "Discord-Application", Bounds = new Rectangle(12, 12, 436, 130) };
        discordGroup.Controls.Add(new Label { Text = "Client ID:", Location = new Point(12, 28), AutoSize = true });
        _clientId = new TextBox { Bounds = new Rectangle(110, 24, 310, 23), Text = config.ClientId };
        discordGroup.Controls.Add(_clientId);
        discordGroup.Controls.Add(new Label { Text = "Client Secret:", Location = new Point(12, 60), AutoSize = true });
        _clientSecret = new TextBox { Bounds = new Rectangle(110, 56, 310, 23), Text = config.ClientSecret, UseSystemPasswordChar = true };
        discordGroup.Controls.Add(_clientSecret);
        var portalLink = new LinkLabel
        {
            Text = "Developer Portal öffnen (OAuth2 → Redirect http://127.0.0.1 eintragen)",
            Location = new Point(12, 94),
            AutoSize = true,
        };
        portalLink.LinkClicked += (_, _) => Process.Start(new ProcessStartInfo("https://discord.com/developers/applications") { UseShellExecute = true });
        discordGroup.Controls.Add(portalLink);
        Controls.Add(discordGroup);

        // --- Mikrofon ---
        var micGroup = new GroupBox { Text = "Mikrofon", Bounds = new Rectangle(12, 150, 436, 100) };
        micGroup.Controls.Add(new Label { Text = "Gerät:", Location = new Point(12, 28), AutoSize = true });
        _micName = new ComboBox { Bounds = new Rectangle(140, 24, 280, 23), DropDownStyle = ComboBoxStyle.DropDown };
        foreach (var name in MicController.ListCaptureDeviceNames())
        {
            _micName.Items.Add(name);
        }
        PreselectDevice(config.MicrophoneNameMatch);
        micGroup.Controls.Add(_micName);
        _syncHardware = new CheckBox
        {
            Text = "Stummschalten am Touch-Knopf nach Discord übertragen",
            Location = new Point(12, 60),
            AutoSize = true,
            Checked = config.SyncHardwareMuteToDiscord,
        };
        micGroup.Controls.Add(_syncHardware);
        Controls.Add(micGroup);

        // --- Modus ---
        var modeGroup = new GroupBox { Text = "Verhalten bei Discord-Mute", Bounds = new Rectangle(12, 258, 436, 110) };
        _modeFull = new RadioButton
        {
            Text = "Mikrofon stummschalten und Licht aus (empfohlen)",
            Location = new Point(12, 24),
            AutoSize = true,
            Checked = !config.LightOnlyMode,
        };
        _modeLight = new RadioButton
        {
            Text = "Nur Licht umschalten – Mikrofon bleibt für andere Apps aktiv",
            Location = new Point(12, 50),
            AutoSize = true,
            Checked = config.LightOnlyMode,
        };
        var modeHint = new Label
        {
            Text = "Im \"Nur Licht\"-Modus wird die RGB-Beleuchtung direkt angesteuert.",
            Location = new Point(30, 76),
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
        };
        modeGroup.Controls.AddRange([_modeFull, _modeLight, modeHint]);
        Controls.Add(modeGroup);

        // --- Farben / Licht-Modus ---
        var colorGroup = new GroupBox { Text = "Lichtfarben (nur im \"Nur Licht\"-Modus)", Bounds = new Rectangle(12, 378, 436, 180) };

        colorGroup.Controls.Add(new Label { Text = "Nicht gemutet:", Location = new Point(12, 30), AutoSize = true });
        _unmutedPreview = new Panel { Bounds = new Rectangle(140, 26, 46, 23), BorderStyle = BorderStyle.FixedSingle, BackColor = config.GetUnmutedColor() };
        _unmutedPick = new Button { Text = "Wählen…", Bounds = new Rectangle(196, 25, 80, 25) };
        _unmutedPick.Click += (_, _) => PickColor(_unmutedPreview);
        colorGroup.Controls.AddRange([_unmutedPreview, _unmutedPick]);

        _mutedOff = new CheckBox
        {
            Text = "Bei Mute: Licht komplett aus",
            Location = new Point(12, 62),
            AutoSize = true,
            Checked = config.GetMutedColor().ToArgb() == Color.Black.ToArgb(),
        };
        _mutedOff.CheckedChanged += (_, _) => UpdateMutedControls();
        colorGroup.Controls.Add(_mutedOff);

        colorGroup.Controls.Add(new Label { Text = "Mute-Farbe:", Location = new Point(12, 96), AutoSize = true });
        _mutedPreview = new Panel { Bounds = new Rectangle(140, 92, 46, 23), BorderStyle = BorderStyle.FixedSingle, BackColor = config.GetMutedColor() };
        _mutedPick = new Button { Text = "Wählen…", Bounds = new Rectangle(196, 91, 80, 25) };
        _mutedPick.Click += (_, _) => PickColor(_mutedPreview);
        _testButton = new Button { Text = "Lichttest (2 s)", Bounds = new Rectangle(310, 91, 110, 25) };
        _testButton.Click += (_, _) => RunLightTest();
        colorGroup.Controls.AddRange([_mutedPreview, _mutedPick, _testButton]);

        _autoCloseNgenuity = new CheckBox
        {
            Text = "NGENUITY automatisch beenden (überschreibt sonst die Farben)",
            Location = new Point(12, 130),
            AutoSize = true,
            Checked = config.AutoCloseNgenuity,
        };
        colorGroup.Controls.Add(_autoCloseNgenuity);
        Controls.Add(colorGroup);

        // --- Buttons ---
        var okButton = new Button { Text = "Speichern", DialogResult = DialogResult.OK, Bounds = new Rectangle(252, 575, 95, 30) };
        okButton.Click += OnSave;
        var cancelButton = new Button { Text = "Abbrechen", DialogResult = DialogResult.Cancel, Bounds = new Rectangle(353, 575, 95, 30) };
        Controls.AddRange([okButton, cancelButton]);
        AcceptButton = okButton;
        CancelButton = cancelButton;

        UpdateMutedControls();
    }

    /// <summary>
    /// Wählt im Dropdown das passende Gerät vor: bevorzugt das aktuell
    /// konfigurierte, sonst ein QuadCast, sonst wird der gespeicherte
    /// Wert als freier Text übernommen (Gerät evtl. nicht angeschlossen).
    /// </summary>
    private void PreselectDevice(string current)
    {
        int match = FindDevice(current);
        if (match < 0 && !string.IsNullOrWhiteSpace(current))
        {
            match = FindDevice("QuadCast");
        }

        if (match >= 0)
        {
            _micName.SelectedIndex = match;
        }
        else
        {
            _micName.Text = current;
        }
    }

    private int FindDevice(string needle)
    {
        if (string.IsNullOrWhiteSpace(needle))
        {
            return -1;
        }
        for (int i = 0; i < _micName.Items.Count; i++)
        {
            if (_micName.Items[i] is string name &&
                name.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }
        return -1;
    }

    private void UpdateMutedControls()
    {
        _mutedPreview.Enabled = _mutedPick.Enabled = !_mutedOff.Checked;
        _mutedPreview.BackColor = _mutedOff.Checked ? Color.Black : _mutedPreview.BackColor;
    }

    private void PickColor(Panel preview)
    {
        using var dialog = new ColorDialog { Color = preview.BackColor, FullOpen = true };
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            preview.BackColor = dialog.Color;
        }
    }

    private void RunLightTest()
    {
        _testButton.Enabled = false;
        Color muted = _mutedOff.Checked ? Color.Black : _mutedPreview.BackColor;
        Color unmuted = _unmutedPreview.BackColor;

        Task.Run(() =>
        {
            bool ok = _light.SetColor(muted);
            Thread.Sleep(2000);
            if (ok)
            {
                _light.SetColor(unmuted);
            }

            if (!IsDisposed)
            {
                BeginInvoke(() =>
                {
                    _testButton.Enabled = true;
                    if (!ok)
                    {
                        MessageBox.Show(this,
                            "Das QuadCast S wurde per HID nicht gefunden.\n" +
                            "Ist das Mikrofon angeschlossen? Läuft eventuell NGENUITY?",
                            "Lichttest fehlgeschlagen", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                });
            }
        });
    }

    private void OnSave(object? sender, EventArgs e)
    {
        string clientId = _clientId.Text.Trim();
        string clientSecret = _clientSecret.Text.Trim();

        CredentialsChanged = clientId != _config.ClientId || clientSecret != _config.ClientSecret;

        _config.ClientId = clientId;
        _config.ClientSecret = clientSecret;
        _config.MicrophoneNameMatch = string.IsNullOrWhiteSpace(_micName.Text) ? "QuadCast" : _micName.Text.Trim();
        _config.SyncHardwareMuteToDiscord = _syncHardware.Checked;
        _config.LightOnlyMode = _modeLight.Checked;
        _config.AutoCloseNgenuity = _autoCloseNgenuity.Checked;
        _config.UnmutedColor = ColorTranslator.ToHtml(_unmutedPreview.BackColor);
        _config.MutedColor = _mutedOff.Checked ? "#000000" : ColorTranslator.ToHtml(_mutedPreview.BackColor);
    }
}
