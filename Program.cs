using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ViBlockPC;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        bool startInBackground = args.Any(a => a.Equals("--background", StringComparison.OrdinalIgnoreCase));
        Application.Run(new ViBlockForm(startInBackground));
    }
}

public class SafeMediaItem
{
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public string Kind { get; set; } = "Vídeo"; // "Vídeo" ou "Canal"
}

public class MonitorEvent
{
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string Category { get; set; } = ""; // "FecharApp", "YouTube", "PinIncorreto"
    public string Description { get; set; } = "";
}

public class ViBlockConfig
{
    public bool IsDarkMode { get; set; } = true;
    public bool IsProtectionActive { get; set; } = true;
    public int SelectedAgeGroup { get; set; } = 0; // 0: 4-6, 1: 7-9, 2: 10-12
    public bool UsePassword { get; set; } = false; // false = PIN numerico, true = Senha
    public string SecretCode { get; set; } = "1234";
    public bool CloseTabOnBlock { get; set; } = true;
    public bool UseHostsBlock { get; set; } = false;
    public bool StartWithWindows { get; set; } = false;
    public int DefaultUnlockMinutes { get; set; } = 30; // 0 = sem limite

    public int FailedCloseAttempts { get; set; } = 0;
    public int BlockedYouTubeAttempts { get; set; } = 0;
    public int WrongPinAttempts { get; set; } = 0;

    public List<SafeMediaItem> SafeItems { get; set; } = new();
    public List<MonitorEvent> Events { get; set; } = new();
}

public class CardPanel : Panel
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BorderColor { get; set; } = Color.Gray;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int BorderThickness { get; set; } = 2;

    public CardPanel()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(BorderColor, BorderThickness);
        int offset = BorderThickness / 2;
        e.Graphics.DrawRectangle(
            pen,
            offset,
            offset,
            Width - BorderThickness - 1,
            Height - BorderThickness - 1
        );
    }
}

public class ViBlockForm : Form
{
    // --- Win32 API para comunicacao direta com o navegador ---
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    private const int SW_MINIMIZE = 6;
    private const byte VK_CONTROL = 0x11;
    private const byte VK_W = 0x57;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    private const string StartupRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupAppName = "ViBlockPC";

    private static readonly HashSet<string> BrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "opera", "opera_gx", "firefox", "brave", "vivaldi"
    };

    private static readonly string HostsFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System),
        @"drivers\etc\hosts"
    );

    private const string HostsStartMarker = "# >>> ViBlock-PC-Start";
    private const string HostsEndMarker = "# <<< ViBlock-PC-End";

    private readonly string configPath = Path.Combine(AppContext.BaseDirectory, "viblock_config.json");
    private readonly bool startHiddenInTray;
    private ViBlockConfig config = new();

    private bool isYouTubeUnlocked = false;
    private DateTime? unlockExpiresAt = null;
    private bool isLockDialogOpen = false;
    private bool allowRealExit = false;
    private int isScanning = 0;
    private string lastDetectedInfo = "Aguardando navegador...";

    private readonly System.Windows.Forms.Timer monitorTimer = new();
    private NotifyIcon trayIcon = null!;

    // --- Controles de interface ---
    private FlowLayoutPanel mainFlow = null!;
    private Panel bottomBar = null!;
    private Label lblBottomStatus = null!;
    private readonly List<Button> bottomAgeButtons = new();
    private Button btnBottomSettings = null!;

    private readonly List<Control> fullWidthItems = new();
    private readonly List<CardPanel> allCards = new();
    private readonly List<Label> primaryLabels = new();
    private readonly List<Label> secondaryLabels = new();
    private readonly List<CardPanel> ageCards = new();

    private CardPanel cardStatus = null!;
    private Label lblStatusTitle = null!;
    private Label lblStatusSubtitle = null!;
    private Button btnToggleProtection = null!;
    private Button btnReblockYouTube = null!;

    private CardPanel cardMonitor = null!;
    private Label lblMonitorTitle = null!;
    private Label lblMonitorSummary = null!;
    private Button btnOpenMonitor = null!;

    private Button btnChangeSecret = null!;
    private Button btnSafeSpace = null!;
    private Button btnSetTimer = null!;
    private Button btnHideToTray = null!;
    private Button btnSettingsTop = null!;

    private CardPanel cardTheme = null!;
    private Label lblThemeTitle = null!;
    private Label lblThemeDesc = null!;
    private Button btnToggleTheme = null!;

    public ViBlockForm(bool startInBackground = false)
    {
        startHiddenInTray = startInBackground;
        LoadConfig();
        BuildTrayIcon();
        BuildUI();
        ApplyThemeAndState();
        SyncStartupRegistration(config.StartWithWindows, showError: false);
        SyncHostsBlocking();
        StartBrowserMonitor();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (startHiddenInTray)
        {
            HideToTray(showBalloon: false);
        }
    }

    private void LoadConfig()
    {
        try
        {
            if (File.Exists(configPath))
            {
                string json = File.ReadAllText(configPath);
                config = JsonSerializer.Deserialize<ViBlockConfig>(json) ?? new ViBlockConfig();
                if (string.IsNullOrWhiteSpace(config.SecretCode))
                {
                    config.SecretCode = "1234";
                }
                config.SafeItems ??= new List<SafeMediaItem>();
                config.Events ??= new List<MonitorEvent>();
            }
        }
        catch
        {
            config = new ViBlockConfig();
        }
    }

    private void SaveConfig()
    {
        try
        {
            string json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(configPath, json);
        }
        catch
        {
            // Ignora falha de escrita se a pasta estiver protegida
        }
    }

    private void RecordEvent(string category, string description)
    {
        if (category == "FecharApp") config.FailedCloseAttempts++;
        else if (category == "YouTube") config.BlockedYouTubeAttempts++;
        else if (category == "PinIncorreto") config.WrongPinAttempts++;

        config.Events.Insert(0, new MonitorEvent
        {
            Timestamp = DateTime.Now,
            Category = category,
            Description = description
        });

        if (config.Events.Count > 100)
        {
            config.Events.RemoveRange(100, config.Events.Count - 100);
        }

        SaveConfig();
        if (IsHandleCreated && !IsDisposed)
        {
            BeginInvoke(new Action(ApplyThemeAndState));
        }
    }

    // =========================================================================
    // 1. BANDEJA DO WINDOWS (SEGUNDO PLANO) + INICIAR COM O WINDOWS
    // =========================================================================
    private void BuildTrayIcon()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("🛡️ Abrir ViBlock PC", null, (_, _) => RestoreFromTray());
        menu.Items.Add("🤖 Abrir Espaço Seguro", null, (_, _) =>
        {
            RestoreFromTray();
            ShowSafeSpaceDialog();
        });
        menu.Items.Add("📊 Ver Monitor dos Pais", null, (_, _) =>
        {
            RestoreFromTray();
            ShowMonitorDialog();
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("🔒 Sair do ViBlock (PIN/Senha)", null, (_, _) => AttemptProtectedExit());

        trayIcon = new NotifyIcon
        {
            Icon = SystemIcons.Shield,
            Text = "ViBlock PC — Proteção Parental Ativa",
            ContextMenuStrip = menu,
            Visible = true
        };
        trayIcon.DoubleClick += (_, _) => RestoreFromTray();
    }

    private void HideToTray(bool showBalloon = true)
    {
        ShowInTaskbar = false;
        Hide();
        if (showBalloon)
        {
            trayIcon.ShowBalloonTip(
                2500,
                "ViBlock PC em segundo plano",
                "A proteção continua ativa. Clique duas vezes no ícone do escudo perto do relógio para abrir.",
                ToolTipIcon.Info
            );
        }
    }

    private void RestoreFromTray()
    {
        ShowInTaskbar = true;
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private bool SyncStartupRegistration(bool enable, bool showError = true)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(StartupRegistryPath, writable: true);
            if (key == null) return false;

            if (enable)
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath)) return false;

                // Se estiver rodando via "dotnet run", avisa que o ideal e publicar o .exe
                key.SetValue(StartupAppName, $"\"{exePath}\" --background");
            }
            else
            {
                if (key.GetValue(StartupAppName) != null)
                {
                    key.DeleteValue(StartupAppName, false);
                }
            }
            return true;
        }
        catch
        {
            if (showError)
            {
                MessageBox.Show(
                    "Não foi possível alterar a inicialização automática no Registro do Windows.",
                    "Iniciar com o Windows",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning
                );
            }
            return false;
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Se o Windows estiver desligando, permite fechar sem travar o PC
        if (e.CloseReason == CloseReason.WindowsShutDown || allowRealExit)
        {
            CleanupAndExit();
            base.OnFormClosing(e);
            return;
        }

        if (config.IsProtectionActive)
        {
            e.Cancel = true;
            HandleCloseAttemptWhileProtected();
            return;
        }

        CleanupAndExit();
        base.OnFormClosing(e);
    }

    private void HandleCloseAttemptWhileProtected()
    {
        using var choiceDialog = new Form
        {
            Text = "ViBlock PC — Proteção Ativa",
            ClientSize = new Size(410, 195),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = FormStartPosition.CenterParent,
            TopMost = true
        };

        Color bg = config.IsDarkMode ? ColorTranslator.FromHtml("#1E1E1E") : Color.White;
        Color fg = config.IsDarkMode ? Color.White : ColorTranslator.FromHtml("#0D1B2A");
        Color accent = config.IsDarkMode ? ColorTranslator.FromHtml("#00E676") : ColorTranslator.FromHtml("#1976D2");
        Color btnText = config.IsDarkMode ? ColorTranslator.FromHtml("#121212") : Color.White;

        choiceDialog.BackColor = bg;
        choiceDialog.ForeColor = fg;

        var lbl = new Label
        {
            Text = "O ViBlock PC está protegendo o navegador.\nVocê deseja esconder em segundo plano (perto do relógio) ou fechar o programa usando PIN/Senha?",
            Location = new Point(18, 16),
            Size = new Size(374, 62),
            Font = new Font("Segoe UI", 9.5F),
            ForeColor = fg
        };

        int choice = 0; // 0 = cancelar, 1 = segundo plano, 2 = fechar com PIN

        var btnBg = new Button
        {
            Text = "🔽 Segundo Plano",
            Location = new Point(18, 96),
            Size = new Size(178, 40),
            FlatStyle = FlatStyle.Flat,
            BackColor = accent,
            ForeColor = btnText,
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        btnBg.FlatAppearance.BorderSize = 0;
        btnBg.Click += (_, _) =>
        {
            choice = 1;
            choiceDialog.Close();
        };

        var btnExit = new Button
        {
            Text = "🔒 Fechar (PIN/Senha)",
            Location = new Point(208, 96),
            Size = new Size(184, 40),
            FlatStyle = FlatStyle.Flat,
            BackColor = ColorTranslator.FromHtml("#FF5252"),
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        btnExit.FlatAppearance.BorderSize = 0;
        btnExit.Click += (_, _) =>
        {
            choice = 2;
            choiceDialog.Close();
        };

        var lblHint = new Label
        {
            Text = "Tentativas de fechar sem o PIN/Senha ficam registradas no Monitor dos Pais.",
            Location = new Point(18, 150),
            Size = new Size(374, 24),
            Font = new Font("Segoe UI", 8.2F),
            ForeColor = config.IsDarkMode ? ColorTranslator.FromHtml("#B8B8B8") : ColorTranslator.FromHtml("#4A607A")
        };

        choiceDialog.Controls.AddRange(new Control[] { lbl, btnBg, btnExit, lblHint });
        choiceDialog.ShowDialog(this);

        if (choice == 1)
        {
            HideToTray(showBalloon: true);
        }
        else if (choice == 2)
        {
            AttemptProtectedExit();
        }
    }

    private void AttemptProtectedExit()
    {
        if (!config.IsProtectionActive)
        {
            allowRealExit = true;
            Close();
            return;
        }

        bool ok = PromptVerifySecret(
            "Fechar ViBlock PC",
            "Digite o PIN ou senha do responsável para encerrar o ViBlock PC:",
            alwaysOnTop: true,
            isCloseAttempt: true
        );

        if (ok)
        {
            allowRealExit = true;
            Close();
        }
        else
        {
            RecordEvent("FecharApp", "Tentativa de fechar o ViBlock PC sem PIN/Senha.");
            ShowChildExplanationDialog(
                "🛡️ O ViBlock continua ligado!",
                "Oi! O ViBlock PC não pode ser fechado sem a permissão dos seus pais.\n\n" +
                "Ele fica ligado para cuidar de você e deixar o uso da internet mais seguro e divertido. " +
                "Se quiser mudar alguma coisa ou assistir a um vídeo especial, chame um adulto! 😊"
            );
        }
    }

    private void CleanupAndExit()
    {
        monitorTimer.Stop();
        config.UseHostsBlock = false;
        SyncHostsBlocking();
        if (trayIcon != null)
        {
            trayIcon.Visible = false;
            trayIcon.Dispose();
        }
    }

    // =========================================================================
    // 2. INTERFACE PRINCIPAL + BARRA INFERIOR FIXA
    // =========================================================================
    private void BuildUI()
    {
        Text = "ViBlock PC — Controle Parental";
        ClientSize = new Size(540, 820);
        MinimumSize = new Size(500, 660);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 10F, FontStyle.Regular);
        Icon = SystemIcons.Shield;

        mainFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            Padding = new Padding(20, 16, 20, 16)
        };
        Controls.Add(mainFlow);

        // Barra inferior fixa para escolher a idade da protecao e abrir Configuracoes
        bottomBar = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 88,
            Padding = new Padding(14, 8, 14, 10)
        };
        bottomBar.Paint += (s, e) =>
        {
            Color line = config.IsDarkMode
                ? ColorTranslator.FromHtml("#333333")
                : ColorTranslator.FromHtml("#D6E4F0");
            using var pen = new Pen(line, 1);
            e.Graphics.DrawLine(pen, 0, 0, bottomBar.Width, 0);
        };

        var bottomLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2
        };
        bottomLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 22F));
        bottomLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        lblBottomStatus = new Label
        {
            Text = "Conexão direta com navegador ativa",
            Font = new Font("Segoe UI", 8.5F, FontStyle.Bold),
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        };
        secondaryLabels.Add(lblBottomStatus);

        var bottomButtonsGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 4,
            RowCount = 1,
            Margin = new Padding(0, 4, 0, 0)
        };
        for (int i = 0; i < 4; i++)
        {
            bottomButtonsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25F));
        }

        string[] ageLabels = { "🔒 4–6 anos", "🤖 7–9 anos", "🛡️ 10–12 anos" };
        for (int i = 0; i < 3; i++)
        {
            int idx = i;
            var btn = new Button
            {
                Text = ageLabels[i],
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 6, 0),
                Font = new Font("Segoe UI", 8.8F, FontStyle.Bold),
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = 1;
            btn.Click += (_, _) => SetAgeGroup(idx);
            bottomAgeButtons.Add(btn);
            bottomButtonsGrid.Controls.Add(btn, i, 0);
        }

        btnBottomSettings = new Button
        {
            Text = "⚙️ Config",
            Dock = DockStyle.Fill,
            Margin = new Padding(0),
            Font = new Font("Segoe UI", 8.8F, FontStyle.Bold),
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        btnBottomSettings.FlatAppearance.BorderSize = 1;
        btnBottomSettings.Click += (_, _) => ShowSettingsDialog();
        bottomButtonsGrid.Controls.Add(btnBottomSettings, 3, 0);

        bottomLayout.Controls.Add(lblBottomStatus, 0, 0);
        bottomLayout.Controls.Add(bottomButtonsGrid, 0, 1);
        bottomBar.Controls.Add(bottomLayout);
        Controls.Add(bottomBar);

        // 1. CABECALHO
        var headerPanel = new Panel { Height = 46, Margin = new Padding(0, 0, 0, 10) };
        var lblLogo = new Label
        {
            Text = "🛡️ ViBlock PC",
            Font = new Font("Segoe UI", 18F, FontStyle.Bold),
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        };
        primaryLabels.Add(lblLogo);

        btnSettingsTop = new Button
        {
            Text = "⚙️",
            Font = new Font("Segoe UI", 14F, FontStyle.Regular),
            Width = 46,
            Dock = DockStyle.Right,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        btnSettingsTop.FlatAppearance.BorderSize = 0;
        btnSettingsTop.Click += (_, _) => ShowSettingsDialog();

        headerPanel.Controls.Add(lblLogo);
        headerPanel.Controls.Add(btnSettingsTop);
        AddFullWidth(headerPanel);

        // 2. CARTAO DE STATUS
        cardStatus = new CardPanel
        {
            Height = 104,
            Padding = new Padding(16, 12, 16, 12),
            Margin = new Padding(0, 0, 0, 10)
        };
        allCards.Add(cardStatus);

        btnToggleProtection = new Button
        {
            Width = 112,
            Dock = DockStyle.Right,
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        btnToggleProtection.FlatAppearance.BorderSize = 0;
        btnToggleProtection.Click += (_, _) => ToggleProtectionWithAuth();

        var statusTextLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(0, 0, 12, 0)
        };
        statusTextLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34F));
        statusTextLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        lblStatusTitle = new Label
        {
            Font = new Font("Segoe UI", 13.5F, FontStyle.Bold),
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        };
        lblStatusSubtitle = new Label
        {
            Font = new Font("Segoe UI", 9F, FontStyle.Regular),
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.TopLeft
        };
        secondaryLabels.Add(lblStatusSubtitle);

        statusTextLayout.Controls.Add(lblStatusTitle, 0, 0);
        statusTextLayout.Controls.Add(lblStatusSubtitle, 0, 1);

        cardStatus.Controls.Add(statusTextLayout);
        cardStatus.Controls.Add(btnToggleProtection);
        AddFullWidth(cardStatus);

        // Botao para travar novamente quando o YouTube estiver liberado por tempo
        btnReblockYouTube = new Button
        {
            Text = "🔒 Encerrar tempo e bloquear YouTube agora",
            Height = 40,
            Margin = new Padding(0, 0, 0, 12),
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand,
            Visible = false
        };
        btnReblockYouTube.FlatAppearance.BorderSize = 0;
        btnReblockYouTube.Click += (_, _) =>
        {
            isYouTubeUnlocked = false;
            unlockExpiresAt = null;
            SyncHostsBlocking();
            ApplyThemeAndState();
        };
        AddFullWidth(btnReblockYouTube);

        // 3. CARTAO DO MONITOR DOS PAIS (DIRETO NA TELA INICIAL)
        cardMonitor = new CardPanel
        {
            Height = 84,
            Padding = new Padding(16, 10, 16, 10),
            Margin = new Padding(0, 0, 0, 14)
        };
        allCards.Add(cardMonitor);

        btnOpenMonitor = new Button
        {
            Text = "Ver Histórico",
            Width = 118,
            Dock = DockStyle.Right,
            Font = new Font("Segoe UI", 9F, FontStyle.Bold),
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        btnOpenMonitor.FlatAppearance.BorderSize = 1;
        btnOpenMonitor.Click += (_, _) => ShowMonitorDialog();

        var monitorTextLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(0, 0, 10, 0)
        };
        monitorTextLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26F));
        monitorTextLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        lblMonitorTitle = new Label
        {
            Text = "📊 Monitor dos Pais",
            Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        };
        primaryLabels.Add(lblMonitorTitle);

        lblMonitorSummary = new Label
        {
            Font = new Font("Segoe UI", 8.8F, FontStyle.Regular),
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.TopLeft
        };
        secondaryLabels.Add(lblMonitorSummary);

        monitorTextLayout.Controls.Add(lblMonitorTitle, 0, 0);
        monitorTextLayout.Controls.Add(lblMonitorSummary, 0, 1);

        cardMonitor.Controls.Add(monitorTextLayout);
        cardMonitor.Controls.Add(btnOpenMonitor);
        AddFullWidth(cardMonitor);

        // 4. FAIXA ETARIA
        AddSectionTitle("Faixa Etária da Criança");

        AddAgeCard(0, "🔒", "4 a 6 anos — Bloqueio Total", "Bloqueia o YouTube inteiro no navegador (só libera com PIN/senha ou tempo).");
        AddAgeCard(1, "🤖", "7 a 9 anos — Espaço Seguro", "Libera apenas os canais e vídeos aprovados pelos pais no Espaço Seguro.");
        AddAgeCard(2, "🛡️", "10 a 12 anos — Trava Anti-Shorts", "Libera vídeos longos no navegador, mas fecha automaticamente a aba Shorts.");

        // 5. ACESSO RAPIDO (2 LINHAS DE 2 BOTOES)
        AddSectionTitle("Acesso Rápido", topMargin: 6);

        var quickPanel1 = new TableLayoutPanel
        {
            Height = 44,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 8)
        };
        quickPanel1.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
        quickPanel1.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));

        btnSafeSpace = new Button
        {
            Text = "🤖 Espaço Seguro",
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 6, 0),
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        btnSafeSpace.FlatAppearance.BorderSize = 0;
        btnSafeSpace.Click += (_, _) => ShowSafeSpaceDialog();

        btnSetTimer = new Button
        {
            Text = "⏱️ Definir Tempo",
            Dock = DockStyle.Fill,
            Margin = new Padding(6, 0, 0, 0),
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        btnSetTimer.FlatAppearance.BorderSize = 2;
        btnSetTimer.Click += (_, _) => ShowUnlockTimerDialog(requireAuth: true);

        quickPanel1.Controls.Add(btnSafeSpace, 0, 0);
        quickPanel1.Controls.Add(btnSetTimer, 1, 0);
        AddFullWidth(quickPanel1);

        var quickPanel2 = new TableLayoutPanel
        {
            Height = 44,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 14)
        };
        quickPanel2.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
        quickPanel2.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));

        btnChangeSecret = new Button
        {
            Text = "🔑 PIN / Senha",
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 6, 0),
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        btnChangeSecret.FlatAppearance.BorderSize = 1;
        btnChangeSecret.Click += (_, _) => ShowChangeSecretDialog();

        btnHideToTray = new Button
        {
            Text = "🔽 Segundo Plano",
            Dock = DockStyle.Fill,
            Margin = new Padding(6, 0, 0, 0),
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        btnHideToTray.FlatAppearance.BorderSize = 1;
        btnHideToTray.Click += (_, _) => HideToTray(showBalloon: true);

        quickPanel2.Controls.Add(btnChangeSecret, 0, 0);
        quickPanel2.Controls.Add(btnHideToTray, 1, 0);
        AddFullWidth(quickPanel2);

        // 6. TEMA DO APP
        AddSectionTitle("Tema do ViBlock");

        cardTheme = new CardPanel
        {
            Height = 80,
            Padding = new Padding(16, 12, 16, 12),
            Margin = new Padding(0, 0, 0, 8)
        };
        allCards.Add(cardTheme);

        btnToggleTheme = new Button
        {
            Width = 115,
            Dock = DockStyle.Right,
            Font = new Font("Segoe UI", 9F, FontStyle.Bold),
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        btnToggleTheme.FlatAppearance.BorderSize = 0;
        btnToggleTheme.Click += (_, _) =>
        {
            config.IsDarkMode = !config.IsDarkMode;
            SaveConfig();
            ApplyThemeAndState();
        };

        var themeTextLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(0, 0, 10, 0)
        };
        themeTextLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 55F));
        themeTextLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 45F));

        lblThemeTitle = new Label
        {
            Font = new Font("Segoe UI", 11F, FontStyle.Bold),
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.BottomLeft
        };
        primaryLabels.Add(lblThemeTitle);

        lblThemeDesc = new Label
        {
            Font = new Font("Segoe UI", 8.8F, FontStyle.Regular),
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.TopLeft
        };
        secondaryLabels.Add(lblThemeDesc);

        themeTextLayout.Controls.Add(lblThemeTitle, 0, 0);
        themeTextLayout.Controls.Add(lblThemeDesc, 0, 1);

        cardTheme.Controls.Add(themeTextLayout);
        cardTheme.Controls.Add(btnToggleTheme);
        AddFullWidth(cardTheme);

        mainFlow.ClientSizeChanged += (_, _) => UpdateFullWidths();
        UpdateFullWidths();
    }

    private void AddSectionTitle(string title, int topMargin = 0)
    {
        var lbl = new Label
        {
            Text = title,
            Font = new Font("Segoe UI", 11.2F, FontStyle.Bold),
            Height = 26,
            Margin = new Padding(0, topMargin, 0, 8),
            TextAlign = ContentAlignment.MiddleLeft
        };
        primaryLabels.Add(lbl);
        AddFullWidth(lbl);
    }

    private void AddAgeCard(int index, string emoji, string title, string description)
    {
        var card = new CardPanel
        {
            Height = 92,
            Padding = new Padding(14, 10, 14, 10),
            Margin = new Padding(0, 0, 0, 10),
            Cursor = Cursors.Hand
        };
        allCards.Add(card);
        ageCards.Add(card);

        var lblEmoji = new Label
        {
            Text = emoji,
            Font = new Font("Segoe UI Emoji", 18F, FontStyle.Regular),
            Width = 48,
            Dock = DockStyle.Left,
            TextAlign = ContentAlignment.MiddleCenter
        };
        primaryLabels.Add(lblEmoji);

        var textLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2
        };
        textLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26F));
        textLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        var lblTitle = new Label
        {
            Text = title,
            Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        };
        primaryLabels.Add(lblTitle);

        var lblDesc = new Label
        {
            Text = description,
            Font = new Font("Segoe UI", 8.8F, FontStyle.Regular),
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.TopLeft
        };
        secondaryLabels.Add(lblDesc);

        textLayout.Controls.Add(lblTitle, 0, 0);
        textLayout.Controls.Add(lblDesc, 0, 1);

        card.Controls.Add(textLayout);
        card.Controls.Add(lblEmoji);

        WireClick(card, () => SetAgeGroup(index));
        AddFullWidth(card);
    }

    private void WireClick(Control control, Action onClick)
    {
        control.Click += (_, _) => onClick();
        control.Cursor = Cursors.Hand;
        foreach (Control child in control.Controls)
        {
            WireClick(child, onClick);
        }
    }

    private void AddFullWidth(Control control)
    {
        fullWidthItems.Add(control);
        mainFlow.Controls.Add(control);
    }

    private void UpdateFullWidths()
    {
        int targetWidth = Math.Max(380, mainFlow.ClientSize.Width - mainFlow.Padding.Horizontal - 6);
        foreach (var item in fullWidthItems)
        {
            item.Width = targetWidth;
        }
    }

    private void SetAgeGroup(int index)
    {
        config.SelectedAgeGroup = index;
        SaveConfig();
        SyncHostsBlocking();
        ApplyThemeAndState();
    }

    private void ToggleProtectionWithAuth()
    {
        if (config.IsProtectionActive)
        {
            if (PromptVerifySecret("Pausar Proteção do ViBlock", "Digite seu PIN ou senha para pausar o bloqueio:"))
            {
                config.IsProtectionActive = false;
                isYouTubeUnlocked = false;
                unlockExpiresAt = null;
                SaveConfig();
                SyncHostsBlocking();
                ApplyThemeAndState();
            }
        }
        else
        {
            config.IsProtectionActive = true;
            isYouTubeUnlocked = false;
            unlockExpiresAt = null;
            SaveConfig();
            SyncHostsBlocking();
            ApplyThemeAndState();
        }
    }

    private string FormatRemainingTime()
    {
        if (unlockExpiresAt == null) return "sem limite";
        TimeSpan rem = unlockExpiresAt.Value - DateTime.Now;
        if (rem.TotalSeconds <= 0) return "00:00";
        if (rem.TotalHours >= 1)
        {
            return $"{(int)rem.TotalHours}h {rem.Minutes:D2}m {rem.Seconds:D2}s";
        }
        return $"{rem.Minutes:D2}m {rem.Seconds:D2}s";
    }

    private void ApplyThemeAndState()
    {
        Color bgMain, bgCard, textPrimary, textSecondary, accentActive, accentInactive, borderDefault, buttonText;

        if (config.IsDarkMode)
        {
            bgMain = ColorTranslator.FromHtml("#121212");
            bgCard = ColorTranslator.FromHtml("#1E1E1E");
            textPrimary = ColorTranslator.FromHtml("#FFFFFF");
            textSecondary = ColorTranslator.FromHtml("#B8B8B8");
            accentActive = ColorTranslator.FromHtml("#00E676");
            accentInactive = ColorTranslator.FromHtml("#FF5252");
            borderDefault = ColorTranslator.FromHtml("#333333");
            buttonText = ColorTranslator.FromHtml("#121212");
        }
        else
        {
            bgMain = ColorTranslator.FromHtml("#FFFFFF");
            bgCard = ColorTranslator.FromHtml("#F2F7FF");
            textPrimary = ColorTranslator.FromHtml("#0D1B2A");
            textSecondary = ColorTranslator.FromHtml("#4A607A");
            accentActive = ColorTranslator.FromHtml("#1976D2");
            accentInactive = ColorTranslator.FromHtml("#64B5F6");
            borderDefault = ColorTranslator.FromHtml("#D6E4F0");
            buttonText = ColorTranslator.FromHtml("#FFFFFF");
        }

        BackColor = bgMain;
        mainFlow.BackColor = bgMain;
        bottomBar.BackColor = bgCard;
        btnSettingsTop.BackColor = bgMain;
        btnSettingsTop.ForeColor = textPrimary;

        foreach (var card in allCards)
        {
            card.BackColor = bgCard;
            card.BorderColor = borderDefault;
            card.BorderThickness = 1;
        }

        foreach (var lbl in primaryLabels) lbl.ForeColor = textPrimary;
        foreach (var lbl in secondaryLabels) lbl.ForeColor = textSecondary;

        string authLabel = config.UsePassword ? "Senha" : "PIN";

        if (!config.IsProtectionActive)
        {
            lblStatusTitle.Text = "Proteção Pausada";
            lblStatusTitle.ForeColor = accentInactive;
            lblStatusSubtitle.Text = "O bloqueio direto está temporariamente desligado.";
            cardStatus.BorderColor = accentInactive;
            cardStatus.BorderThickness = 2;
            btnToggleProtection.Text = "Ativar";
            btnToggleProtection.BackColor = accentInactive;
            btnToggleProtection.ForeColor = Color.White;
            btnReblockYouTube.Visible = false;
        }
        else if (isYouTubeUnlocked)
        {
            string remText = unlockExpiresAt.HasValue
                ? $"Tempo restante: {FormatRemainingTime()}"
                : "Liberado até travar manualmente.";
            lblStatusTitle.Text = "⏱️ YouTube Liberado";
            lblStatusTitle.ForeColor = ColorTranslator.FromHtml("#FFB300");
            lblStatusSubtitle.Text = $"{remText} • Desbloqueado com {authLabel}.";
            cardStatus.BorderColor = ColorTranslator.FromHtml("#FFB300");
            cardStatus.BorderThickness = 2;
            btnToggleProtection.Text = "Pausar";
            btnToggleProtection.BackColor = accentActive;
            btnToggleProtection.ForeColor = buttonText;
            btnReblockYouTube.Visible = true;
            btnReblockYouTube.BackColor = accentInactive;
            btnReblockYouTube.ForeColor = Color.White;
        }
        else
        {
            lblStatusTitle.Text = "Proteção Ativa";
            lblStatusTitle.ForeColor = accentActive;
            lblStatusSubtitle.Text = $"Conectado direto ao navegador. {lastDetectedInfo}";
            cardStatus.BorderColor = accentActive;
            cardStatus.BorderThickness = 2;
            btnToggleProtection.Text = "Pausar";
            btnToggleProtection.BackColor = accentActive;
            btnToggleProtection.ForeColor = buttonText;
            btnReblockYouTube.Visible = false;
        }

        // Monitor dos Pais
        lblMonitorSummary.Text =
            $"Tentativas de fechar: {config.FailedCloseAttempts}  •  YouTube bloqueado: {config.BlockedYouTubeAttempts}  •  PIN errado: {config.WrongPinAttempts}";
        btnOpenMonitor.BackColor = bgMain;
        btnOpenMonitor.ForeColor = accentActive;
        btnOpenMonitor.FlatAppearance.BorderColor = accentActive;

        // Cartoes de idade + Barra inferior
        for (int i = 0; i < ageCards.Count; i++)
        {
            bool selected = i == config.SelectedAgeGroup;
            ageCards[i].BorderColor = selected ? accentActive : borderDefault;
            ageCards[i].BorderThickness = selected ? 3 : 1;
            ageCards[i].Invalidate();

            bottomAgeButtons[i].BackColor = selected ? accentActive : bgMain;
            bottomAgeButtons[i].ForeColor = selected ? buttonText : textPrimary;
            bottomAgeButtons[i].FlatAppearance.BorderColor = selected ? accentActive : borderDefault;
        }

        btnBottomSettings.BackColor = bgMain;
        btnBottomSettings.ForeColor = textPrimary;
        btnBottomSettings.FlatAppearance.BorderColor = borderDefault;

        string ageName = config.SelectedAgeGroup switch
        {
            0 => "4–6 anos (Total)",
            1 => $"7–9 anos ({config.SafeItems.Count} liberados)",
            _ => "10–12 anos (Anti-Shorts)"
        };
        string timerBadge = (isYouTubeUnlocked && unlockExpiresAt.HasValue)
            ? $" • ⏱️ {FormatRemainingTime()}"
            : "";
        lblBottomStatus.Text = $"🛡️ Idade: {ageName} • Trava: {authLabel}{timerBadge}";

        // Acesso Rapido
        btnSafeSpace.BackColor = accentActive;
        btnSafeSpace.ForeColor = buttonText;

        btnSetTimer.BackColor = bgMain;
        btnSetTimer.ForeColor = accentActive;
        btnSetTimer.FlatAppearance.BorderColor = accentActive;

        btnChangeSecret.Text = config.UsePassword ? "🔑 Alterar Senha" : "🔑 Alterar PIN";
        btnChangeSecret.BackColor = bgCard;
        btnChangeSecret.ForeColor = textPrimary;
        btnChangeSecret.FlatAppearance.BorderColor = borderDefault;

        btnHideToTray.BackColor = bgCard;
        btnHideToTray.ForeColor = textPrimary;
        btnHideToTray.FlatAppearance.BorderColor = borderDefault;

        // Tema
        lblThemeTitle.Text = config.IsDarkMode ? "Modo Escuro" : "Modo Claro";
        lblThemeDesc.Text = config.IsDarkMode ? "Cores: Verde e Vermelho" : "Cores: Branco e Azul";
        btnToggleTheme.Text = config.IsDarkMode ? "Usar Claro" : "Usar Escuro";
        btnToggleTheme.BackColor = config.IsDarkMode ? accentActive : accentInactive;
        btnToggleTheme.ForeColor = buttonText;

        cardStatus.Invalidate();
        cardMonitor.Invalidate();
        cardTheme.Invalidate();
        bottomBar.Invalidate();
    }

    // =========================================================================
    // 3. MONITORAMENTO DIRETO DO NAVEGADOR + TIMER DE LIBERACAO
    // =========================================================================
    private void StartBrowserMonitor()
    {
        monitorTimer.Interval = 900;
        monitorTimer.Tick += async (_, _) => await TickMonitorAsync();
        monitorTimer.Start();
    }

    private async Task TickMonitorAsync()
    {
        // Atualiza contagem regressiva se o YouTube estiver liberado por tempo
        if (isYouTubeUnlocked && unlockExpiresAt.HasValue)
        {
            if (DateTime.Now >= unlockExpiresAt.Value)
            {
                isYouTubeUnlocked = false;
                unlockExpiresAt = null;
                SyncHostsBlocking();
                ApplyThemeAndState();

                ShowChildExplanationDialog(
                    "⏱️ O tempo de YouTube acabou!",
                    "O tempo definido pelos seus pais para assistir ao YouTube terminou.\n\n" +
                    "O ViBlock voltou a proteger o navegador automaticamente. Hora de fazer uma pausa ou pedir mais tempo a um adulto! 😊"
                );
            }
            else if (Visible)
            {
                // Atualiza texto do cronometro na tela
                lblStatusSubtitle.Text = $"Tempo restante: {FormatRemainingTime()} • Desbloqueado com {(config.UsePassword ? "Senha" : "PIN")}.";
                string ageName = config.SelectedAgeGroup switch
                {
                    0 => "4–6 anos (Total)",
                    1 => $"7–9 anos ({config.SafeItems.Count} liberados)",
                    _ => "10–12 anos (Anti-Shorts)"
                };
                lblBottomStatus.Text = $"🛡️ Idade: {ageName} • Trava: {(config.UsePassword ? "Senha" : "PIN")} • ⏱️ {FormatRemainingTime()}";
            }
        }

        if (!config.IsProtectionActive || isYouTubeUnlocked || isLockDialogOpen)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref isScanning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            IntPtr hWnd = GetForegroundWindow();
            if (hWnd == IntPtr.Zero || hWnd == Handle)
            {
                return;
            }

            GetWindowThreadProcessId(hWnd, out uint pid);
            string procName;
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                procName = proc.ProcessName;
            }
            catch
            {
                return;
            }

            if (!BrowserProcesses.Contains(procName))
            {
                return;
            }

            var sb = new StringBuilder(512);
            GetWindowText(hWnd, sb, sb.Capacity);
            string title = sb.ToString();

            string url = await Task.Run(() => ReadBrowserAddressBarUrl(hWnd));

            if (ShouldBlock(title, url))
            {
                lastDetectedInfo = $"Último bloqueio: {procName}";
                RecordEvent("YouTube", $"Bloqueado no {procName} ({(string.IsNullOrWhiteSpace(url) ? title : url)})");
                TriggerDirectBrowserBlock(hWnd, procName);
            }
        }
        finally
        {
            Interlocked.Exchange(ref isScanning, 0);
        }
    }

    private static string ReadBrowserAddressBarUrl(IntPtr hWnd)
    {
        try
        {
            var root = AutomationElement.FromHandle(hWnd);
            if (root == null) return "";

            var editCondition = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);
            var edits = root.FindAll(TreeScope.Descendants, editCondition);

            foreach (AutomationElement edit in edits)
            {
                try
                {
                    if (edit.TryGetCurrentPattern(ValuePattern.Pattern, out object patternObj))
                    {
                        string val = ((ValuePattern)patternObj).Current.Value ?? "";
                        if (string.IsNullOrWhiteSpace(val)) continue;

                        if (val.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                            val.Contains("youtu.be", StringComparison.OrdinalIgnoreCase) ||
                            val.Contains("/shorts", StringComparison.OrdinalIgnoreCase))
                        {
                            return val;
                        }
                    }
                }
                catch { }
            }
        }
        catch { }

        return "";
    }

    private bool ShouldBlock(string title, string url)
    {
        bool isYouTube =
            url.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
            url.Contains("youtu.be", StringComparison.OrdinalIgnoreCase) ||
            title.Contains("YouTube", StringComparison.OrdinalIgnoreCase);

        if (!isYouTube) return false;

        if (config.SelectedAgeGroup == 2)
        {
            // 10 a 12 anos: libera videos normais, bloqueia Shorts
            return url.Contains("/shorts", StringComparison.OrdinalIgnoreCase) ||
                   title.Contains("Shorts", StringComparison.OrdinalIgnoreCase);
        }

        if (config.SelectedAgeGroup == 1)
        {
            // 7 a 9 anos: bloqueia Shorts sempre, mas libera videos/canais aprovados no Espaco Seguro
            if (url.Contains("/shorts", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("Shorts", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (IsUrlAllowedInSafeSpace(url, title))
            {
                return false;
            }

            return true;
        }

        // 4 a 6 anos: bloqueia YouTube inteiro
        return true;
    }

    private bool IsUrlAllowedInSafeSpace(string currentUrl, string currentTitle)
    {
        if (config.SafeItems.Count == 0) return false;

        string currentVideoId = ExtractYouTubeVideoId(currentUrl);
        string currentChannelKey = ExtractYouTubeChannelKey(currentUrl);

        foreach (var item in config.SafeItems)
        {
            if (string.IsNullOrWhiteSpace(item.Url)) continue;

            // Compara por ID do video
            string allowedVideoId = ExtractYouTubeVideoId(item.Url);
            if (!string.IsNullOrEmpty(allowedVideoId) &&
                string.Equals(allowedVideoId, currentVideoId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Compara por canal (@handle, /channel/..., /c/..., /user/...)
            string allowedChannelKey = ExtractYouTubeChannelKey(item.Url);
            if (!string.IsNullOrEmpty(allowedChannelKey) &&
                !string.IsNullOrEmpty(currentChannelKey) &&
                currentChannelKey.StartsWith(allowedChannelKey, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Compara se o titulo da aba contem o nome do canal/video aprovado (fallback caso URL nao seja lida)
            if (string.IsNullOrWhiteSpace(currentUrl) &&
                !string.IsNullOrWhiteSpace(item.Title) &&
                currentTitle.Contains(item.Title, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string ExtractYouTubeVideoId(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        var match = Regex.Match(url, @"(?:v=|youtu\.be/|embed/)([a-zA-Z0-9_-]{11})", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value : "";
    }

    private static string ExtractYouTubeChannelKey(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        var match = Regex.Match(url, @"youtube\.com/(@[^/?#]+|channel/[^/?#]+|c/[^/?#]+|user/[^/?#]+)", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.TrimEnd('/') : "";
    }

    private void TriggerDirectBrowserBlock(IntPtr hWnd, string procName)
    {
        if (isLockDialogOpen) return;
        isLockDialogOpen = true;

        try
        {
            if (config.CloseTabOnBlock)
            {
                SetForegroundWindow(hWnd);
                Thread.Sleep(60);
                SendCtrlW();
            }
            else
            {
                ShowWindow(hWnd, SW_MINIMIZE);
            }

            string kidTitle = config.SelectedAgeGroup switch
            {
                0 => "🔒 YouTube Bloqueado (4 a 6 anos)",
                1 => "🤖 Esse vídeo não está no Espaço Seguro",
                _ => "🛡️ Shorts Bloqueado (10 a 12 anos)"
            };

            string kidDesc = config.SelectedAgeGroup switch
            {
                0 => $"O ViBlock fechou o YouTube no {procName} para proteger você.\n\nPeça para um adulto digitar o PIN ou senha e escolher o tempo de uso!",
                1 => "Para esta idade, só os canais e vídeos escolhidos pelos seus pais estão liberados.\n\nClique em 'Abrir Espaço Seguro' para ver o que você pode assistir, ou chame um adulto para liberar com PIN/Senha!",
                _ => $"Os Shorts ficam pausados para esta idade para ajudar você a aproveitar melhor o seu tempo.\n\nVocê pode assistir a vídeos normais ou pedir a um adulto para liberar com PIN/Senha!"
            };

            ShowBlockedActionDialog(kidTitle, kidDesc);
            ApplyThemeAndState();
        }
        finally
        {
            isLockDialogOpen = false;
        }
    }

    private static void SendCtrlW()
    {
        keybd_event(VK_CONTROL, 0, 0, UIntPtr.Zero);
        keybd_event(VK_W, 0, 0, UIntPtr.Zero);
        keybd_event(VK_W, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        keybd_event(VK_CONTROL, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    // =========================================================================
    // 4. JANELA AMIGAVEL DE BLOQUEIO + EXPLICACAO PARA A CRIANCA
    // =========================================================================
    private void ShowBlockedActionDialog(string title, string kidMessage)
    {
        using var dialog = new Form
        {
            Text = title,
            ClientSize = new Size(440, 260),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = FormStartPosition.CenterScreen,
            TopMost = true
        };

        Color bg = config.IsDarkMode ? ColorTranslator.FromHtml("#1E1E1E") : Color.White;
        Color fg = config.IsDarkMode ? Color.White : ColorTranslator.FromHtml("#0D1B2A");
        Color accent = config.IsDarkMode ? ColorTranslator.FromHtml("#00E676") : ColorTranslator.FromHtml("#1976D2");
        Color btnText = config.IsDarkMode ? ColorTranslator.FromHtml("#121212") : Color.White;

        dialog.BackColor = bg;
        dialog.ForeColor = fg;

        var lbl = new Label
        {
            Text = kidMessage,
            Location = new Point(20, 18),
            Size = new Size(400, 118),
            Font = new Font("Segoe UI", 10F),
            ForeColor = fg
        };

        int action = 0; // 0 = entendi, 1 = espaco seguro, 2 = liberar com PIN + tempo

        var btnUnlock = new Button
        {
            Text = "🔑 Liberar com PIN/Senha",
            Location = new Point(20, 150),
            Size = new Size(195, 42),
            FlatStyle = FlatStyle.Flat,
            BackColor = accent,
            ForeColor = btnText,
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        btnUnlock.FlatAppearance.BorderSize = 0;
        btnUnlock.Click += (_, _) =>
        {
            action = 2;
            dialog.Close();
        };

        var btnSafe = new Button
        {
            Text = "🤖 Abrir Espaço Seguro",
            Location = new Point(225, 150),
            Size = new Size(195, 42),
            FlatStyle = FlatStyle.Flat,
            BackColor = bg,
            ForeColor = accent,
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        btnSafe.FlatAppearance.BorderSize = 2;
        btnSafe.FlatAppearance.BorderColor = accent;
        btnSafe.Click += (_, _) =>
        {
            action = 1;
            dialog.Close();
        };

        var btnOk = new Button
        {
            Text = "Entendi 😊",
            Location = new Point(20, 204),
            Size = new Size(400, 36),
            FlatStyle = FlatStyle.Flat,
            BackColor = config.IsDarkMode ? ColorTranslator.FromHtml("#2C2C2C") : ColorTranslator.FromHtml("#E6EEF8"),
            ForeColor = fg,
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        btnOk.FlatAppearance.BorderSize = 0;
        btnOk.Click += (_, _) =>
        {
            action = 0;
            dialog.Close();
        };

        dialog.Controls.AddRange(new Control[] { lbl, btnUnlock, btnSafe, btnOk });
        dialog.Shown += (_, _) => dialog.Activate();
        dialog.ShowDialog();

        if (action == 1)
        {
            ShowSafeSpaceDialog();
        }
        else if (action == 2)
        {
            ShowUnlockTimerDialog(requireAuth: true);
        }
    }

    private void ShowChildExplanationDialog(string title, string message)
    {
        using var dialog = new Form
        {
            Text = title,
            ClientSize = new Size(420, 220),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = FormStartPosition.CenterScreen,
            TopMost = true
        };

        Color bg = config.IsDarkMode ? ColorTranslator.FromHtml("#1E1E1E") : Color.White;
        Color fg = config.IsDarkMode ? Color.White : ColorTranslator.FromHtml("#0D1B2A");
        Color accent = config.IsDarkMode ? ColorTranslator.FromHtml("#00E676") : ColorTranslator.FromHtml("#1976D2");
        Color btnText = config.IsDarkMode ? ColorTranslator.FromHtml("#121212") : Color.White;

        dialog.BackColor = bg;
        dialog.ForeColor = fg;

        var lbl = new Label
        {
            Text = message,
            Location = new Point(20, 18),
            Size = new Size(380, 130),
            Font = new Font("Segoe UI", 10F),
            ForeColor = fg
        };

        var btnOk = new Button
        {
            Text = "Entendi 😊",
            Location = new Point(140, 160),
            Size = new Size(140, 38),
            FlatStyle = FlatStyle.Flat,
            BackColor = accent,
            ForeColor = btnText,
            Font = new Font("Segoe UI", 9.8F, FontStyle.Bold),
            Cursor = Cursors.Hand,
            DialogResult = DialogResult.OK
        };
        btnOk.FlatAppearance.BorderSize = 0;

        dialog.Controls.AddRange(new Control[] { lbl, btnOk });
        dialog.AcceptButton = btnOk;
        dialog.Shown += (_, _) => dialog.Activate();
        dialog.ShowDialog();
    }

    // =========================================================================
    // 5. ESPACO SEGURO (CANAIS E VIDEOS LIBERADOS PELOS PAIS)
    // =========================================================================
    private void ShowSafeSpaceDialog()
    {
        using var dialog = new Form
        {
            Text = "🤖 Espaço Seguro — Canais e Vídeos Liberados",
            ClientSize = new Size(540, 500),
            MinimumSize = new Size(480, 420),
            StartPosition = FormStartPosition.CenterScreen,
            TopMost = false
        };

        Color bg = config.IsDarkMode ? ColorTranslator.FromHtml("#121212") : Color.White;
        Color cardBg = config.IsDarkMode ? ColorTranslator.FromHtml("#1E1E1E") : ColorTranslator.FromHtml("#F2F7FF");
        Color fg = config.IsDarkMode ? Color.White : ColorTranslator.FromHtml("#0D1B2A");
        Color sub = config.IsDarkMode ? ColorTranslator.FromHtml("#B8B8B8") : ColorTranslator.FromHtml("#4A607A");
        Color accent = config.IsDarkMode ? ColorTranslator.FromHtml("#00E676") : ColorTranslator.FromHtml("#1976D2");
        Color btnText = config.IsDarkMode ? ColorTranslator.FromHtml("#121212") : Color.White;

        dialog.BackColor = bg;
        dialog.ForeColor = fg;

        var topPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 76,
            Padding = new Padding(16, 12, 16, 8)
        };

        var lblHeader = new Label
        {
            Text = "🤖 Espaço Seguro da Criança",
            Font = new Font("Segoe UI", 14F, FontStyle.Bold),
            ForeColor = accent,
            Dock = DockStyle.Top,
            Height = 30
        };

        var lblSub = new Label
        {
            Text = "Clique em qualquer canal ou vídeo abaixo para assistir com segurança (sem Shorts).",
            Font = new Font("Segoe UI", 9F),
            ForeColor = sub,
            Dock = DockStyle.Fill
        };

        topPanel.Controls.Add(lblSub);
        topPanel.Controls.Add(lblHeader);

        var listFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            Padding = new Padding(16, 6, 16, 12),
            BackColor = bg
        };

        var bottomPanel = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 62,
            Padding = new Padding(16, 10, 16, 10),
            BackColor = cardBg
        };

        var btnAdd = new Button
        {
            Text = "🔒 Adicionar / Remover (Pais)",
            Width = 230,
            Dock = DockStyle.Left,
            FlatStyle = FlatStyle.Flat,
            BackColor = accent,
            ForeColor = btnText,
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        btnAdd.FlatAppearance.BorderSize = 0;

        var btnClose = new Button
        {
            Text = "Fechar",
            Width = 100,
            Dock = DockStyle.Right,
            FlatStyle = FlatStyle.Flat,
            BackColor = bg,
            ForeColor = fg,
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
            Cursor = Cursors.Hand,
            DialogResult = DialogResult.OK
        };

        bottomPanel.Controls.Add(btnAdd);
        bottomPanel.Controls.Add(btnClose);

        void RenderList()
        {
            listFlow.Controls.Clear();
            int cardWidth = Math.Max(380, listFlow.ClientSize.Width - 40);

            if (config.SafeItems.Count == 0)
            {
                var emptyLbl = new Label
                {
                    Text = "Nenhum canal ou vídeo liberado ainda.\n\nPais: clique em 'Adicionar / Remover (Pais)' abaixo para colocar os links de canais ou vídeos do YouTube que a criança pode assistir.",
                    Width = cardWidth,
                    Height = 110,
                    ForeColor = sub,
                    Font = new Font("Segoe UI", 10F),
                    TextAlign = ContentAlignment.MiddleCenter
                };
                listFlow.Controls.Add(emptyLbl);
                return;
            }

            foreach (var item in config.SafeItems)
            {
                var card = new CardPanel
                {
                    Width = cardWidth,
                    Height = 76,
                    BackColor = cardBg,
                    BorderColor = accent,
                    BorderThickness = 1,
                    Padding = new Padding(12, 8, 12, 8),
                    Margin = new Padding(0, 0, 0, 10)
                };

                var btnWatch = new Button
                {
                    Text = "▶ Assistir",
                    Width = 104,
                    Dock = DockStyle.Right,
                    FlatStyle = FlatStyle.Flat,
                    BackColor = accent,
                    ForeColor = btnText,
                    Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                    Cursor = Cursors.Hand
                };
                btnWatch.FlatAppearance.BorderSize = 0;
                btnWatch.Click += (_, _) =>
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = item.Url,
                            UseShellExecute = true
                        });
                    }
                    catch
                    {
                        MessageBox.Show("Não foi possível abrir esse link no navegador.", "Erro ao abrir", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                };

                var textBox = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    ColumnCount = 1,
                    RowCount = 2,
                    Padding = new Padding(0, 0, 10, 0)
                };
                textBox.RowStyles.Add(new RowStyle(SizeType.Absolute, 26F));
                textBox.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

                string badge = item.Kind == "Canal" ? "📺 Canal" : "🎬 Vídeo";
                var lblTitle = new Label
                {
                    Text = $"{badge}: {item.Title}",
                    Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                    ForeColor = fg,
                    Dock = DockStyle.Fill,
                    TextAlign = ContentAlignment.MiddleLeft
                };

                var lblUrl = new Label
                {
                    Text = item.Url,
                    Font = new Font("Segoe UI", 8.3F),
                    ForeColor = sub,
                    Dock = DockStyle.Fill,
                    TextAlign = ContentAlignment.TopLeft
                };

                textBox.Controls.Add(lblTitle, 0, 0);
                textBox.Controls.Add(lblUrl, 0, 1);

                card.Controls.Add(textBox);
                card.Controls.Add(btnWatch);
                listFlow.Controls.Add(card);
            }
        }

        btnAdd.Click += (_, _) =>
        {
            if (PromptVerifySecret("Gerenciar Espaço Seguro", "Digite o PIN ou senha do responsável para editar os canais e vídeos liberados:"))
            {
                ShowManageSafeSpaceDialog();
                RenderList();
                ApplyThemeAndState();
            }
        };

        dialog.Controls.Add(listFlow);
        dialog.Controls.Add(topPanel);
        dialog.Controls.Add(bottomPanel);
        listFlow.ClientSizeChanged += (_, _) => RenderList();
        RenderList();
        dialog.ShowDialog(this);
    }

    private void ShowManageSafeSpaceDialog()
    {
        using var dialog = new Form
        {
            Text = "Gerenciar Canais e Vídeos Liberados (Pais)",
            ClientSize = new Size(500, 440),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = FormStartPosition.CenterParent
        };

        var lblName = new Label { Text = "Nome do Canal ou Vídeo:", Location = new Point(16, 14), AutoSize = true };
        var txtName = new TextBox { Location = new Point(16, 36), Width = 310, PlaceholderText = "Ex: Manual do Mundo" };

        var cmbKind = new ComboBox
        {
            Location = new Point(336, 36),
            Width = 144,
            DropDownStyle = ComboBoxStyle.DropDownList
        };
        cmbKind.Items.AddRange(new object[] { "Canal", "Vídeo" });
        cmbKind.SelectedIndex = 0;

        var lblUrl = new Label { Text = "Link do YouTube (cole o endereço completo):", Location = new Point(16, 70), AutoSize = true };
        var txtUrl = new TextBox { Location = new Point(16, 92), Width = 360, PlaceholderText = "https://www.youtube.com/@manualdomundo" };

        var btnAdd = new Button { Text = "+ Adicionar", Location = new Point(384, 90), Size = new Size(96, 28) };

        var listBox = new ListBox { Location = new Point(16, 134), Size = new Size(464, 236) };

        void RefreshListBox()
        {
            listBox.Items.Clear();
            foreach (var item in config.SafeItems)
            {
                listBox.Items.Add($"[{item.Kind}] {item.Title} — {item.Url}");
            }
        }

        btnAdd.Click += (_, _) =>
        {
            string name = txtName.Text.Trim();
            string url = txtUrl.Text.Trim();
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
            {
                MessageBox.Show("Preencha o nome e o link do YouTube.", "Campos obrigatórios", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                url = "https://" + url;
            }
            if (!url.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) &&
                !url.Contains("youtu.be", StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show("Cole um link válido do YouTube (youtube.com ou youtu.be).", "Link inválido", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            config.SafeItems.Add(new SafeMediaItem
            {
                Title = name,
                Url = url,
                Kind = cmbKind.SelectedItem?.ToString() ?? "Vídeo"
            });
            SaveConfig();
            txtName.Clear();
            txtUrl.Clear();
            RefreshListBox();
        };

        var btnRemove = new Button { Text = "Remover Selecionado", Location = new Point(16, 384), Size = new Size(165, 34) };
        btnRemove.Click += (_, _) =>
        {
            if (listBox.SelectedIndex >= 0 && listBox.SelectedIndex < config.SafeItems.Count)
            {
                config.SafeItems.RemoveAt(listBox.SelectedIndex);
                SaveConfig();
                RefreshListBox();
            }
        };

        var btnDone = new Button { Text = "Concluir", Location = new Point(380, 384), Size = new Size(100, 34), DialogResult = DialogResult.OK };

        dialog.Controls.AddRange(new Control[] { lblName, txtName, cmbKind, lblUrl, txtUrl, btnAdd, listBox, btnRemove, btnDone });
        RefreshListBox();
        dialog.ShowDialog(this);
    }

    // =========================================================================
    // 6. DEFINIR TEMPO PARA ASSISTIR YOUTUBE (TIMER AUTOMATICO)
    // =========================================================================
    private void ShowUnlockTimerDialog(bool requireAuth)
    {
        if (requireAuth)
        {
            if (!PromptVerifySecret("Liberar Tempo de YouTube", "Digite o PIN ou senha do responsável para definir o tempo de YouTube:", alwaysOnTop: true))
            {
                return;
            }
        }

        using var dialog = new Form
        {
            Text = "⏱️ Definir Tempo para Assistir YouTube",
            ClientSize = new Size(380, 255),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = FormStartPosition.CenterScreen,
            TopMost = true
        };

        var lbl = new Label
        {
            Text = "Por quanto tempo o YouTube ficará liberado?",
            Font = new Font("Segoe UI", 10F, FontStyle.Bold),
            Location = new Point(18, 16),
            AutoSize = true
        };

        var rb15 = new RadioButton { Text = "15 minutos", Location = new Point(18, 48), AutoSize = true };
        var rb30 = new RadioButton { Text = "30 minutos", Location = new Point(18, 76), AutoSize = true, Checked = true };
        var rb60 = new RadioButton { Text = "1 hora (60 minutos)", Location = new Point(18, 104), AutoSize = true };
        var rbCustom = new RadioButton { Text = "Personalizado (minutos):", Location = new Point(18, 132), AutoSize = true };
        var numCustom = new NumericUpDown
        {
            Location = new Point(210, 130),
            Width = 70,
            Minimum = 1,
            Maximum = 480,
            Value = Math.Clamp(config.DefaultUnlockMinutes > 0 ? config.DefaultUnlockMinutes : 20, 1, 480)
        };
        var rbUnlimited = new RadioButton { Text = "Sem limite (até travar manualmente)", Location = new Point(18, 162), AutoSize = true };

        var btnStart = new Button
        {
            Text = "Liberar Agora",
            Location = new Point(156, 200),
            Size = new Size(112, 36),
            DialogResult = DialogResult.OK
        };
        var btnCancel = new Button
        {
            Text = "Cancelar",
            Location = new Point(276, 200),
            Size = new Size(86, 36),
            DialogResult = DialogResult.Cancel
        };

        dialog.Controls.AddRange(new Control[] { lbl, rb15, rb30, rb60, rbCustom, numCustom, rbUnlimited, btnStart, btnCancel });
        dialog.AcceptButton = btnStart;
        dialog.CancelButton = btnCancel;

        if (dialog.ShowDialog() == DialogResult.OK)
        {
            int minutes = 30;
            if (rb15.Checked) minutes = 15;
            else if (rb30.Checked) minutes = 30;
            else if (rb60.Checked) minutes = 60;
            else if (rbCustom.Checked) minutes = (int)numCustom.Value;
            else if (rbUnlimited.Checked) minutes = 0;

            config.DefaultUnlockMinutes = minutes;
            SaveConfig();

            isYouTubeUnlocked = true;
            unlockExpiresAt = minutes > 0 ? DateTime.Now.AddMinutes(minutes) : null;
            SyncHostsBlocking();
            ApplyThemeAndState();
        }
    }

    // =========================================================================
    // 7. MONITOR DOS PAIS (HISTORICO DE TENTATIVAS DE FECHAR E BLOQUEIOS)
    // =========================================================================
    private void ShowMonitorDialog()
    {
        using var dialog = new Form
        {
            Text = "📊 Monitor dos Pais — Atividade do ViBlock PC",
            ClientSize = new Size(540, 470),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = FormStartPosition.CenterParent
        };

        var lblStats = new Label
        {
            Text =
                $"Tentativas de fechar o ViBlock sem conseguir: {config.FailedCloseAttempts}\n" +
                $"Tentativas de abrir YouTube/Shorts bloqueado: {config.BlockedYouTubeAttempts}\n" +
                $"Erros de PIN ou Senha: {config.WrongPinAttempts}",
            Font = new Font("Segoe UI", 10F, FontStyle.Bold),
            Location = new Point(16, 14),
            Size = new Size(508, 66)
        };

        var listBox = new ListBox
        {
            Location = new Point(16, 88),
            Size = new Size(508, 312),
            Font = new Font("Segoe UI", 9F)
        };

        void Populate()
        {
            listBox.Items.Clear();
            if (config.Events.Count == 0)
            {
                listBox.Items.Add("Nenhuma tentativa registrada até o momento.");
                return;
            }
            foreach (var ev in config.Events)
            {
                string icon = ev.Category switch
                {
                    "FecharApp" => "🚫 [Fechar App]",
                    "YouTube" => "🛡️ [YouTube]",
                    _ => "🔑 [PIN/Senha]"
                };
                listBox.Items.Add($"{ev.Timestamp:dd/MM HH:mm:ss}  {icon} {ev.Description}");
            }
        }

        var btnClear = new Button
        {
            Text = "🗑️ Zerar Histórico (PIN/Senha)",
            Location = new Point(16, 414),
            Size = new Size(210, 36)
        };
        btnClear.Click += (_, _) =>
        {
            if (PromptVerifySecret("Zerar Monitor dos Pais", "Digite o PIN ou senha para limpar os contadores e o histórico:"))
            {
                config.FailedCloseAttempts = 0;
                config.BlockedYouTubeAttempts = 0;
                config.WrongPinAttempts = 0;
                config.Events.Clear();
                SaveConfig();
                lblStats.Text =
                    "Tentativas de fechar o ViBlock sem conseguir: 0\n" +
                    "Tentativas de abrir YouTube/Shorts bloqueado: 0\n" +
                    "Erros de PIN ou Senha: 0";
                Populate();
                ApplyThemeAndState();
            }
        };

        var btnClose = new Button
        {
            Text = "Fechar",
            Location = new Point(424, 414),
            Size = new Size(100, 36),
            DialogResult = DialogResult.OK
        };

        dialog.Controls.AddRange(new Control[] { lblStats, listBox, btnClear, btnClose });
        Populate();
        dialog.ShowDialog(this);
    }

    // =========================================================================
    // 8. BLOQUEIO OPCIONAL NA REDE DO WINDOWS (ARQUIVO HOSTS)
    // =========================================================================
    private bool SyncHostsBlocking()
    {
        // Apenas no modo 4-6 anos (bloqueio total); 7-9 e 10-12 precisam carregar URLs especificas
        bool shouldBlockNetwork =
            config.UseHostsBlock &&
            config.IsProtectionActive &&
            !isYouTubeUnlocked &&
            config.SelectedAgeGroup == 0;

        try
        {
            if (!File.Exists(HostsFilePath)) return false;

            var lines = File.ReadAllLines(HostsFilePath).ToList();
            var cleaned = new List<string>();
            bool insideBlock = false;

            foreach (string line in lines)
            {
                if (line.Trim() == HostsStartMarker) { insideBlock = true; continue; }
                if (line.Trim() == HostsEndMarker) { insideBlock = false; continue; }
                if (!insideBlock) cleaned.Add(line);
            }

            if (shouldBlockNetwork)
            {
                cleaned.Add(HostsStartMarker);
                cleaned.Add("127.0.0.1 youtube.com");
                cleaned.Add("127.0.0.1 www.youtube.com");
                cleaned.Add("127.0.0.1 m.youtube.com");
                cleaned.Add("127.0.0.1 youtu.be");
                cleaned.Add("::1 youtube.com");
                cleaned.Add("::1 www.youtube.com");
                cleaned.Add(HostsEndMarker);
            }

            File.WriteAllLines(HostsFilePath, cleaned, Encoding.UTF8);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // =========================================================================
    // 9. JANELAS DE PIN / SENHA E CONFIGURACOES
    // =========================================================================
    private bool PromptVerifySecret(string title, string message, bool alwaysOnTop = false, bool isCloseAttempt = false)
    {
        using var dialog = new Form
        {
            Text = title,
            ClientSize = new Size(390, 210),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = FormStartPosition.CenterScreen,
            TopMost = alwaysOnTop
        };

        Color bg = config.IsDarkMode ? ColorTranslator.FromHtml("#1E1E1E") : Color.White;
        Color fg = config.IsDarkMode ? Color.White : ColorTranslator.FromHtml("#0D1B2A");
        Color accent = config.IsDarkMode ? ColorTranslator.FromHtml("#00E676") : ColorTranslator.FromHtml("#1976D2");
        Color btnText = config.IsDarkMode ? ColorTranslator.FromHtml("#121212") : Color.White;

        dialog.BackColor = bg;
        dialog.ForeColor = fg;

        string tipo = config.UsePassword ? "senha" : "PIN";
        var lblMsg = new Label
        {
            Text = message,
            Location = new Point(18, 16),
            Size = new Size(354, 52),
            Font = new Font("Segoe UI", 9.5F),
            ForeColor = fg
        };

        var txtCode = new TextBox
        {
            Location = new Point(18, 76),
            Width = 354,
            UseSystemPasswordChar = true,
            Font = new Font("Segoe UI", 12F),
            MaxLength = config.UsePassword ? 32 : 6,
            PlaceholderText = config.UsePassword ? "Digite sua senha" : "Digite seu PIN"
        };

        var lblErro = new Label
        {
            Text = "",
            Location = new Point(18, 114),
            Size = new Size(354, 22),
            ForeColor = ColorTranslator.FromHtml("#FF5252"),
            Font = new Font("Segoe UI", 9F, FontStyle.Bold)
        };

        bool verified = false;

        var btnOk = new Button
        {
            Text = isCloseAttempt ? "Confirmar" : "Liberar",
            Location = new Point(176, 152),
            Size = new Size(98, 36),
            FlatStyle = FlatStyle.Flat,
            BackColor = accent,
            ForeColor = btnText,
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        btnOk.FlatAppearance.BorderSize = 0;
        btnOk.Click += (_, _) =>
        {
            if (string.Equals(txtCode.Text.Trim(), config.SecretCode, StringComparison.Ordinal))
            {
                verified = true;
                dialog.DialogResult = DialogResult.OK;
                dialog.Close();
            }
            else
            {
                RecordEvent("PinIncorreto", $"Erro de {tipo} na tela: {title}");
                lblErro.Text = $"Código incorreto! Confira seu {tipo} e tente novamente.";
                txtCode.Clear();
                txtCode.Focus();
            }
        };

        var btnCancel = new Button
        {
            Text = "Cancelar",
            DialogResult = DialogResult.Cancel,
            Location = new Point(282, 152),
            Size = new Size(90, 36),
            FlatStyle = FlatStyle.Flat,
            BackColor = bg,
            ForeColor = fg,
            Cursor = Cursors.Hand
        };

        dialog.Controls.AddRange(new Control[] { lblMsg, txtCode, lblErro, btnOk, btnCancel });
        dialog.AcceptButton = btnOk;
        dialog.CancelButton = btnCancel;
        dialog.Shown += (_, _) =>
        {
            dialog.Activate();
            txtCode.Focus();
        };

        dialog.ShowDialog(alwaysOnTop ? null : this);
        return verified;
    }

    private void ShowChangeSecretDialog()
    {
        if (config.IsProtectionActive)
        {
            string dica = config.SecretCode == "1234" ? "\n(PIN padrão inicial: 1234)" : "";
            if (!PromptVerifySecret("Confirmar Acesso", $"Digite o código atual para alterar o PIN ou senha:{dica}"))
            {
                return;
            }
        }

        using var dialog = new Form
        {
            Text = "Escolher PIN ou Senha",
            ClientSize = new Size(370, 240),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = FormStartPosition.CenterParent
        };

        var rbPin = new RadioButton
        {
            Text = "Usar PIN numérico (4 a 6 números)",
            Location = new Point(18, 18),
            AutoSize = true,
            Checked = !config.UsePassword
        };

        var rbPass = new RadioButton
        {
            Text = "Usar Senha (letras e números, mín. 4 caracteres)",
            Location = new Point(18, 46),
            AutoSize = true,
            Checked = config.UsePassword
        };

        var lblNew = new Label
        {
            Text = "Digite o novo código:",
            Location = new Point(18, 84),
            AutoSize = true
        };

        var txtNew = new TextBox
        {
            Location = new Point(18, 108),
            Width = 334,
            UseSystemPasswordChar = true,
            Font = new Font("Segoe UI", 11.5F)
        };

        var lblHint = new Label
        {
            Text = "Este código protege o fechamento do app e o acesso ao YouTube.",
            Location = new Point(18, 144),
            Size = new Size(334, 24),
            ForeColor = Color.DimGray,
            Font = new Font("Segoe UI", 8.5F)
        };

        var btnSave = new Button
        {
            Text = "Salvar",
            Location = new Point(168, 184),
            Size = new Size(90, 34),
            DialogResult = DialogResult.None
        };

        var btnCancel = new Button
        {
            Text = "Cancelar",
            Location = new Point(264, 184),
            Size = new Size(88, 34),
            DialogResult = DialogResult.Cancel
        };

        btnSave.Click += (_, _) =>
        {
            string val = txtNew.Text.Trim();
            if (rbPin.Checked)
            {
                if (val.Length < 4 || val.Length > 6 || !val.All(char.IsDigit))
                {
                    MessageBox.Show("O PIN precisa ter entre 4 e 6 números.", "PIN inválido", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }
            else
            {
                if (val.Length < 4)
                {
                    MessageBox.Show("A senha precisa ter pelo menos 4 caracteres.", "Senha inválida", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }

            config.UsePassword = rbPass.Checked;
            config.SecretCode = val;
            SaveConfig();
            ApplyThemeAndState();
            MessageBox.Show(
                config.UsePassword ? "Senha salva com sucesso!" : "PIN salvo com sucesso!",
                "ViBlock PC",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information
            );
            dialog.DialogResult = DialogResult.OK;
            dialog.Close();
        };

        dialog.Controls.AddRange(new Control[] { rbPin, rbPass, lblNew, txtNew, lblHint, btnSave, btnCancel });
        dialog.AcceptButton = btnSave;
        dialog.CancelButton = btnCancel;
        dialog.ShowDialog(this);
    }

    private void ShowSettingsDialog()
    {
        using var dialog = new Form
        {
            Text = "Configurações do ViBlock PC",
            ClientSize = new Size(460, 360),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = FormStartPosition.CenterParent
        };

        var lblTitle = new Label
        {
            Text = "Proteção, Segundo Plano e Inicialização",
            Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
            Location = new Point(18, 16),
            AutoSize = true
        };

        var chkStartWithWindows = new CheckBox
        {
            Text = "Iniciar junto com o Windows em segundo plano (na bandeja do relógio)",
            Location = new Point(18, 48),
            Size = new Size(424, 28),
            Checked = config.StartWithWindows
        };

        var chkCloseTab = new CheckBox
        {
            Text = "Fechar automaticamente a aba do YouTube/Shorts (Ctrl + W)\n(Desmarcado = apenas minimiza a janela do navegador)",
            Location = new Point(18, 84),
            Size = new Size(424, 42),
            Checked = config.CloseTabOnBlock
        };

        var chkHosts = new CheckBox
        {
            Text = "Bloqueio extra na rede do Windows (arquivo hosts — 4 a 6 anos)\n(Requer executar o ViBlockPC.exe como Administrador)",
            Location = new Point(18, 134),
            Size = new Size(424, 42),
            Checked = config.UseHostsBlock
        };

        var btnManageSafe = new Button
        {
            Text = "🤖 Gerenciar Canais e Vídeos do Espaço Seguro",
            Location = new Point(18, 188),
            Size = new Size(424, 36)
        };
        btnManageSafe.Click += (_, _) =>
        {
            if (PromptVerifySecret("Gerenciar Espaço Seguro", "Digite o PIN ou senha do responsável:"))
            {
                ShowManageSafeSpaceDialog();
                ApplyThemeAndState();
            }
        };

        var btnSecret = new Button
        {
            Text = "🔑 Escolher PIN ou Senha de desbloqueio",
            Location = new Point(18, 232),
            Size = new Size(424, 36)
        };
        btnSecret.Click += (_, _) => ShowChangeSecretDialog();

        var btnClose = new Button
        {
            Text = "Salvar e Fechar",
            Location = new Point(308, 294),
            Size = new Size(134, 38),
            DialogResult = DialogResult.OK
        };

        dialog.Controls.AddRange(new Control[] { lblTitle, chkStartWithWindows, chkCloseTab, chkHosts, btnManageSafe, btnSecret, btnClose });
        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            config.StartWithWindows = chkStartWithWindows.Checked;
            config.CloseTabOnBlock = chkCloseTab.Checked;
            config.UseHostsBlock = chkHosts.Checked;
            SaveConfig();

            SyncStartupRegistration(config.StartWithWindows, showError: true);

            bool hostsOk = SyncHostsBlocking();
            if (config.UseHostsBlock && !hostsOk && config.SelectedAgeGroup == 0)
            {
                MessageBox.Show(
                    "Para usar o bloqueio extra via arquivo hosts, abra o ViBlockPC.exe como Administrador.\n\nO bloqueio direto de abas no navegador continua funcionando normalmente!",
                    "Permissão de Administrador",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information
                );
            }
        }
    }
}
