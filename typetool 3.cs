using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Windows.Forms;
using System.Drawing.Drawing2D;
using Timer = System.Windows.Forms.Timer;

namespace TypeTool;

// CONFIGURATION CLASS
public class AppConfig
{
    public bool EnterKeyEnabled { get; set; } = false;
    public bool ShowPreviewWindow { get; set; } = true;
    public int TypingDelayMs { get; set; } = 1; // Standard 1ms

    // Remote-Modus: echte Tastenanschläge (Scan-Code + Shift/AltGr) statt Unicode-Zeichen.
    // Nötig für Datto RMM Web Remote & Co., die nur physische Tasten weiterreichen.
    public bool RemoteMode { get; set; } = false;

    // Automatisch Remote-Modus, wenn das aktive Browserfenster eine dieser Adressen zeigt
    public bool AutoDetectRemote { get; set; } = true;
    public List<string> RemoteUrlPatterns { get; set; } = new() { "rmm.datto.com/web-remote" };

    public HotkeyDef TypingHotkey { get; set; } = new HotkeyDef(2, 66); // Strg+B
    public HotkeyDef EnterToggleHotkey { get; set; } = new HotkeyDef(3, 66); // Strg+Alt+B
    public HotkeyDef RemoteToggleHotkey { get; set; } = new HotkeyDef(3, 82); // Strg+Alt+R
}

public class HotkeyDef
{
    public int FsModifiers { get; set; }
    public int VkCode { get; set; }

    public HotkeyDef() { }
    public HotkeyDef(int mod, int vk) { FsModifiers = mod; VkCode = vk; }

    public string ToReadableString()
    {
        var keys = new List<string>();
        if ((FsModifiers & 2) != 0) keys.Add("Strg");
        if ((FsModifiers & 1) != 0) keys.Add("Alt");
        if ((FsModifiers & 4) != 0) keys.Add("Shift");
        keys.Add(((Keys)VkCode).ToString());
        return string.Join(" + ", keys);
    }
}

// MAIN PROGRAM
static class Program
{
    static Mutex? _mutex;

    [STAThread]
    static void Main(string[] args)
    {
        // TRICK: Icon generieren, wenn angefordert
        if (args.Length > 0 && args[0] == "--generate-icon")
        {
            try
            {
                using (var icon = IconGenerator.CreateDarkIcon())
                using (var stream = new FileStream("icon.ico", FileMode.Create))
                {
                    icon.Save(stream);
                }
                MessageBox.Show("Icon 'icon.ico' wurde erfolgreich erstellt!", "TypeTool Setup", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Fehler beim Erstellen des Icons: " + ex.Message);
            }
            return; // Programm beenden
        }

        const string appName = "TypeTool_Unique_Mutex_Name";
        bool createdNew;
        _mutex = new Mutex(true, appName, out createdNew);

        if (!createdNew)
        {
            MessageBox.Show("TypeTool läuft bereits!", "TypeTool", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new TypeToolApplication());
    }

    // Vor einem Neustart freigeben, sonst meldet die neue Instanz "läuft bereits".
    // Muss auf dem UI-Thread aufgerufen werden (dem Besitzer des Mutex).
    public static void ReleaseSingleInstanceLock()
    {
        if (_mutex == null) return;
        _mutex.ReleaseMutex();
        _mutex.Dispose();
        _mutex = null;
    }
}

// APPLICATION CONTEXT
public class TypeToolApplication : ApplicationContext
{
    private NotifyIcon _trayIcon;
    private ContextMenuStrip _contextMenu;
    public AppConfig Config = new();
    private const string ConfigFile = "config.json";

    private HotkeyWindow _hotkeyWindow;
    private NotificationForm _notificationForm; // NEU: Eigene Benachrichtigung

    private const int ID_TYPE = 1;
    private const int ID_TOGGLE_ENTER = 2;
    private const int ID_TOGGLE_REMOTE = 3;

    private volatile bool _isTyping;      // verhindert parallele Tipp-Vorgänge
    private SettingsForm? _settingsForm;  // nur ein Einstellungsfenster gleichzeitig

    public TypeToolApplication()
    {
        LoadConfig();
        InitializeTray();
        _hotkeyWindow = new HotkeyWindow(this);
        _notificationForm = new NotificationForm(); // NEU: Initialisieren
        _ = _notificationForm.Handle;               // Handle auf dem UI-Thread erzeugen
        RegisterHotKeys();
    }

    private void InitializeTray()
    {
        _contextMenu = new ContextMenuStrip { Renderer = new DarkMenuRenderer(), ForeColor = Theme.Text };
        UpdateMenu();

        Icon customIcon = IconGenerator.CreateDarkIcon();

        _trayIcon = new NotifyIcon
        {
            Icon = customIcon,
            ContextMenuStrip = _contextMenu,
            Visible = true,
            Text = "TypeTool"
        };
        _trayIcon.DoubleClick += (s, e) => OpenSettings();
        UpdateTrayTooltip();
    }

    private void UpdateTrayTooltip()
    {
        string hkType = Config.TypingHotkey.ToReadableString();
        _trayIcon.Text = $"TypeTool ({hkType})";
    }

    public void UpdateMenu()
    {
        _contextMenu.Items.Clear();

        // Solange das Einstellungsfenster offen ist, würden Änderungen hier beim Speichern überschrieben
        bool editable = _settingsForm == null;

        var itemPreview = new ToolStripMenuItem("Benachrichtigungen", null, (s, e) => TogglePreview()) { Checked = Config.ShowPreviewWindow, Enabled = editable };
        var itemEnter = new ToolStripMenuItem("Enter am Ende", null, (s, e) => ToggleEnter()) { Checked = Config.EnterKeyEnabled, Enabled = editable };
        var itemRemote = new ToolStripMenuItem($"Remote-Modus immer an ({Config.RemoteToggleHotkey.ToReadableString()})", null, (s, e) => ToggleRemote()) { Checked = Config.RemoteMode, Enabled = editable };

        var itemSettings = new ToolStripMenuItem("Einstellungen...", null, (s, e) => OpenSettings());
        var itemReload = new ToolStripMenuItem("Hotkeys neu laden", null, (s, e) => RegisterHotKeys()) { Enabled = editable };

        var itemRestart = new ToolStripMenuItem("Neustarten", null, (s, e) => RestartApp());
        var itemExit = new ToolStripMenuItem("Beenden", null, (s, e) => ExitApp());

        _contextMenu.Items.Add(itemPreview);
        _contextMenu.Items.Add(itemEnter);
        _contextMenu.Items.Add(itemRemote);
        _contextMenu.Items.Add(new ToolStripSeparator());
        _contextMenu.Items.Add(itemSettings);
        _contextMenu.Items.Add(new ToolStripSeparator());
        _contextMenu.Items.Add(itemReload);
        _contextMenu.Items.Add(itemRestart);
        _contextMenu.Items.Add(itemExit);
    }

    private void TogglePreview()
    {
        Config.ShowPreviewWindow = !Config.ShowPreviewWindow;
        SaveConfig();
        UpdateMenu();
    }

    private void ToggleEnter()
    {
        Config.EnterKeyEnabled = !Config.EnterKeyEnabled;
        SaveConfig();
        UpdateMenu();
        ShowNotification("Einstellung geändert", $"Enter am Ende: {(Config.EnterKeyEnabled ? "AN" : "AUS")}");
    }

    private void ToggleRemote()
    {
        Config.RemoteMode = !Config.RemoteMode;
        SaveConfig();
        UpdateMenu();
        ShowNotification("Einstellung geändert", $"Remote-Modus: {(Config.RemoteMode ? "AN" : "AUS")}");
    }

    private void OpenSettings()
    {
        if (_settingsForm != null)
        {
            _settingsForm.Activate();
            return;
        }

        // Hotkeys pausieren, damit man im Fenster auch die aktuelle Kombination drücken kann
        UnregisterHotKeys();

        bool saved = false;
        using (var form = new SettingsForm(Config))
        {
            _settingsForm = form;
            UpdateMenu();
            form.Icon = _trayIcon.Icon;

            if (form.ShowDialog() == DialogResult.OK)
            {
                form.ApplyTo(Config);
                SaveConfig();
                saved = true;
            }
            _settingsForm = null;
        }

        bool registered = RegisterHotKeys();
        UpdateMenu();
        UpdateTrayTooltip();
        if (saved && registered) ShowNotification("Gespeichert", "Einstellungen übernommen.");
    }

    private void UnregisterHotKeys()
    {
        NativeMethods.UnregisterHotKey(_hotkeyWindow.Handle, ID_TYPE);
        NativeMethods.UnregisterHotKey(_hotkeyWindow.Handle, ID_TOGGLE_ENTER);
        NativeMethods.UnregisterHotKey(_hotkeyWindow.Handle, ID_TOGGLE_REMOTE);
    }

    public bool RegisterHotKeys()
    {
        UnregisterHotKeys();

        var failed = new List<string>();
        Register(ID_TYPE, Config.TypingHotkey);
        Register(ID_TOGGLE_ENTER, Config.EnterToggleHotkey);
        Register(ID_TOGGLE_REMOTE, Config.RemoteToggleHotkey);

        if (failed.Count == 0) return true;

        ShowNotification("Hotkey nicht verfügbar",
            $"Nicht registrierbar (vermutlich belegt): {string.Join(", ", failed)}", 5000);
        return false;

        void Register(int id, HotkeyDef hotkey)
        {
            if (!NativeMethods.RegisterHotKey(_hotkeyWindow.Handle, id, (uint)hotkey.FsModifiers, (uint)hotkey.VkCode))
                failed.Add(hotkey.ToReadableString());
        }
    }

    public void HandleHotkey(int id)
    {
        switch (id)
        {
            case ID_TYPE:
                StartTypingProcess();
                break;
            case ID_TOGGLE_ENTER:
                ToggleEnter();
                break;
            case ID_TOGGLE_REMOTE:
                ToggleRemote();
                break;
        }
    }

    private void StartTypingProcess()
    {
        if (_isTyping) return;

        string text;
        try
        {
            text = Clipboard.ContainsText() ? Clipboard.GetText().TrimEnd() : "";
        }
        catch (ExternalException)
        {
            ShowNotification("Fehler", "Zwischenablage ist gerade nicht lesbar.");
            return;
        }

        if (text.Length == 0)
        {
            ShowNotification("Fehler", "Zwischenablage ist leer!");
            return;
        }

        _isTyping = true;
        new Thread(() =>
        {
            try
            {
                TypeText(text);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Tippen fehlgeschlagen: {ex}");
            }
            finally
            {
                _isTyping = false;
            }
        })
        { IsBackground = true }.Start();
    }

    // Läuft im Hintergrund-Thread
    private void TypeText(string text)
    {
        if (!WaitForModifierRelease())
        {
            ShowNotification("Abgebrochen", "Die Hotkey-Tasten wurden nicht losgelassen.");
            return;
        }

        bool isLong = text.Length >= 100;

        // Remote-Modus: dauerhaft eingeschaltet oder Datto Web Remote im aktiven Fenster erkannt
        bool remote = Config.RemoteMode ||
                      (Config.AutoDetectRemote && RemoteDetector.IsRemoteForeground(Config.RemoteUrlPatterns));
        string modeTag = remote ? " (Remote)" : "";

        if (isLong)
        {
            ShowProgress($"ACHTUNG: {text.Length} Zeichen{modeTag}", "Start in 1,5 s  ·  ESC bricht ab", 0);
            for (int i = 0; i < 30; i++)
            {
                if (EscapePressed()) { ShowNotification("Abgebrochen", "Es wurde nichts getippt."); return; }
                Thread.Sleep(50);
            }
        }
        else if (Config.ShowPreviewWindow)
        {
            string preview = text.Length > 60 ? text.Substring(0, 60) + "..." : text;
            ShowNotification($"Tippe {text.Length} Zeichen{modeTag}", preview);
        }

        // Kurz warten, damit das Zielfeld fokussiert ist
        Thread.Sleep(50);

        // Layout des Zielfensters (nicht von TypeTool) für den Remote-Modus
        IntPtr layout = remote ? NativeMethods.GetForegroundKeyboardLayout() : IntPtr.Zero;

        var sinceUpdate = Stopwatch.StartNew();

        for (int i = 0; i < text.Length; i++)
        {
            if (EscapePressed())
            {
                if (isLong) ShowNotification("Abgebrochen", $"Bei Zeichen {i} von {text.Length} gestoppt.");
                return;
            }

            char c = text[i];
            if (c == '\r') continue;

            // GEÄNDERT (Fix Zeilenumbrüche): "\n" als Unicode-Zeichen über SendInput
            // erzeugt in den meisten Textfeldern KEINEN echten Zeilenumbruch.
            // Deshalb hier stattdessen einen echten Enter-Tastendruck (VK_RETURN) simulieren.
            if (c == '\n')
            {
                NativeMethods.SendEnterKey();
            }
            else if (remote)
            {
                // Zeichen ohne eigene Taste im Layout (z.B. "é", Emojis) -> Unicode-Fallback
                if (!NativeMethods.SendCharAsKeystrokes(c, layout))
                    SendCharByKeyboardAPI(c);
            }
            else
            {
                SendCharByKeyboardAPI(c);
            }

            if (isLong && sinceUpdate.ElapsedMilliseconds >= 100)
            {
                ShowProgress($"Tippe... {i + 1} / {text.Length}", "ESC bricht ab", (i + 1f) / text.Length);
                sinceUpdate.Restart();
            }

            Thread.Sleep(Config.TypingDelayMs);
        }

        if (Config.EnterKeyEnabled)
        {
            Thread.Sleep(50);
            NativeMethods.SendEnterKey();
        }

        if (isLong) ShowNotification("Fertig", $"{text.Length} Zeichen getippt.");
    }

    private static bool EscapePressed() => IsKeyDown(NativeMethods.VK_ESCAPE);

    private static bool IsKeyDown(int vk) => (NativeMethods.GetAsyncKeyState(vk) & 0x8000) != 0;

    // Wartet auf ALLE Modifier, nicht nur Strg - sonst verfälschen Alt/Shift/Win den Text
    private static bool WaitForModifierRelease()
    {
        int timeout = 0;
        while (IsKeyDown(NativeMethods.VK_CONTROL) || IsKeyDown(NativeMethods.VK_MENU) ||
               IsKeyDown(NativeMethods.VK_SHIFT) || IsKeyDown(NativeMethods.VK_LWIN) ||
               IsKeyDown(NativeMethods.VK_RWIN))
        {
            Thread.Sleep(50);
            timeout += 50;
            if (timeout > 3000) return false;
        }
        Thread.Sleep(100);
        return true;
    }

    private void ShowNotification(string title, string msg, int durationMs = 2000)
        => OnUiThread(() => _notificationForm.ShowMessage(title, msg, durationMs));

    private void ShowProgress(string title, string msg, float progress)
        => OnUiThread(() => _notificationForm.ShowProgress(title, msg, progress));

    private void OnUiThread(Action action)
    {
        if (_notificationForm.IsDisposed) return;
        if (_notificationForm.InvokeRequired) _notificationForm.BeginInvoke(action);
        else action();
    }

    // GEÄNDERT (FIX ^/&-Problem):
    // Vorher wurde über VkKeyScan() der virtuelle Tastencode für das Zeichen im
    // AKTUELLEN Tastatur-Layout des Prozesses ermittelt und per keybd_event simuliert.
    // Das schlägt fehl, wenn:
    //  1) das Ziel-Fenster ein anderes Layout aktiv hat als TypeTool selbst, oder
    //  2) das Zeichen (wie "^" auf der deutschen Tastatur) eine "tote Taste" (Dead Key) ist,
    //     die eigentlich Taste+Leertaste braucht, um alleine zu erscheinen.
    // Beides führte dazu, dass z.B. "^" sich mit dem nächsten Zeichen zu "&" o.ä. verband.
    //
    // Fix: Zeichen werden jetzt direkt als UNICODE über SendInput() injiziert.
    // Das ist komplett unabhängig vom aktiven Tastatur-Layout und umgeht Dead-Keys,
    // da Windows das Zeichen nicht mehr aus einem physischen Tastendruck ableiten muss.
    private void SendCharByKeyboardAPI(char c)
    {
        NativeMethods.SendUnicodeChar(c);
    }

    private void RestartApp()
    {
        _trayIcon.Visible = false;
        Program.ReleaseSingleInstanceLock();
        Application.Restart();
        Environment.Exit(0);
    }

    private void ExitApp()
    {
        _trayIcon.Visible = false;
        Application.Exit();
    }

    private void LoadConfig()
    {
        try
        {
            if (File.Exists(ConfigFile))
            {
                string json = File.ReadAllText(ConfigFile);
                var loaded = JsonSerializer.Deserialize<AppConfig>(json);
                if (loaded != null) Config = loaded;
            }
        }
        catch { }
    }

    private void SaveConfig()
    {
        try
        {
            var options = new JsonSerializerOptions { WriteIndented = true };
            string json = JsonSerializer.Serialize(Config, options);
            File.WriteAllText(ConfigFile, json);
        }
        catch { }
    }
}

// ERKENNUNG DATTO WEB REMOTE
// Der Chrome-Fenstertitel enthält nur "HOST Benutzer", nicht "Datto". Deshalb wird per
// UI Automation die Adresszeile des aktiven Browserfensters gelesen (~25 ms).
static class RemoteDetector
{
    private static readonly string[] Browsers = { "chrome", "msedge", "brave", "opera", "vivaldi", "firefox" };

    public static bool IsRemoteForeground(IEnumerable<string> urlPatterns)
    {
        try
        {
            IntPtr hwnd = NativeMethods.GetForegroundWindowHandle();
            if (hwnd == IntPtr.Zero) return false;

            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            using var proc = Process.GetProcessById((int)pid);
            string browser = proc.ProcessName.ToLowerInvariant();
            if (!Browsers.Contains(browser)) return false;

            return ReadAddresses(hwnd, browser).Any(url => urlPatterns.Any(p =>
                !string.IsNullOrWhiteSpace(p) && url.Contains(p, StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Remote-Erkennung fehlgeschlagen: {ex.Message}");
            return false;
        }
    }

    internal static IEnumerable<string> ReadAddresses(IntPtr hwnd, string browser)
    {
        var root = System.Windows.Automation.AutomationElement.FromHandle(hwnd);

        if (browser == "firefox")
        {
            // Adresszeile = ComboBox mit fester ID, auch im Vollbild vorhanden.
            // Das erste Eingabefeld wäre hier ein Feld der Webseite.
            yield return ReadValue(root, System.Windows.Automation.AutomationElement.AutomationIdProperty, "urlbar-input");
            yield break;
        }

        // Chromium: Adresszeile = erstes Eingabefeld im Browser-Rahmen
        yield return ReadValue(root, System.Windows.Automation.AutomationElement.ControlTypeProperty,
            System.Windows.Automation.ControlType.Edit);

        // Im Vollbild fehlt die Adresszeile; dann liefert das Dokument selbst seine Adresse
        yield return ReadValue(root, System.Windows.Automation.AutomationElement.ControlTypeProperty,
            System.Windows.Automation.ControlType.Document);
    }

    private static string ReadValue(System.Windows.Automation.AutomationElement root,
        System.Windows.Automation.AutomationProperty property, object value)
    {
        var cond = new System.Windows.Automation.PropertyCondition(property, value);

        // Browser bauen den UI-Automation-Baum evtl. erst bei der ersten Abfrage auf
        var elapsed = Stopwatch.StartNew();
        for (int attempt = 0; attempt < 3 && elapsed.ElapsedMilliseconds < 500; attempt++)
        {
            if (attempt > 0) Thread.Sleep(100);
            var field = root.FindFirst(System.Windows.Automation.TreeScope.Descendants, cond);
            if (field?.GetCurrentPropertyValue(System.Windows.Automation.ValuePattern.ValueProperty) is string text && text.Length > 0)
                return text;
        }
        return "";
    }
}

// ICON GENERATOR
public static class IconGenerator
{
    public static Icon CreateDarkIcon()
    {
        using (Bitmap bmp = new Bitmap(64, 64))
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            // Hintergrund
            Rectangle rect = new Rectangle(2, 2, 60, 60);
            using (GraphicsPath path = new GraphicsPath())
            {
                int radius = 15;
                path.AddArc(rect.X, rect.Y, radius, radius, 180, 90);
                path.AddArc(rect.Right - radius, rect.Y, radius, radius, 270, 90);
                path.AddArc(rect.Right - radius, rect.Bottom - radius, radius, radius, 0, 90);
                path.AddArc(rect.X, rect.Bottom - radius, radius, radius, 90, 90);
                path.CloseFigure();

                using (LinearGradientBrush brush = new LinearGradientBrush(rect,
                    Color.FromArgb(50, 50, 50), Color.FromArgb(10, 10, 10), 45f))
                {
                    g.FillPath(brush, path);
                }
                using (Pen pen = new Pen(Color.FromArgb(80, 80, 80), 2))
                {
                    g.DrawPath(pen, path);
                }
            }

            // Akzent-Balken
            Rectangle barRect = new Rectangle(15, 50, 34, 4);
            using (Brush brush = new SolidBrush(Color.FromArgb(0, 190, 255)))
            {
                g.FillRectangle(brush, barRect);
            }

            // Text "TT"
            using (Font f = new Font("Segoe UI", 28, FontStyle.Bold, GraphicsUnit.Pixel))
            {
                StringFormat sf = new StringFormat();
                sf.Alignment = StringAlignment.Center;
                sf.LineAlignment = StringAlignment.Center;

                g.DrawString("TT", f, Brushes.Black, new Rectangle(3, 1, 60, 60), sf);
                g.DrawString("TT", f, Brushes.White, new Rectangle(0, -2, 60, 60), sf);
            }

            return Icon.FromHandle(bmp.GetHicon());
        }
    }
}

// FARBEN
static class Theme
{
    public static readonly Color Back = Color.FromArgb(28, 28, 30);
    public static readonly Color Surface = Color.FromArgb(44, 44, 48);
    public static readonly Color Hover = Color.FromArgb(58, 58, 64);
    public static readonly Color Border = Color.FromArgb(72, 72, 78);
    public static readonly Color Text = Color.FromArgb(240, 240, 242);
    public static readonly Color Muted = Color.FromArgb(150, 150, 158);
    public static readonly Color Accent = Color.FromArgb(0, 190, 255); // wie im Icon
    public static readonly Color Warning = Color.FromArgb(255, 170, 60);

    public static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        float d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

// DUNKLES TRAY-MENÜ
class DarkMenuRenderer : ToolStripProfessionalRenderer
{
    private class Colors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Theme.Surface;
        public override Color ImageMarginGradientBegin => Theme.Surface;
        public override Color ImageMarginGradientMiddle => Theme.Surface;
        public override Color ImageMarginGradientEnd => Theme.Surface;
        public override Color MenuBorder => Theme.Border;
        public override Color MenuItemBorder => Theme.Hover;
        public override Color MenuItemSelected => Theme.Hover;
        public override Color SeparatorDark => Theme.Border;
        public override Color SeparatorLight => Theme.Surface;
    }

    public DarkMenuRenderer() : base(new Colors()) { RoundedEdges = false; }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? Theme.Text : Theme.Muted;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var r = e.ImageRectangle;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(Theme.Accent, Math.Max(2f, r.Width / 8f));
        e.Graphics.DrawLines(pen, new[]
        {
            new PointF(r.Left + r.Width * 0.2f, r.Top + r.Height * 0.52f),
            new PointF(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.73f),
            new PointF(r.Left + r.Width * 0.82f, r.Top + r.Height * 0.28f)
        });
    }
}

// SCHALTER (die ganze Zeile ist anklickbar)
class ToggleSwitch : CheckBox
{
    public ToggleSwitch()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        AutoSize = false;
        Cursor = Cursors.Hand;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Back);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float s = DeviceDpi / 96f;

        TextRenderer.DrawText(g, Text, Font, ClientRectangle, Theme.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        var track = new RectangleF(Width - 42 * s, (Height - 20 * s) / 2, 40 * s, 20 * s);
        using (var path = Theme.RoundedRect(track, track.Height / 2))
        using (var brush = new SolidBrush(Checked ? Theme.Accent : Theme.Border))
        {
            g.FillPath(brush, path);
            if (Focused && ShowFocusCues)
            {
                using var pen = new Pen(Theme.Text, s);
                g.DrawPath(pen, path);
            }
        }

        float knob = 14 * s;
        float x = Checked ? track.Right - knob - 3 * s : track.Left + 3 * s;
        g.FillEllipse(Brushes.White, x, track.Top + 3 * s, knob, knob);
    }
}

// REGLER (Maus und Pfeiltasten)
class DarkSlider : Control
{
    private int _value;
    private int _maximum = 100;

    public event EventHandler? ValueChanged;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Maximum
    {
        get => _maximum;
        set { _maximum = Math.Max(1, value); Value = _value; Invalidate(); }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Value
    {
        get => _value;
        set
        {
            int clamped = Math.Clamp(value, 0, _maximum);
            if (clamped == _value) return;
            _value = clamped;
            Invalidate();
            ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public DarkSlider()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable, true);
        TabStop = true;
        Cursor = Cursors.Hand;
    }

    private float Knob => 16 * DeviceDpi / 96f;

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Back);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        float s = DeviceDpi / 96f;
        float x = (Width - Knob) * _value / _maximum;
        var track = new RectangleF(Knob / 2, Height / 2f - 2 * s, Width - Knob, 4 * s);

        using var back = new SolidBrush(Theme.Border);
        using var accent = new SolidBrush(Theme.Accent);
        g.FillRectangle(back, track);
        g.FillRectangle(accent, track.X, track.Y, x, track.Height);
        g.FillEllipse(Focused ? accent : Brushes.White, x, (Height - Knob) / 2, Knob, Knob);
    }

    private void SetFromMouse(int mouseX)
        => Value = (int)Math.Round((mouseX - Knob / 2) / (Width - Knob) * _maximum);

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        Focus();
        SetFromMouse(e.X);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (e.Button == MouseButtons.Left) SetFromMouse(e.X);
    }

    protected override bool IsInputKey(Keys keyData)
        => keyData is Keys.Left or Keys.Right or Keys.Home or Keys.End || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Left) Value--;
        else if (e.KeyCode == Keys.Right) Value++;
        else if (e.KeyCode == Keys.Home) Value = 0;
        else if (e.KeyCode == Keys.End) Value = _maximum;
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
}

// EINSTELLUNGSFENSTER
public class SettingsForm : Form
{
    private const string Hint = "Zum Ändern eines Hotkeys darauf klicken.";

    private readonly Button _btnType;
    private readonly Button _btnEnter;
    private readonly Label _lblStatus;
    private readonly DarkSlider _slider;
    private readonly ToggleSwitch _swEnter;
    private readonly ToggleSwitch _swNotify;
    private readonly ToggleSwitch _swRemote;
    private readonly ToggleSwitch _swAuto;
    private readonly Button _btnRemote;
    private HotkeyDef _tempRemote;

    private HotkeyDef _tempType;
    private HotkeyDef _tempEnter;
    private Button? _activeButton = null; // != null: wartet auf Tastenkombination

    public SettingsForm(AppConfig config)
    {
        _tempType = new HotkeyDef(config.TypingHotkey.FsModifiers, config.TypingHotkey.VkCode);
        _tempEnter = new HotkeyDef(config.EnterToggleHotkey.FsModifiers, config.EnterToggleHotkey.VkCode);
        _tempRemote = new HotkeyDef(config.RemoteToggleHotkey.FsModifiers, config.RemoteToggleHotkey.VkCode);

        SuspendLayout();
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;

        Text = "TypeTool Einstellungen";
        Font = new Font("Segoe UI", 9.5f);
        BackColor = Theme.Back;
        ForeColor = Theme.Text;
        ClientSize = new Size(420, 512);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        AddSection("HOTKEYS", 18);
        AddLabel("Text tippen", 48);
        _btnType = AddButton(_tempType.ToReadableString(), 210, 42, 186);
        _btnType.Click += (s, e) => StartListening(_btnType);

        AddLabel("\"Enter am Ende\" an/aus", 88);
        _btnEnter = AddButton(_tempEnter.ToReadableString(), 210, 82, 186);
        _btnEnter.Click += (s, e) => StartListening(_btnEnter);

        AddLabel("Remote-Modus an/aus", 128);
        _btnRemote = AddButton(_tempRemote.ToReadableString(), 210, 122, 186);
        _btnRemote.Click += (s, e) => StartListening(_btnRemote);

        AddSection("TIPPEN", 174);
        AddLabel("Pause pro Zeichen", 202);
        var lblSpeed = new Label { Left = 296, Top = 202, Width = 100, Height = 22, TextAlign = ContentAlignment.TopRight, ForeColor = Theme.Accent };
        _slider = new DarkSlider { Left = 20, Top = 228, Width = 380, Height = 24 };
        _slider.Maximum = Math.Max(100, config.TypingDelayMs);
        _slider.Value = config.TypingDelayMs;
        _slider.ValueChanged += (s, e) => lblSpeed.Text = $"{_slider.Value} ms";
        lblSpeed.Text = $"{_slider.Value} ms";

        _swEnter = new ToggleSwitch { Text = "Enter am Ende drücken", Left = 24, Top = 268, Width = 372, Height = 28, Checked = config.EnterKeyEnabled };
        _swNotify = new ToggleSwitch { Text = "Benachrichtigungen anzeigen", Left = 24, Top = 304, Width = 372, Height = 28, Checked = config.ShowPreviewWindow };

        _swRemote = new ToggleSwitch { Text = "Remote-Modus immer an", Left = 24, Top = 340, Width = 372, Height = 28, Checked = config.RemoteMode };
        _swAuto = new ToggleSwitch { Text = "Datto Web Remote automatisch erkennen", Left = 24, Top = 376, Width = 372, Height = 28, Checked = config.AutoDetectRemote };

        _lblStatus = new Label { Text = Hint, Left = 24, Top = 422, Width = 372, Height = 22, ForeColor = Theme.Muted };

        var btnCancel = AddButton("Abbrechen", 180, 460, 104);
        btnCancel.DialogResult = DialogResult.Cancel;
        var btnSave = AddButton("Speichern", 292, 460, 104);
        btnSave.DialogResult = DialogResult.OK;
        btnSave.BackColor = Theme.Accent;
        btnSave.ForeColor = Color.Black;
        btnSave.FlatAppearance.BorderColor = Theme.Accent;
        btnSave.FlatAppearance.MouseOverBackColor = Color.FromArgb(80, 210, 255);

        Controls.AddRange(new Control[] { lblSpeed, _slider, _swEnter, _swNotify, _swRemote, _swAuto, _lblStatus });

        // Tab-Reihenfolge von oben nach unten
        int tab = 0;
        foreach (var control in new Control[] { _btnType, _btnEnter, _btnRemote, _slider, _swEnter, _swNotify, _swRemote, _swAuto, btnCancel, btnSave })
            control.TabIndex = tab++;

        AcceptButton = btnSave;
        CancelButton = btnCancel;
        ResumeLayout(false);
        PerformLayout();
    }

    public void ApplyTo(AppConfig config)
    {
        config.TypingHotkey = _tempType;
        config.EnterToggleHotkey = _tempEnter;
        config.TypingDelayMs = _slider.Value;
        config.EnterKeyEnabled = _swEnter.Checked;
        config.ShowPreviewWindow = _swNotify.Checked;
        config.RemoteMode = _swRemote.Checked;
        config.AutoDetectRemote = _swAuto.Checked;
        config.RemoteToggleHotkey = _tempRemote;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int dark = 1; // dunkle Titelleiste
        NativeMethods.DwmSetWindowAttribute(Handle, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
    }

    private void AddSection(string text, int top)
        => Controls.Add(new Label { Text = text, Left = 24, Top = top, AutoSize = true, ForeColor = Theme.Muted, Font = new Font("Segoe UI", 8.5f, FontStyle.Bold) });

    private void AddLabel(string text, int top)
        => Controls.Add(new Label { Text = text, Left = 24, Top = top, AutoSize = true });

    private Button AddButton(string text, int left, int top, int width)
    {
        var button = new Button
        {
            Text = text,
            Left = left,
            Top = top,
            Width = width,
            Height = 32,
            FlatStyle = FlatStyle.Flat,
            BackColor = Theme.Surface,
            ForeColor = Theme.Text,
            Cursor = Cursors.Hand,
            UseVisualStyleBackColor = false
        };
        button.FlatAppearance.BorderColor = Theme.Border;
        button.FlatAppearance.MouseOverBackColor = Theme.Hover;
        Controls.Add(button);
        return button;
    }

    private void StartListening(Button btn)
    {
        StopListening();
        _activeButton = btn;
        btn.Text = "Drücken...";
        btn.FlatAppearance.BorderColor = Theme.Accent;
        SetStatus("Neue Tastenkombination drücken (ESC bricht ab).", Theme.Accent);
    }

    private void StopListening()
    {
        if (_activeButton == null) return;
        _activeButton.FlatAppearance.BorderColor = Theme.Border;
        _activeButton = null;
        _btnType.Text = _tempType.ToReadableString();
        _btnEnter.Text = _tempEnter.ToReadableString();
        _btnRemote.Text = _tempRemote.ToReadableString();
        SetStatus(Hint, Theme.Muted);
    }

    private void SetStatus(string text, Color color)
    {
        _lblStatus.Text = text;
        _lblStatus.ForeColor = color;
    }

    // ProcessCmdKey statt KeyDown: bekommt auch Enter, Leertaste, Pfeiltasten usw.
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (_activeButton == null) return base.ProcessCmdKey(ref msg, keyData);

        Keys key = keyData & Keys.KeyCode;
        if (key is Keys.ControlKey or Keys.ShiftKey or Keys.Menu or Keys.LWin or Keys.RWin) return true;

        if (keyData == Keys.Escape)
        {
            StopListening();
            return true;
        }

        int mods = 0;
        if ((keyData & Keys.Control) != 0) mods |= 2;
        if ((keyData & Keys.Alt) != 0) mods |= 1;
        if ((keyData & Keys.Shift) != 0) mods |= 4;

        var newDef = new HotkeyDef(mods, (int)key);
        var others = new List<HotkeyDef>();
        if (_activeButton != _btnType) others.Add(_tempType);
        if (_activeButton != _btnEnter) others.Add(_tempEnter);
        if (_activeButton != _btnRemote) others.Add(_tempRemote);

        if (others.Any(o => o.FsModifiers == newDef.FsModifiers && o.VkCode == newDef.VkCode))
        {
            SetStatus("Diese Kombination ist schon vergeben.", Theme.Warning);
            return true;
        }

        if (_activeButton == _btnType) _tempType = newDef;
        else if (_activeButton == _btnEnter) _tempEnter = newDef;
        else _tempRemote = newDef;

        StopListening();
        return true;
    }
}

// HOTKEY WINDOW 
public class HotkeyWindow : Form
{
    private TypeToolApplication _app;
    public HotkeyWindow(TypeToolApplication app)
    {
        _app = app;
        this.ShowInTaskbar = false;
        this.WindowState = FormWindowState.Minimized;
        this.FormBorderStyle = FormBorderStyle.None;
        this.CreateHandle();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312) _app.HandleHotkey(m.WParam.ToInt32());
        base.WndProc(ref m);
    }
}

// NEW: CUSTOM NOTIFICATION FORM (Fix for lag)
public class NotificationForm : Form
{
    private const double FadeStep = 0.12;

    private string _title = "";
    private string _message = "";
    private float _progress = -1; // < 0: kein Fortschrittsbalken
    private bool _fadingOut;

    private readonly Font _titleFont = new Font("Segoe UI", 9.5f, FontStyle.Bold);
    private readonly Font _textFont = new Font("Segoe UI", 9f);
    private readonly Timer _hideTimer = new Timer();
    private readonly Timer _fadeTimer = new Timer { Interval = 15 };

    public NotificationForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        // Kein "ShowInTaskbar = false": das kann beim Erzeugen des Fensters in eine Endlosschleife
        // laufen (Stapelüberlauf). TOOLWINDOW in CreateParams blendet die Taskleiste ebenso aus.
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Theme.Surface;
        DoubleBuffered = true;

        _hideTimer.Tick += (s, e) =>
        {
            _hideTimer.Stop();
            _fadingOut = true;
            _fadeTimer.Start();
        };
        _fadeTimer.Tick += (s, e) => Fade();
    }

    // Prevents the form from stealing focus
    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle &= ~0x00040000; // APPWINDOW entfernen (kein Taskleisten-Eintrag)
            cp.ExStyle |= 0x08000000 | 0x00000080 | 0x00000008; // NOACTIVATE, TOOLWINDOW, TOPMOST
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        // Auch ein Klick auf die Meldung darf dem Zielfenster den Fokus nicht nehmen
        if (m.Msg == 0x0021) { m.Result = 3; return; } // WM_MOUSEACTIVATE -> MA_NOACTIVATE
        base.WndProc(ref m);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int round = 2; // runde Ecken (ab Windows 11, sonst ohne Wirkung)
        NativeMethods.DwmSetWindowAttribute(Handle, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
    }

    public void ShowMessage(string title, string message, int durationMs = 2000)
    {
        Present(title, message, -1);
        _hideTimer.Interval = durationMs;
        _hideTimer.Start();
    }

    // Bleibt stehen, bis eine normale Meldung folgt
    public void ShowProgress(string title, string message, float progress)
        => Present(title, message, Math.Clamp(progress, 0, 1));

    private void Present(string title, string message, float progress)
    {
        _title = title;
        _message = message;
        _progress = progress;
        _hideTimer.Stop();
        _fadingOut = false;

        float s = DeviceDpi / 96f;
        Size = new Size((int)(340 * s), (int)(88 * s));
        Rectangle area = Screen.PrimaryScreen!.WorkingArea;
        Location = new Point(area.Right - Width - (int)(12 * s), area.Bottom - Height - (int)(12 * s));

        if (!Visible)
        {
            Opacity = 0;
            Show();
        }
        if (Opacity < 1) _fadeTimer.Start();
        Invalidate();
    }

    private void Fade()
    {
        if (_fadingOut)
        {
            Opacity = Math.Max(0, Opacity - FadeStep);
            if (Opacity > 0) return;
            Hide();
        }
        else
        {
            Opacity = Math.Min(1, Opacity + FadeStep);
            if (Opacity < 1) return;
        }
        _fadeTimer.Stop();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        float s = DeviceDpi / 96f;
        int S(int v) => (int)(v * s);

        using var accent = new SolidBrush(Theme.Accent);
        g.FillRectangle(accent, 0, 0, S(4), Height);

        // NoPrefix: "&" aus der Zwischenablage soll sichtbar bleiben
        TextRenderer.DrawText(g, _title, _titleFont, new Rectangle(S(16), S(10), Width - S(28), S(22)), Theme.Accent,
            TextFormatFlags.Left | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        TextRenderer.DrawText(g, _message, _textFont, new Rectangle(S(16), S(36), Width - S(28), S(36)), Theme.Text,
            TextFormatFlags.Left | TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak |
            TextFormatFlags.TextBoxControl | TextFormatFlags.EndEllipsis);

        if (_progress >= 0)
        {
            var track = new Rectangle(S(16), Height - S(12), Width - S(32), S(4));
            using var back = new SolidBrush(Theme.Border);
            g.FillRectangle(back, track);
            g.FillRectangle(accent, track.X, track.Y, (int)(track.Width * _progress), track.Height);
        }
    }
}

// NATIVE METHODS
static class NativeMethods
{
    public const int MOD_ALT = 0x0001;
    public const int MOD_CONTROL = 0x0002;
    public const int VK_CONTROL = 0x11;
    public const int VK_ESCAPE = 0x1B;
    public const int VK_SHIFT = 0x10;
    public const int VK_MENU = 0x12; // Alt
    public const int VK_LWIN = 0x5B;
    public const int VK_RWIN = 0x5C;

    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private const int INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_UNICODE = 0x0004;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    // NEU (Fix "tippt nicht mehr"): MOUSEINPUT und HARDWAREINPUT müssen mit in der
    // Union stehen, auch wenn wir sie nicht benutzen. Ohne sie ist die Union (und damit
    // die gesamte INPUT-Struktur) kleiner als die von Windows erwartete Größe.
    // SendInput vergleicht das übergebene cbSize exakt mit sizeof(INPUT) des Systems
    // und lehnt den kompletten Aufruf sonst KOMMENTARLOS ab (Rückgabewert 0) -
    // genau das war die Ursache dafür, dass gar nichts mehr getippt wurde.
    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    // NEU (Fix ^/&-Problem): Sendet ein beliebiges Unicode-Zeichen unabhängig
    // vom aktiven Tastatur-Layout und ohne Dead-Key-Probleme (z.B. "^", "´", "`").
    public static void SendUnicodeChar(char c)
    {
        // Wichtig: cbSize MUSS die Größe einer EINZELNEN INPUT-Struktur sein
        int cbSize = Marshal.SizeOf(typeof(INPUT));

        var down = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = 0,
                    wScan = c,
                    dwFlags = KEYEVENTF_UNICODE,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };

        var up = down;
        up.U.ki.dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP;

        var inputs = new[] { down, up };

        // Retry-Logik: Bei Fehlschlag kurz warten und erneut versuchen
        uint sent = SendInput((uint)inputs.Length, inputs, cbSize);

        if (sent == 0)
        {
            int err = Marshal.GetLastWin32Error();
            Debug.WriteLine($"SendInput fehlgeschlagen für Zeichen '{c}', Win32-Error: {err}");

            // Fallback: kurz warten und erneut versuchen
            Thread.Sleep(5);
            sent = SendInput((uint)inputs.Length, inputs, cbSize);

            if (sent == 0)
            {
                int err2 = Marshal.GetLastWin32Error();
                Debug.WriteLine($"SendInput Fallback fehlgeschlagen für Zeichen '{c}', Win32-Error: {err2}");
            }
        }
    }

    // ===== REMOTE-MODUS =====
    // Browser-basierte Fernwartung (Datto RMM Web Remote) liest nur physische Tasten
    // (event.code = Scan-Code) plus Modifier. Unicode-Eingaben (VK_PACKET) haben keine
    // Taste und kein Shift -> Großbuchstaben werden klein, Sonderzeichen falsch.
    // Hier wird jedes Zeichen deshalb als echter Tastendruck nachgebildet:
    // Shift / AltGr (Strg+Alt) drücken, Taste mit Scan-Code drücken, alles loslassen.
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint MAPVK_VK_TO_VSC = 0;
    private const ushort VK_SHIFT_L = 0xA0;
    private const ushort VK_CONTROL_L = 0xA2;
    private const ushort VK_MENU_R = 0xA5; // Alt rechts = AltGr
    private const ushort VK_SPACE = 0x20;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern short VkKeyScanEx(char ch, IntPtr dwhkl);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyEx(uint uCode, uint uMapType, IntPtr dwhkl);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    public static IntPtr GetForegroundWindowHandle() => GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr processId);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint idThread);

    public static IntPtr GetForegroundKeyboardLayout()
    {
        uint thread = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero);
        return GetKeyboardLayout(thread);
    }

    private static INPUT KeyInput(ushort vk, IntPtr layout, bool up)
    {
        ushort scan = (ushort)MapVirtualKeyEx(vk, MAPVK_VK_TO_VSC, layout);
        uint flags = up ? KEYEVENTF_KEYUP : 0;
        if (vk == VK_MENU_R) flags |= KEYEVENTF_EXTENDEDKEY; // AltGr ist eine erweiterte Taste
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } }
        };
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ToUnicodeEx(uint wVirtKey, uint wScanCode, byte[] lpKeyState,
        [Out] char[] pwszBuff, int cchBuff, uint wFlags, IntPtr dwhkl);

    // Prüft die Taste MIT Modifiern: "^" ist tot, "°" (Shift + dieselbe Taste) dagegen nicht
    private static bool IsDeadKey(ushort vk, bool shift, bool altGr, IntPtr layout)
    {
        var state = new byte[256];
        if (shift) state[VK_SHIFT] = 0x80;
        if (altGr) { state[VK_CONTROL] = 0x80; state[VK_MENU] = 0x80; }
        uint scan = MapVirtualKeyEx(vk, MAPVK_VK_TO_VSC, layout);
        // Flag 4: Tastaturzustand von Windows nicht verändern (ab Windows 10 1607)
        return ToUnicodeEx(vk, scan, state, new char[8], 8, 4, layout) < 0;
    }

    // false = Zeichen liegt auf keiner Taste des Layouts (Aufrufer nimmt dann Unicode)
    public static bool SendCharAsKeystrokes(char c, IntPtr layout)
    {
        short res = VkKeyScanEx(c, layout);
        if (res == -1) return false;

        ushort vk = (ushort)(res & 0xFF);
        int mods = (res >> 8) & 0xFF;
        bool shift = (mods & 1) != 0;
        bool altGr = (mods & 6) == 6; // Strg+Alt
        if ((mods & 6) != 0 && !altGr) return false; // reine Strg-/Alt-Kombination: kein Textzeichen

        // Tote Taste (z.B. "^", "´", "`" auf deutscher Tastatur): danach Leertaste,
        // damit das Zeichen alleine erscheint und sich nicht mit dem nächsten verbindet
        bool deadKey = IsDeadKey(vk, shift, altGr, layout);

        var inputs = new List<INPUT>();
        if (shift) inputs.Add(KeyInput(VK_SHIFT_L, layout, false));
        if (altGr) { inputs.Add(KeyInput(VK_CONTROL_L, layout, false)); inputs.Add(KeyInput(VK_MENU_R, layout, false)); }
        SendBatch(inputs);

        // Kurze Pausen, damit die Fernwartung den Modifier-Zustand sicher mitbekommt
        if (inputs.Count > 0) Thread.Sleep(2);
        SendBatch(new List<INPUT> { KeyInput(vk, layout, false), KeyInput(vk, layout, true) });
        if (inputs.Count > 0) Thread.Sleep(2);

        var release = new List<INPUT>();
        if (altGr) { release.Add(KeyInput(VK_MENU_R, layout, true)); release.Add(KeyInput(VK_CONTROL_L, layout, true)); }
        if (shift) release.Add(KeyInput(VK_SHIFT_L, layout, true));
        if (deadKey)
        {
            release.Add(KeyInput(VK_SPACE, layout, false));
            release.Add(KeyInput(VK_SPACE, layout, true));
        }
        SendBatch(release);
        return true;
    }

    private static void SendBatch(List<INPUT> inputs)
    {
        if (inputs.Count == 0) return;
        var arr = inputs.ToArray();
        int cbSize = Marshal.SizeOf(typeof(INPUT));
        if (SendInput((uint)arr.Length, arr, cbSize) == 0)
        {
            Thread.Sleep(5);
            if (SendInput((uint)arr.Length, arr, cbSize) == 0)
                Debug.WriteLine($"SendInput (Remote) fehlgeschlagen, Win32-Error: {Marshal.GetLastWin32Error()}");
        }
    }

    // NEU (Fix Zeilenumbrüche): Simuliert einen echten Enter-Tastendruck (VK_RETURN),
    // damit Zeilenumbrüche im getippten Text tatsächlich als solche ankommen.
    private const ushort VK_RETURN = 0x0D;

    public static void SendEnterKey()
    {
        // Wichtig: cbSize MUSS die Größe einer EINZELNEN INPUT-Struktur sein
        int cbSize = Marshal.SizeOf(typeof(INPUT));

        var down = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = VK_RETURN,
                    wScan = 0x1C, // Scan-Code für Enter (für Remote-Tools, die nur Scan-Codes lesen)
                    dwFlags = 0,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };

        var up = down;
        up.U.ki.dwFlags = KEYEVENTF_KEYUP;

        var inputs = new[] { down, up };

        // Retry-Logik: Bei Fehlschlag kurz warten und erneut versuchen
        uint sent = SendInput((uint)inputs.Length, inputs, cbSize);

        if (sent == 0)
        {
            int err = Marshal.GetLastWin32Error();
            Debug.WriteLine($"SendInput (Enter) fehlgeschlagen, Win32-Error: {err}");

            // Fallback: kurz warten und erneut versuchen
            Thread.Sleep(5);
            sent = SendInput((uint)inputs.Length, inputs, cbSize);

            if (sent == 0)
            {
                int err2 = Marshal.GetLastWin32Error();
                Debug.WriteLine($"SendInput (Enter) Fallback fehlgeschlagen, Win32-Error: {err2}");
            }
        }
    }

    [DllImport("user32.dll")]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vKey);
}