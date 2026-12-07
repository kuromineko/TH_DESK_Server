using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;
using Clipboard = System.Windows.Clipboard;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Brushes = System.Windows.Media.Brushes;

namespace TH_DESK_Server
{
    public class PeerSessionInfo
    {
        private static readonly SolidColorBrush OnlineBrush = CreateFrozenBrush("#10B981");
        private static readonly SolidColorBrush OfflineBrush = CreateFrozenBrush("#64748B");

        public string PeerId { get; set; } = "-";
        public string IpAddress { get; set; } = "-";
        public string Mode { get; set; } = "UDP Direct";
        public DateTime FirstSeen { get; set; } = DateTime.Now;
        public DateTime LastSeen { get; set; } = DateTime.Now;
        public long BytesTransferred { get; set; } = 0;

        public bool IsOnline => (DateTime.Now - LastSeen).TotalSeconds < 65;
        public string StatusText => IsOnline ? "Online" : "Offline";
        public SolidColorBrush StatusBrush => IsOnline ? OnlineBrush : OfflineBrush;
        public string LastSeenText => $"{LastSeen:HH:mm:ss} ({Math.Max(0, (int)(DateTime.Now - LastSeen).TotalSeconds)}s ago)";

        private static SolidColorBrush CreateFrozenBrush(string hex)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }
    }

    internal sealed class UdpRelaySession : IDisposable
    {
        public UdpClient Client { get; }
        public DateTime LastActivityUtc { get; set; }

        public UdpRelaySession(UdpClient client)
        {
            Client = client;
            LastActivityUtc = DateTime.UtcNow;
        }

        public void Dispose()
        {
            try { Client.Dispose(); } catch { }
        }
    }

    public partial class MainWindow : Window
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        private static readonly SolidColorBrush BrushPrimary = CreateFrozenBrush("#0071FF");
        private static readonly SolidColorBrush BrushGreen = CreateFrozenBrush("#10B981");
        private static readonly SolidColorBrush BrushRed = CreateFrozenBrush("#EF4444");
        private static readonly SolidColorBrush BrushCyan = CreateFrozenBrush("#38BDF8");
        private static readonly SolidColorBrush BrushAmber = CreateFrozenBrush("#F59E0B");
        private static readonly SolidColorBrush BrushMuted = CreateFrozenBrush("#94A3B8");
        private static readonly SolidColorBrush BrushSlate = CreateFrozenBrush("#64748B");
        private static readonly SolidColorBrush BrushInactiveBtn = CreateFrozenBrush("#262F45");

        private static readonly JsonSerializerOptions CompactJsonOptions = new()
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false
        };

        private Process? _hbbsProc;
        private Process? _hbbrProc;
        private TcpListener? _tcpBridgeListener;
        private TcpListener? _natTestListener;
        private TcpListener? _webConsoleListener;
        private CancellationTokenSource? _bridgeCts;
        private DispatcherTimer? _telemetryTimer;

        private bool _isRunning = false;
        private bool _isBusy = false;
        private bool _isExiting = false;
        private bool _isLoaded = false;
        private string _currentLang = "TH";
        private DateTime _serverStartTime;
        private int _activeTcpTunnels = 0;
        private long _totalBytesRouted = 0;
        private int _lastInternalHbbsPort = 14997;
        private int _lastRelayInPort = 4998;
        private string _lastDdns = "";
        private int _lastRelayOutPort = 4998;

        private readonly ConcurrentDictionary<string, PeerSessionInfo> _peers = new();
        private readonly ConcurrentQueue<string> _eventLogs = new();
        private readonly string _configPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "th_desk_server.cfg");
        private WinForms.NotifyIcon? _trayIcon;
        private const string AutoStartTaskName = "TH_DESK_Server_AutoStart";

        public MainWindow()
        {
            InitializeComponent();
            InitSystemTray();
            LoadSavedConfig();
            CheckAutoStartStatus();
            ApplyLanguage(_currentLang);
            InitTelemetryTimer();
            _isLoaded = true;

            AddServerLog("เริ่มต้นโปรแกรม TH_DESK Server Console พร้อมใช้งาน (รองรับ TH_DESK และ RustDesk)");

            string[] args = Environment.GetCommandLineArgs();
            if (args.Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase)))
            {
                this.Loaded += async (s, e) =>
                {
                    await StartServerCoreAsync();
                    MinimizeToSystemTray(showTip: false);
                };
            }
        }

        private static SolidColorBrush CreateFrozenBrush(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        // ==================== 0. Telemetry & Watchdog Timer ====================
        private void InitTelemetryTimer()
        {
            _telemetryTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _telemetryTimer.Tick += (s, e) =>
            {
                int onlineCount = _peers.Values.Count(p => p.IsOnline);
                txtStatOnlinePeers.Text = onlineCount.ToString();
                txtStatActiveTunnels.Text = Math.Max(0, Volatile.Read(ref _activeTcpTunnels)).ToString();
                txtStatTraffic.Text = FormatBytes(Interlocked.Read(ref _totalBytesRouted));

                if (_isRunning)
                {
                    TimeSpan up = DateTime.Now - _serverStartTime;
                    txtStatUptime.Text = $"{(int)up.TotalHours:D2}:{up.Minutes:D2}:{up.Seconds:D2}";

                    if (chkAutoRestartWatchdog.IsChecked == true && DateTime.Now.Second % 4 == 0)
                    {
                        EnsureProcessesAlive();
                    }
                }
                else
                {
                    txtStatUptime.Text = "00:00:00";
                }

                if (pageMonitor.Visibility == Visibility.Visible)
                {
                    string? selectedPeerId = (gridPeers.SelectedItem as PeerSessionInfo)?.PeerId;
                    var ordered = _peers.Values
                        .OrderByDescending(p => p.IsOnline)
                        .ThenByDescending(p => p.LastSeen)
                        .ToList();
                    gridPeers.ItemsSource = ordered;
                    if (selectedPeerId != null)
                    {
                        var match = ordered.FirstOrDefault(p => p.PeerId == selectedPeerId);
                        if (match != null) gridPeers.SelectedItem = match;
                    }
                }
            };
            _telemetryTimer.Start();
        }

        private void EnsureProcessesAlive()
        {
            if (!_isRunning || _isBusy) return;
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                if (_hbbrProc == null || _hbbrProc.HasExited)
                {
                    string hbbrPath = Path.Combine(baseDir, "hbbr.exe");
                    if (File.Exists(hbbrPath))
                    {
                        _hbbrProc = StartHiddenProcess(hbbrPath, $"-p {_lastRelayInPort}");
                        AddServerLog($"[Watchdog] ตรวจพบ hbbr.exe หยุดทำงาน -> สั่งรันใหม่อัตโนมัติที่พอร์ต {_lastRelayInPort}");
                    }
                }
                if (_hbbsProc == null || _hbbsProc.HasExited)
                {
                    string hbbsPath = Path.Combine(baseDir, "hbbs.exe");
                    if (File.Exists(hbbsPath))
                    {
                        _hbbsProc = StartHiddenProcess(hbbsPath, $"-p {_lastInternalHbbsPort} -r {_lastDdns}:{_lastRelayOutPort}");
                        AddServerLog($"[Watchdog] ตรวจพบ hbbs.exe หยุดทำงาน -> สั่งรันใหม่อัตโนมัติที่พอร์ต {_lastInternalHbbsPort}");
                    }
                }
            }
            catch { }
        }

        private void AddServerLog(string message)
        {
            string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
            _eventLogs.Enqueue(line);
            while (_eventLogs.Count > 120) _eventLogs.TryDequeue(out _);

            Dispatcher.BeginInvoke(() =>
            {
                txtServerLogs.Text = string.Join("\r\n", _eventLogs.Reverse());
            });
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
            if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F2} MB";
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
        }

        // ==================== 1. System Tray (Vector Icons, Zero Emojis) ====================
        private void InitSystemTray()
        {
            _trayIcon = new WinForms.NotifyIcon
            {
                Text = "TH_DESK Server Console (x64)",
                Icon = CreateAppTrayIcon(),
                Visible = true
            };

            _trayIcon.DoubleClick += (s, e) => RestoreFromTray();
            UpdateTrayMenuText();
        }

        private void UpdateTrayMenuText()
        {
            if (_trayIcon == null) return;
            bool isTH = (_currentLang == "TH");

            var oldMenu = _trayIcon.ContextMenuStrip;
            var menu = new WinForms.ContextMenuStrip();
            menu.Items.Add(
                isTH ? "เปิดหน้าต่าง TH_DESK Server" : "Open TH_DESK Server",
                CreateTrayMenuVectorBitmap("window"),
                (s, e) => RestoreFromTray());
            menu.Items.Add(
                isTH ? "เปิดหน้า Web Console บนเบราว์เซอร์" : "Open Web Console in Browser",
                CreateTrayMenuVectorBitmap("globe"),
                (s, e) => BtnOpenWeb_Click(this, new RoutedEventArgs()));
            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add(
                isTH ? "ปิดระบบและออกจากโปรแกรม" : "Stop Server & Exit",
                CreateTrayMenuVectorBitmap("close"),
                (s, e) => ExitApplication());

            _trayIcon.ContextMenuStrip = menu;
            oldMenu?.Dispose();
        }

        private static Drawing.Bitmap CreateTrayMenuVectorBitmap(string kind)
        {
            var bmp = new Drawing.Bitmap(16, 16);
            using var g = Drawing.Graphics.FromImage(bmp);
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);

            if (kind == "window")
            {
                using var pen = new Drawing.Pen(Drawing.Color.FromArgb(0, 113, 255), 1.6f);
                g.DrawRectangle(pen, 2, 2, 12, 9);
                g.DrawLine(pen, 5, 14, 11, 14);
                g.DrawLine(pen, 8, 11, 8, 14);
            }
            else if (kind == "globe")
            {
                using var pen = new Drawing.Pen(Drawing.Color.FromArgb(56, 189, 248), 1.5f);
                g.DrawEllipse(pen, 2, 2, 12, 12);
                g.DrawEllipse(pen, 5, 2, 6, 12);
                g.DrawLine(pen, 2, 8, 14, 8);
            }
            else
            {
                using var pen = new Drawing.Pen(Drawing.Color.FromArgb(239, 68, 68), 1.8f);
                g.DrawLine(pen, 4, 4, 12, 12);
                g.DrawLine(pen, 12, 4, 4, 12);
            }

            return bmp;
        }

        private Drawing.Icon CreateAppTrayIcon()
        {
            try
            {
                string? exePath = Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrEmpty(exePath))
                {
                    var exeIcon = Drawing.Icon.ExtractAssociatedIcon(exePath);
                    if (exeIcon != null)
                    {
                        this.Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                            exeIcon.Handle,
                            Int32Rect.Empty,
                            System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
                        return exeIcon;
                    }
                }
            }
            catch { }

            using var bmp = new Drawing.Bitmap(32, 32);
            using (var g = Drawing.Graphics.FromImage(bmp))
            {
                g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using var bgBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(0, 113, 255));
                g.FillEllipse(bgBrush, 2, 2, 28, 28);
                using var font = new Drawing.Font("Segoe UI", 10, Drawing.FontStyle.Bold);
                g.DrawString("TH", font, Drawing.Brushes.White, new Drawing.PointF(4, 7));
            }
            IntPtr hIcon = bmp.GetHicon();
            try
            {
                using var tmp = Drawing.Icon.FromHandle(hIcon);
                var cloned = (Drawing.Icon)tmp.Clone();
                this.Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                    cloned.Handle,
                    Int32Rect.Empty,
                    System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
                return cloned;
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }

        private void MinimizeToSystemTray(bool showTip = true)
        {
            this.Hide();
            this.ShowInTaskbar = false;

            if (showTip)
            {
                _trayIcon?.ShowBalloonTip(
                    2000,
                    "TH_DESK Server",
                    _currentLang == "TH"
                        ? "พับเก็บลง System Tray แล้ว (ดับเบิลคลิกไอคอนมุมขวาล่างเพื่อเปิดหน้าต่าง)"
                        : "Minimized to System Tray (Double-click tray icon to restore).",
                    WinForms.ToolTipIcon.Info);
            }
        }

        private void RestoreFromTray()
        {
            this.Show();
            this.ShowInTaskbar = true;
            this.WindowState = WindowState.Normal;
            this.Activate();
        }

        // ==================== 2. Auto-Start on Windows Boot ====================
        private void CheckAutoStartStatus()
        {
            try
            {
                var psi = new ProcessStartInfo("schtasks.exe", $"/Query /TN \"{AutoStartTaskName}\"")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                using var proc = Process.Start(psi);
                proc?.WaitForExit(1500);
                chkAutoStartBoot.IsChecked = (proc?.ExitCode == 0);
            }
            catch
            {
                chkAutoStartBoot.IsChecked = false;
            }
        }

        private void ChkAutoStartBoot_Click(object sender, RoutedEventArgs e)
        {
            bool enable = (chkAutoStartBoot.IsChecked == true);
            string exePath = Process.GetCurrentProcess().MainModule?.FileName
                             ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TH_DESK_Server.exe");

            if (enable)
            {
                SaveConfig();
                string args = $"/Create /TN \"{AutoStartTaskName}\" /TR \"\\\"{exePath}\\\" --autostart\" /SC ONLOGON /RL HIGHEST /F";
                StartHiddenProcess("schtasks.exe", args)?.WaitForExit();
                MessageBox.Show(
                    _currentLang == "TH"
                        ? "ตั้งค่าเปิดระบบ Server อัตโนมัติเมื่อเปิดเครื่อง Windows เรียบร้อยแล้ว!"
                        : "Auto-Start on Windows Boot enabled!",
                    "TH_DESK Server", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                StartHiddenProcess("schtasks.exe", $"/Delete /TN \"{AutoStartTaskName}\" /F")?.WaitForExit();
                MessageBox.Show(
                    _currentLang == "TH"
                        ? "ยกเลิกการเปิดอัตโนมัติเมื่อเปิดเครื่องแล้ว"
                        : "Auto-Start on Windows Boot disabled.",
                    "TH_DESK Server", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void SettingCheckbox_Changed(object sender, RoutedEventArgs e)
        {
            if (_isLoaded) SaveConfig();
        }

        // ==================== 3. Client Export (TH_DESK + Official RustDesk) ====================
        private static string SanitizeTomlValue(string value)
        {
            return value.Replace("\r", "").Replace("\n", "").Replace("'", "").Replace("\"", "").Trim();
        }

        /// <summary>
        /// Generates the official RustDesk Import Server Config / CLI (--config) string:
        /// Compact JSON -> UTF-8 -> URL-safe Base64 (no padding) -> Reversed.
        /// Works directly with RustDesk UI ("Import Server Config") and "rustdesk.exe --config".
        /// </summary>
        public static string GenerateRustDeskConfigString(string ddns, int idOut, int relayOut, string pubKey)
        {
            string cleanHost = SanitizeTomlValue(ddns);
            string cleanKey = SanitizeTomlValue(pubKey);

            var payload = new Dictionary<string, string>
            {
                ["host"] = $"{cleanHost}:{idOut}",
                ["relay"] = $"{cleanHost}:{relayOut}",
                ["api"] = "",
                ["key"] = cleanKey
            };

            string json = JsonSerializer.Serialize(payload, CompactJsonOptions);
            string base64Url = Convert.ToBase64String(Encoding.UTF8.GetBytes(json))
                .Replace('+', '-')
                .Replace('/', '_')
                .TrimEnd('=');

            char[] chars = base64Url.ToCharArray();
            Array.Reverse(chars);
            return new string(chars);
        }

        private static string GenerateClientToml(string ddns, int idOut, int relayOut, string pubKey)
        {
            string cleanHost = SanitizeTomlValue(ddns);
            string cleanKey = SanitizeTomlValue(pubKey);

            return
                $"rendezvous_server = '{cleanHost}:{idOut}'\r\n" +
                $"nat_type = 1\r\n" +
                $"serial = 0\r\n\r\n" +
                $"[options]\r\n" +
                $"custom-rendezvous-server = '{cleanHost}:{idOut}'\r\n" +
                $"relay-server = '{cleanHost}:{relayOut}'\r\n" +
                $"api-server = ''\r\n" +
                $"key = '{cleanKey}'\r\n" +
                $"direct-server = 'Y'\r\n";
        }

        private static string EscapeBatchEcho(string value)
        {
            return value
                .Replace("^", "^^")
                .Replace("&", "^&")
                .Replace("|", "^|")
                .Replace("<", "^<")
                .Replace(">", "^>")
                .Replace(")", "^)")
                .Replace("%", "%%");
        }

        private string GenerateClientBatScript(string ddns, int idOut, int relayOut, string pubKey)
        {
            string cleanHost = SanitizeTomlValue(ddns);
            string cleanKey = SanitizeTomlValue(pubKey);
            string batHost = EscapeBatchEcho(cleanHost);
            string batKey = EscapeBatchEcho(cleanKey);
            string rustDeskConfigStr = GenerateRustDeskConfigString(cleanHost, idOut, relayOut, cleanKey);

            return
                "@echo off\r\n" +
                "setlocal EnableExtensions\r\n" +
                "chcp 65001 >nul\r\n" +
                "title TH_DESK & RustDesk Client Auto-Setup\r\n" +
                "echo ==============================================================\r\n" +
                "echo   TH_DESK + Official RustDesk Auto-Config Setup\r\n" +
                $"echo   ID Server    : {batHost}:{idOut}\r\n" +
                $"echo   Relay Server : {batHost}:{relayOut}\r\n" +
                "echo ==============================================================\r\n" +
                "echo.\r\n" +
                "\r\n" +
                "set \"BAT_SELF=%~f0\"\r\n" +
                "set \"ORIG_APPDATA=%~1\"\r\n" +
                "if \"%ORIG_APPDATA%\"==\"\" set \"ORIG_APPDATA=%APPDATA%\"\r\n" +
                "\r\n" +
                "sc query RustDesk >nul 2>&1\r\n" +
                "if %errorlevel%==0 (\r\n" +
                "    net session >nul 2>&1\r\n" +
                "    if not %errorlevel%==0 (\r\n" +
                "        echo [Info] RustDesk Windows Service detected. Requesting Administrator rights...\r\n" +
                "        powershell -NoProfile -ExecutionPolicy Bypass -Command \"Start-Process -FilePath $env:BAT_SELF -ArgumentList ([char]34 + $env:ORIG_APPDATA + [char]34) -Verb RunAs\"\r\n" +
                "        exit /b\r\n" +
                "    )\r\n" +
                ")\r\n" +
                "\r\n" +
                "echo [1/4] Stopping running TH_DESK / RustDesk processes...\r\n" +
                "sc query RustDesk >nul 2>&1\r\n" +
                "if %errorlevel%==0 net stop RustDesk >nul 2>&1\r\n" +
                "taskkill /F /IM TH_DESK.exe >nul 2>&1\r\n" +
                "taskkill /F /IM rustdesk.exe >nul 2>&1\r\n" +
                "timeout /t 1 /nobreak >nul\r\n" +
                "\r\n" +
                "echo [2/4] Generating TOML configuration...\r\n" +
                "set \"TMP_TOML=%TEMP%\\th_desk_rustdesk2.toml\"\r\n" +
                "(\r\n" +
                $"echo rendezvous_server = '{batHost}:{idOut}'\r\n" +
                "echo nat_type = 1\r\n" +
                "echo serial = 0\r\n" +
                "echo.\r\n" +
                "echo [options]\r\n" +
                $"echo custom-rendezvous-server = '{batHost}:{idOut}'\r\n" +
                $"echo relay-server = '{batHost}:{relayOut}'\r\n" +
                "echo api-server = ''\r\n" +
                $"echo key = '{batKey}'\r\n" +
                "echo direct-server = 'Y'\r\n" +
                ") > \"%TMP_TOML%\"\r\n" +
                "\r\n" +
                "if not exist \"%ORIG_APPDATA%\\TH_DESK\\config\" mkdir \"%ORIG_APPDATA%\\TH_DESK\\config\" >nul 2>&1\r\n" +
                "copy /Y \"%TMP_TOML%\" \"%ORIG_APPDATA%\\TH_DESK\\config\\TH_DESK2.toml\" >nul\r\n" +
                "echo   [OK] TH_DESK Config        : %ORIG_APPDATA%\\TH_DESK\\config\\TH_DESK2.toml\r\n" +
                "\r\n" +
                "if not exist \"%ORIG_APPDATA%\\RustDesk\\config\" mkdir \"%ORIG_APPDATA%\\RustDesk\\config\" >nul 2>&1\r\n" +
                "copy /Y \"%TMP_TOML%\" \"%ORIG_APPDATA%\\RustDesk\\config\\RustDesk2.toml\" >nul\r\n" +
                "echo   [OK] RustDesk User Config  : %ORIG_APPDATA%\\RustDesk\\config\\RustDesk2.toml\r\n" +
                "\r\n" +
                "if /I not \"%APPDATA%\"==\"%ORIG_APPDATA%\" (\r\n" +
                "    if not exist \"%APPDATA%\\TH_DESK\\config\" mkdir \"%APPDATA%\\TH_DESK\\config\" >nul 2>&1\r\n" +
                "    copy /Y \"%TMP_TOML%\" \"%APPDATA%\\TH_DESK\\config\\TH_DESK2.toml\" >nul 2>&1\r\n" +
                "    if not exist \"%APPDATA%\\RustDesk\\config\" mkdir \"%APPDATA%\\RustDesk\\config\" >nul 2>&1\r\n" +
                "    copy /Y \"%TMP_TOML%\" \"%APPDATA%\\RustDesk\\config\\RustDesk2.toml\" >nul 2>&1\r\n" +
                ")\r\n" +
                "\r\n" +
                "set \"SVC_CFG=%SystemRoot%\\ServiceProfiles\\LocalService\\AppData\\Roaming\\RustDesk\\config\"\r\n" +
                "net session >nul 2>&1\r\n" +
                "if %errorlevel%==0 (\r\n" +
                "    if not exist \"%SVC_CFG%\" mkdir \"%SVC_CFG%\" >nul 2>&1\r\n" +
                "    copy /Y \"%TMP_TOML%\" \"%SVC_CFG%\\RustDesk2.toml\" >nul 2>&1\r\n" +
                "    if %errorlevel%==0 echo   [OK] RustDesk Service Cfg  : %SVC_CFG%\\RustDesk2.toml\r\n" +
                ") else (\r\n" +
                "    echo   [Info] Not elevated - skipped LocalService path ^(only needed if RustDesk Service is installed^)\r\n" +
                ")\r\n" +
                "del /F /Q \"%TMP_TOML%\" >nul 2>&1\r\n" +
                "\r\n" +
                "echo [3/4] Applying via RustDesk CLI if installed...\r\n" +
                $"set \"RD_CFG={rustDeskConfigStr}\"\r\n" +
                "if exist \"%ProgramFiles%\\RustDesk\\rustdesk.exe\" (\r\n" +
                "    \"%ProgramFiles%\\RustDesk\\rustdesk.exe\" --config \"%RD_CFG%\" >nul 2>&1\r\n" +
                "    echo   [OK] Applied to \"%ProgramFiles%\\RustDesk\\rustdesk.exe\"\r\n" +
                ") else if exist \"%ProgramFiles(x86)%\\RustDesk\\rustdesk.exe\" (\r\n" +
                "    \"%ProgramFiles(x86)%\\RustDesk\\rustdesk.exe\" --config \"%RD_CFG%\" >nul 2>&1\r\n" +
                "    echo   [OK] Applied to \"%ProgramFiles(x86)%\\RustDesk\\rustdesk.exe\"\r\n" +
                ")\r\n" +
                "\r\n" +
                "echo [4/4] Restarting RustDesk Windows Service ^(if installed^)...\r\n" +
                "sc query RustDesk >nul 2>&1\r\n" +
                "if %errorlevel%==0 (\r\n" +
                "    net start RustDesk >nul 2>&1\r\n" +
                "    echo   [OK] RustDesk Windows Service restarted.\r\n" +
                ")\r\n" +
                "\r\n" +
                "echo.\r\n" +
                "echo ==============================================================\r\n" +
                "echo   [SUCCESS] Setup complete! Works with both TH_DESK and RustDesk.\r\n" +
                "echo ==============================================================\r\n" +
                "echo.\r\n" +
                "pause\r\n";
        }

        private static string GenerateRustDeskImportGuide(string ddns, int idOut, int relayOut, string pubKey, string configStr)
        {
            return
                "=================================================================\r\n" +
                "  TH_DESK / Official RustDesk Client Configuration Guide\r\n" +
                "=================================================================\r\n\r\n" +
                "1) RUSTDESK ONE-CLICK IMPORT STRING (Windows / macOS / Linux / Android / iOS)\r\n" +
                "   Copy the single line below, then open RustDesk:\r\n" +
                "   Settings -> Network -> Unlock -> ID/Relay Server -> Import Server Config -> Apply\r\n\r\n" +
                $"{configStr}\r\n\r\n" +
                "2) COMMAND LINE DEPLOYMENT (Windows / Linux / macOS)\r\n" +
                $"   rustdesk.exe --config \"{configStr}\"\r\n\r\n" +
                "3) MANUAL NETWORK SETTINGS\r\n" +
                $"   ID Server    : {ddns}:{idOut}\r\n" +
                $"   Relay Server : {ddns}:{relayOut}\r\n" +
                $"   API Server   : (leave blank)\r\n" +
                $"   Key          : {pubKey}\r\n\r\n" +
                "4) MANUAL FILE COPY PATHS (RustDesk2.toml / TH_DESK2.toml)\r\n" +
                "   - Windows (RustDesk Service)  : C:\\Windows\\ServiceProfiles\\LocalService\\AppData\\Roaming\\RustDesk\\config\\RustDesk2.toml\r\n" +
                "   - Windows (RustDesk Portable) : %APPDATA%\\RustDesk\\config\\RustDesk2.toml\r\n" +
                "   - Windows (TH_DESK)           : %APPDATA%\\TH_DESK\\config\\TH_DESK2.toml\r\n" +
                "   - Linux                       : ~/.config/rustdesk/RustDesk2.toml\r\n" +
                "   - macOS                       : ~/Library/Preferences/com.carriez.RustDesk/RustDesk2.toml\r\n";
        }

        private bool TryGetReadyExportValues(out string ddns, out int idOut, out int relayOut, out string pubKey)
        {
            ddns = "";
            idOut = 0;
            relayOut = 0;
            pubKey = "";

            if (!ValidateInputs(out _, out idOut, out _, out relayOut, out _))
                return false;

            ddns = txtDdns.Text.Trim();
            pubKey = txtPubKey.Text.Trim();

            if (string.IsNullOrEmpty(pubKey) || pubKey == "-" || pubKey == "Generating...")
            {
                MessageBox.Show(
                    _currentLang == "TH"
                        ? "กรุณากดปุ่ม 'เปิดระบบ Server' ให้ระบบสร้าง Public Key ก่อนดำเนินการครับ"
                        : "Please start the server first to generate the Public Key.",
                    "TH_DESK Server", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
            return true;
        }

        private void BtnCopyRustDesk_Click(object sender, RoutedEventArgs e)
        {
            if (!TryGetReadyExportValues(out string ddns, out int idOut, out int relayOut, out string pubKey))
                return;

            string configStr = GenerateRustDeskConfigString(ddns, idOut, relayOut, pubKey);
            Clipboard.SetText(configStr);
            lblStatus.Text = _currentLang == "TH"
                ? "คัดลอก RustDesk Import String แล้ว — นำไปกด 'Import Server Config' ในโปรแกรม RustDesk ได้ทันที!"
                : "Copied RustDesk Import String! Paste via Settings > Network > Import Server Config in RustDesk.";
            lblStatus.Foreground = BrushCyan;
        }

        private void BtnExportClient_Click(object sender, RoutedEventArgs e)
        {
            if (!TryGetReadyExportValues(out string ddns, out int idOut, out int relayOut, out string pubKey))
                return;

            string exportDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Client_Config_Export");
            Directory.CreateDirectory(exportDir);

            string tomlContent = GenerateClientToml(ddns, idOut, relayOut, pubKey);
            string configStr = GenerateRustDeskConfigString(ddns, idOut, relayOut, pubKey);
            string batScript = GenerateClientBatScript(ddns, idOut, relayOut, pubKey);
            string guideText = GenerateRustDeskImportGuide(ddns, idOut, relayOut, pubKey, configStr);

            var utf8NoBom = new UTF8Encoding(false);
            File.WriteAllText(Path.Combine(exportDir, "RustDesk2.toml"), tomlContent, utf8NoBom);
            File.WriteAllText(Path.Combine(exportDir, "TH_DESK2.toml"), tomlContent, utf8NoBom);
            File.WriteAllText(Path.Combine(exportDir, "Setup_TH_DESK_RustDesk_Client.bat"), batScript, utf8NoBom);
            File.WriteAllText(Path.Combine(exportDir, "RustDesk_Import_Config.txt"), guideText, utf8NoBom);

            Process.Start("explorer.exe", exportDir);
            lblStatus.Text = _currentLang == "TH"
                ? "ส่งออกไฟล์สำเร็จ! รองรับทั้ง TH_DESK และ RustDesk (BAT + RustDesk2.toml + Import Config)"
                : "Exported client files for TH_DESK & RustDesk (BAT + RustDesk2.toml + Import Config)!";
            lblStatus.Foreground = BrushGreen;
            AddServerLog("ส่งออกไฟล์ตั้งค่าลูกข่าย (TH_DESK + RustDesk: BAT, RustDesk2.toml, TH_DESK2.toml, Import Config) เรียบร้อยแล้ว");
        }

        // ==================== 4. Extract Embedded Server Binaries ====================
        private void ExtractEmbeddedServerFiles()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            ExtractSingleFile("hbbs.exe", Path.Combine(baseDir, "hbbs.exe"));
            ExtractSingleFile("hbbr.exe", Path.Combine(baseDir, "hbbr.exe"));
        }

        private void ExtractSingleFile(string fileName, string outputPath)
        {
            if (File.Exists(outputPath)) return;
            try
            {
                var assembly = Assembly.GetExecutingAssembly();
                string? resourceName = assembly.GetManifestResourceNames()
                    .FirstOrDefault(r => r.EndsWith(fileName, StringComparison.OrdinalIgnoreCase));

                if (resourceName != null)
                {
                    using Stream? stream = assembly.GetManifestResourceStream(resourceName);
                    if (stream != null)
                    {
                        using FileStream fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write);
                        stream.CopyTo(fs);
                        return;
                    }
                }

                var uri = new Uri($"pack://application:,,,/{fileName}", UriKind.Absolute);
                var resInfo = Application.GetResourceStream(uri);
                if (resInfo?.Stream != null)
                {
                    using FileStream fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write);
                    resInfo.Stream.CopyTo(fs);
                }
            }
            catch { }
        }

        // ==================== 5. Navigation ====================
        private void SetActivePage(string page)
        {
            pageDashboard.Visibility = page == "DASH" ? Visibility.Visible : Visibility.Collapsed;
            pageMonitor.Visibility = page == "MON" ? Visibility.Visible : Visibility.Collapsed;
            pageSettings.Visibility = page == "SET" ? Visibility.Visible : Visibility.Collapsed;
            pageAbout.Visibility = page == "ABOUT" ? Visibility.Visible : Visibility.Collapsed;

            navDashboard.Background = page == "DASH" ? BrushPrimary : Brushes.Transparent;
            navDashboard.Foreground = page == "DASH" ? Brushes.White : BrushMuted;

            navMonitor.Background = page == "MON" ? BrushPrimary : Brushes.Transparent;
            navMonitor.Foreground = page == "MON" ? Brushes.White : BrushMuted;

            navSettings.Background = page == "SET" ? BrushPrimary : Brushes.Transparent;
            navSettings.Foreground = page == "SET" ? Brushes.White : BrushMuted;

            navAbout.Background = page == "ABOUT" ? BrushPrimary : Brushes.Transparent;
            navAbout.Foreground = page == "ABOUT" ? Brushes.White : BrushMuted;
        }

        private void NavDashboard_Click(object sender, RoutedEventArgs e) => SetActivePage("DASH");
        private void NavMonitor_Click(object sender, RoutedEventArgs e) => SetActivePage("MON");
        private void NavSettings_Click(object sender, RoutedEventArgs e) => SetActivePage("SET");
        private void NavAbout_Click(object sender, RoutedEventArgs e) => SetActivePage("ABOUT");

        private void BtnClearPeers_Click(object sender, RoutedEventArgs e)
        {
            foreach (var kv in _peers.Where(x => !x.Value.IsOnline).ToList())
            {
                _peers.TryRemove(kv.Key, out _);
            }
            gridPeers.ItemsSource = _peers.Values
                .OrderByDescending(p => p.IsOnline)
                .ThenByDescending(p => p.LastSeen)
                .ToList();
        }

        // ==================== 6. Bilingual UI (TH / EN, SVG Icons Preserved) ====================
        private void BtnLangToggle_Click(object sender, RoutedEventArgs e)
        {
            ApplyLanguage(_currentLang == "TH" ? "EN" : "TH");
            SaveConfig();
        }

        private void BtnSetLangTH_Click(object sender, RoutedEventArgs e)
        {
            ApplyLanguage("TH");
            SaveConfig();
        }

        private void BtnSetLangEN_Click(object sender, RoutedEventArgs e)
        {
            ApplyLanguage("EN");
            SaveConfig();
        }

        private void ApplyLanguage(string lang)
        {
            _currentLang = lang;
            bool isTH = (lang == "TH");

            btnLangTH.Background = isTH ? BrushPrimary : BrushInactiveBtn;
            btnLangEN.Background = !isTH ? BrushPrimary : BrushInactiveBtn;
            txtLangToggle.Text = isTH ? "ภาษา: TH" : "Lang: EN";

            UpdateTrayMenuText();

            // Sidebar
            txtNavDashboard.Text = isTH ? "หน้าหลัก Server" : "Dashboard";
            txtNavMonitor.Text = isTH ? "เครื่องที่เชื่อมต่อ (Live)" : "Live Peers & Logs";
            txtNavSettings.Text = isTH ? "ตั้งค่าระบบ" : "Settings";
            txtNavAbout.Text = isTH ? "เกี่ยวกับโปรแกรม" : "About & Credits";
            txtOpenWebSidebar.Text = isTH ? "เปิดดูบนเบราว์เซอร์" : "Open in Browser";

            // Telemetry cards
            lblStatPeersTitle.Text = isTH ? "เครื่องที่ออนไลน์" : "Online Peers";
            lblStatTunnelsTitle.Text = isTH ? "ท่อที่กำลังเชื่อม" : "Active Tunnels";
            lblStatTrafficTitle.Text = isTH ? "ข้อมูลสะสม (Traffic)" : "Server Traffic";
            lblStatUptimeTitle.Text = isTH ? "เวลาทำงาน (Uptime)" : "Server Uptime";

            // Dashboard config
            lblDdnsTitle.Text = isTH ? "1. โดเมน DDNS หรือ Public IP ของคุณ" : "1. Your DDNS Domain or Public IP";
            lblDdnsSub.Text = isTH ? "ที่อยู่สำหรับให้เครื่องปลายทางเชื่อมต่อและเปิดหน้า Web Console" : "External host address for client connections & Web Console";
            lblIdServerTitle.Text = isTH ? "2. ID Server (hbbs)" : "2. ID Server (hbbs)";
            lblRelayServerTitle.Text = isTH ? "3. Relay Server (hbbr)" : "3. Relay Server (hbbr)";
            lblIdInPort.Text = isTH ? "IN Port (ในเครื่อง):" : "IN Port (Local):";
            lblIdOutPort.Text = isTH ? "Out Port (พอร์ตนอก):" : "Out Port (External):";
            lblRelayInPort.Text = isTH ? "IN Port (ในเครื่อง):" : "IN Port (Local):";
            lblRelayOutPort.Text = isTH ? "Out Port (พอร์ตนอก):" : "Out Port (External):";

            if (!_isRunning)
            {
                txtBtnToggle.Text = isTH ? "เปิดระบบ Server + Web Console + เปิด Firewall" : "Start Server + Web Console & Firewall";
                iconToggle.Data = (Geometry)FindResource("IconPlay");
                lblStatus.Text = isTH
                    ? "พร้อมทำงาน — รองรับทั้ง TH_DESK, RustDesk (UDP/TCP) และ Web Console"
                    : "Ready — Supports TH_DESK, official RustDesk (UDP/TCP), and Web Console";
            }
            else
            {
                txtBtnToggle.Text = isTH ? "หยุดการทำงาน Server (Stop)" : "Stop Server Processes";
                iconToggle.Data = (Geometry)FindResource("IconStop");
            }

            txtBtnCheckPort.Text = isTH ? "เช็คพอร์ต" : "Test Ports";
            lblPubKeyTitle.Text = isTH ? "Public Key (สร้างอัตโนมัติจาก id_ed25519.pub)" : "Public Key (auto-generated from id_ed25519.pub)";
            lblClientConfigTitle.Text = isTH ? "ข้อมูลสำหรับนำไปใส่ใน TH_DESK หรือ RustDesk (ฝั่งผู้ใช้งาน)" : "Client Configuration for TH_DESK & Official RustDesk";
            txtBtnCopy.Text = isTH ? "คัดลอกค่าทั้งหมด" : "Copy All Info";
            txtBtnCopyRustDesk.Text = isTH ? "คัดลอก RustDesk Import" : "Copy RustDesk Import";
            txtBtnExportClient.Text = isTH ? "ส่งออก (TH_DESK / RustDesk)" : "Export (TH_DESK / RustDesk)";

            // Monitor page
            lblMonitorHeader.Text = isTH ? "เครื่องที่เชื่อมต่อออนไลน์ (Connected Peers)" : "Connected Peers (Live Monitor)";
            lblMonitorSub.Text = isTH ? "แสดงรายการเครื่องลูกข่ายที่ติดต่อผ่านเซิร์ฟเวอร์แบบเรียลไทม์" : "Real-time list of connected TH_DESK / RustDesk client peers";
            txtBtnOpenWebMon.Text = isTH ? "เปิดบนเว็บเบราว์เซอร์" : "Open Web Console";
            txtBtnClearPeers.Text = isTH ? "ล้างรายการที่ออฟไลน์" : "Clear Offline Peers";
            colStatus.Header = isTH ? "สถานะ (Status)" : "Status";
            colPeerId.Header = isTH ? "หมายเลขเครื่อง (Peer ID)" : "Peer ID";
            colIp.Header = isTH ? "IP Address ต้นทาง" : "Source IP";
            colMode.Header = isTH ? "โหมดการเชื่อมต่อ (Mode)" : "Connection Mode";
            colLastSeen.Header = isTH ? "อัปเดตล่าสุด (Last Seen)" : "Last Seen";
            lblLogsHeader.Text = isTH ? "บันทึกเหตุการณ์เซิร์ฟเวอร์แบบเรียลไทม์ (Real-Time Server Logs)" : "Real-Time Server Event Logs";

            // Settings page
            lblSettingsHeader.Text = isTH ? "ตั้งค่าระบบ (System Settings)" : "System Settings";
            lblSettingsSub.Text = isTH ? "กำหนดภาษา พฤติกรรมการเปิดพอร์ต ระบบ Watchdog และการจัดการไฟล์ระบบ" : "Configure language, port behavior, Watchdog auto-heal, and server keys";
            lblLangSettingTitle.Text = isTH ? "ภาษาที่แสดงผล (Display Language)" : "Display Language";
            lblLangSettingDesc.Text = isTH ? "สลับภาษาเมนูและข้อความแจ้งเตือนระหว่าง ภาษาไทย และ English" : "Switch interface language between Thai and English";
            chkAutoStartBoot.Content = isTH ? "เปิดโปรแกรมและรันระบบ Server อัตโนมัติเมื่อเปิดเครื่อง Windows (Auto-Start on Boot)" : "Launch & start server automatically on Windows boot (Auto-Start)";
            chkMinimizeToTray.Content = isTH ? "พับเก็บลงมุมขวาล่างข้างนาฬิกา (System Tray) เมื่อกดปุ่มย่อหน้าต่าง" : "Minimize to System Tray when clicking the minimize button";
            chkEnableWebConsole.Content = isTH ? "เปิดระบบ Web Console Dashboard (ให้เช็คสถานะผ่านเว็บเบราว์เซอร์และมือถือได้)" : "Enable Built-in Web Console Dashboard (accessible via browser/mobile)";
            chkAutoRestartWatchdog.Content = isTH ? "เปิดระบบ Auto-Heal Watchdog (สั่งรัน hbbs/hbbr ใหม่อัตโนมัติหากโปรเซสหลุด)" : "Enable Auto-Heal Watchdog (auto-restart hbbs/hbbr if crashed)";
            chkAutoFirewall.Content = isTH ? "เปิดพอร์ตใน Windows Firewall อัตโนมัติทุกครั้งที่กดเริ่มระบบ Server" : "Automatically open Windows Firewall rules on server start";
            chkSaveConfig.Content = isTH ? "บันทึกค่า DDNS และหมายเลข Port อัตโนมัติเมื่อกดเปิดระบบ" : "Automatically save DDNS & port configuration on server start";
            chkKillOnExit.Content = isTH ? "ปิดโปรเซส hbbs.exe และ hbbr.exe อัตโนมัติเมื่อกดปิดโปรแกรมนี้" : "Stop hbbs.exe and hbbr.exe automatically when exiting";
            lblFolderSettingTitle.Text = isTH ? "การจัดการไฟล์ Server และรหัสความปลอดภัย (Key Management)" : "Server Files & Key Management";
            txtBtnOpenFolder.Text = isTH ? "เปิดโฟลเดอร์เก็บไฟล์ Server" : "Open Server Folder";
            txtBtnResetKey.Text = isTH ? "ลบและสร้าง Public Key ใหม่" : "Reset & Regenerate Public Key";

            // About page
            lblAboutHeader.Text = isTH ? "เกี่ยวกับ TH_DESK (About & Open Source Credits)" : "About TH_DESK & Open Source Credits";
            lblAboutDesc.Text = isTH ? "โปรแกรมรีโมทเดสก์ท็อปและตัวจัดการเซิร์ฟเวอร์แบบโอเพนซอร์ส แจกจ่ายฟรีสำหรับทุกคน" : "Open-source remote desktop server console compatible with TH_DESK & RustDesk";
            lblCreatorTitle.Text = isTH ? "ผู้พัฒนาและดูแลโปรเจกต์ (Developer & Maintainer)" : "Developer & Maintainer";
            lblCreatorName.Text = isTH ? "พัฒนาและดูแลโปรเจกต์โดย: kuromineko" : "Developed & Maintained by: kuromineko";
            txtBtnOpenMyGithub.Text = isTH ? "เปิดหน้า GitHub ของ TH_DESK (kuromineko/TH_DESK)" : "Open TH_DESK GitHub (kuromineko/TH_DESK)";
            lblSourceTitle.Text = isTH ? "ที่มาของซอร์สโค้ดต้นฉบับและสัญญาอนุญาต (Upstream & License)" : "Upstream Source & License";
            lblLicenseNotice.Text = isTH
                ? "โปรแกรม TH_DESK พัฒนาต่อยอดจากโปรเจกต์โอเพนซอร์ส RustDesk และทำงานร่วมกับคอร์เซิร์ฟเวอร์ RustDesk Server OSS (hbbs / hbbr) เผยแพร่ภายใต้สัญญาอนุญาตสาธารณะ GNU Affero General Public License v3.0 (AGPL-3.0)"
                : "TH_DESK builds upon the open-source RustDesk ecosystem and operates with RustDesk Server OSS (hbbs / hbbr), distributed under the GNU Affero General Public License v3.0 (AGPL-3.0).";
            txtBtnOpenRustDeskGithub.Text = isTH ? "โค้ดต้นฉบับ RustDesk Official" : "Official RustDesk Repository";
            txtBtnOpenLicense.Text = isTH ? "อ่านสัญญาอนุญาต AGPL-3.0" : "View AGPL-3.0 License";
        }

        // ==================== 7. Server Control, UDP/TCP Proxy & Web Dashboard ====================
        private void SetStoppedUiState(string? statusMessage = null)
        {
            bool isTH = (_currentLang == "TH");
            _isRunning = false;
            txtBtnToggle.Text = isTH ? "เปิดระบบ Server + Web Console + เปิด Firewall" : "Start Server + Web Console & Firewall";
            iconToggle.Data = (Geometry)FindResource("IconPlay");
            btnToggle.Background = BrushGreen;
            dotStatus.Fill = BrushSlate;
            txtHeaderStatus.Text = "Offline";
            txtHeaderStatus.Foreground = BrushMuted;
            lblStatus.Text = statusMessage ?? (isTH ? "หยุดการทำงานของระบบ Server เรียบร้อยแล้ว" : "Server processes stopped.");
            lblStatus.Foreground = BrushMuted;
        }

        private async void BtnToggle_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy) return;

            if (_isRunning)
            {
                _isBusy = true;
                btnToggle.IsEnabled = false;
                try
                {
                    await Task.Run(StopServerProcesses);
                    SetStoppedUiState();
                    AddServerLog("หยุดการทำงานระบบ Server และปิดพอร์ตเชื่อมต่อแล้ว");
                }
                finally
                {
                    _isBusy = false;
                    btnToggle.IsEnabled = true;
                }
                return;
            }

            await StartServerCoreAsync();
        }

        private async Task StartServerCoreAsync()
        {
            if (_isBusy) return;
            bool isTH = (_currentLang == "TH");

            if (!ValidateInputs(out int idIn, out int idOut, out int relayIn, out int relayOut, out int webPort))
                return;

            _isBusy = true;
            btnToggle.IsEnabled = false;

            try
            {
                if (chkSaveConfig.IsChecked == true)
                    SaveConfig();

                ExtractEmbeddedServerFiles();

                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string hbbsPath = Path.Combine(baseDir, "hbbs.exe");
                string hbbrPath = Path.Combine(baseDir, "hbbr.exe");

                if (!File.Exists(hbbsPath) || !File.Exists(hbbrPath))
                {
                    MessageBox.Show(
                        isTH ? "ไม่พบไฟล์ hbbs.exe หรือ hbbr.exe!" : "Could not find hbbs.exe or hbbr.exe!",
                        "TH_DESK Server", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                string ddns = txtDdns.Text.Trim();
                bool openFw = (chkAutoFirewall.IsChecked == true);
                bool enableWeb = (chkEnableWebConsole.IsChecked == true);

                int internalHbbsPort = PickInternalHbbsPort(idIn, relayIn, webPort);
                _lastInternalHbbsPort = internalHbbsPort;
                _lastRelayInPort = relayIn;
                _lastDdns = ddns;
                _lastRelayOutPort = relayOut;

                lblStatus.Text = isTH ? "กำลังเริ่มระบบ Server + Live Monitor + Web Console..." : "Starting Server + Live Monitor + Web Console...";
                lblStatus.Foreground = BrushCyan;

                await Task.Run(() =>
                {
                    StopServerProcesses();

                    if (openFw)
                    {
                        AllowProgramInFirewall("TH_DESK_SERVER_MANAGER", Process.GetCurrentProcess().MainModule?.FileName ?? "");
                        AllowProgramInFirewall("TH_DESK_HBBS_APP", hbbsPath);
                        AllowProgramInFirewall("TH_DESK_HBBR_APP", hbbrPath);

                        for (int p = idIn - 2; p <= idIn + 3; p++)
                        {
                            if (p > 0 && p <= 65535)
                            {
                                OpenFirewall($"TH_DESK_ID_TCP_{p}", p, "TCP");
                                OpenFirewall($"TH_DESK_ID_UDP_{p}", p, "UDP");
                            }
                        }
                        OpenFirewall($"TH_DESK_RELAY_TCP_{relayIn}", relayIn, "TCP");
                        if (enableWeb) OpenFirewall($"TH_DESK_WEB_{webPort}", webPort, "TCP");
                    }

                    _hbbrProc = StartHiddenProcess(hbbrPath, $"-p {relayIn}");
                    _hbbsProc = StartHiddenProcess(hbbsPath, $"-p {internalHbbsPort} -r {ddns}:{relayOut}");

                    StartTcpBridge(idIn, internalHbbsPort, relayIn, webPort);
                });

                string pubKeyFile = Path.Combine(baseDir, "id_ed25519.pub");
                string pubKey = "";
                for (int i = 0; i < 12; i++)
                {
                    if (File.Exists(pubKeyFile))
                    {
                        pubKey = File.ReadAllText(pubKeyFile).Trim();
                        if (!string.IsNullOrEmpty(pubKey)) break;
                    }
                    await Task.Delay(350);
                }

                txtPubKey.Text = string.IsNullOrEmpty(pubKey) ? "Generating..." : pubKey;

                string rustDeskImport = string.IsNullOrEmpty(pubKey)
                    ? "-"
                    : GenerateRustDeskConfigString(ddns, idOut, relayOut, pubKey);

                txtClientConfig.Text =
                    $"ID Server    : {ddns}:{idOut}  (LAN: :{idIn})\r\n" +
                    $"Relay Server : {ddns}:{relayOut}  (LAN: :{relayIn})\r\n" +
                    $"Public Key   : {pubKey}\r\n" +
                    $"RustDesk Str : {rustDeskImport}";

                if (enableWeb)
                {
                    StartWebConsoleServer(webPort, ddns, idIn, idOut, relayIn, relayOut, pubKey);
                    txtOpenWebTop.Text = $"Web Console :{webPort}";
                    lblWebUrlSidebar.Text = $"http://localhost:{webPort}";
                }

                _serverStartTime = DateTime.Now;
                _isRunning = true;
                txtBtnToggle.Text = isTH ? "หยุดการทำงาน Server (Stop)" : "Stop Server Processes";
                iconToggle.Data = (Geometry)FindResource("IconStop");
                btnToggle.Background = BrushRed;
                dotStatus.Fill = BrushGreen;
                txtHeaderStatus.Text = "Online";
                txtHeaderStatus.Foreground = BrushGreen;
                lblStatus.Text = isTH
                    ? $"ออนไลน์ (ID :{idIn} [UDP+TCP] | Relay :{relayIn} | Web Console :http://localhost:{webPort})"
                    : $"Online (ID :{idIn} [UDP+TCP] | Relay :{relayIn} | Web Console :http://localhost:{webPort})";
                lblStatus.Foreground = BrushGreen;

                AddServerLog($"เปิดระบบสำเร็จ! ID Server :{idIn} (UDP+TCP), Relay :{relayIn}, Web Console :{webPort}");
            }
            catch (Exception ex)
            {
                StopServerProcesses();
                string errMsg = isTH
                    ? $"ไม่สามารถเปิดระบบ Server ได้: {ex.Message}"
                    : $"Failed to start server: {ex.Message}";
                SetStoppedUiState(errMsg);
                lblStatus.Foreground = BrushRed;
                AddServerLog($"[ข้อผิดพลาด] {ex.Message}");
                MessageBox.Show(errMsg, "TH_DESK Server", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                _isBusy = false;
                btnToggle.IsEnabled = true;
            }
        }

        private static int PickInternalHbbsPort(int idIn, int relayIn, int webPort)
        {
            int candidate = (idIn < 50000) ? (idIn + 10000) : (idIn - 10000);
            while (candidate == idIn || candidate == relayIn || candidate == webPort ||
                   candidate - 1 == relayIn || candidate - 1 == webPort ||
                   candidate + 2 == relayIn || candidate + 2 == webPort ||
                   candidate < 1024 || candidate > 65530)
            {
                candidate = (candidate + 100) % 60000 + 2000;
            }
            return candidate;
        }

        // ==================== 8. UDP Direct + TCP Bridge + NAT Test Forwarder ====================
        private void StartTcpBridge(int publicPort, int internalHbbsPort, int relayIn, int webPort)
        {
            _bridgeCts = new CancellationTokenSource();
            var token = _bridgeCts.Token;

            _tcpBridgeListener = new TcpListener(IPAddress.Any, publicPort);
            _tcpBridgeListener.Start();

            // TCP Rendezvous listener (supports both standard RustDesk TCP and TH_DESK 0xFE Bridge)
            Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        var client = await _tcpBridgeListener.AcceptTcpClientAsync(token);
                        _ = HandleBridgeClientAsync(client, internalHbbsPort, token);
                    }
                    catch { break; }
                }
            }, token);

            // Optional NAT Type Test TCP forwarder (publicPort - 1 -> internalHbbsPort - 1) for official RustDesk clients
            int natPublicPort = publicPort - 1;
            int natInternalPort = internalHbbsPort - 1;
            if (natPublicPort > 1024 && natPublicPort != relayIn && natPublicPort != webPort)
            {
                try
                {
                    _natTestListener = new TcpListener(IPAddress.Any, natPublicPort);
                    _natTestListener.Start();
                    Task.Run(async () =>
                    {
                        while (!token.IsCancellationRequested)
                        {
                            try
                            {
                                var client = await _natTestListener.AcceptTcpClientAsync(token);
                                _ = ProxyRawTcpAsync(client, natInternalPort, token);
                            }
                            catch { break; }
                        }
                    }, token);
                }
                catch (Exception ex)
                {
                    AddServerLog($"[Info] ไม่สามารถเปิดพอร์ต NAT Test :{natPublicPort} ({ex.Message}) — ทำงานต่อได้ปกติ");
                }
            }

            // Standard UDP listener (forwards to hbbs + extracts Peer IDs + cleans idle sockets)
            Task.Run(async () =>
            {
                using var udpListener = new UdpClient(publicPort);
                try
                {
                    // Prevent Windows WSAECONNRESET (10054) on ICMP Port Unreachable
                    const int SIO_UDP_CONNRESET = -1744830452;
                    udpListener.Client.IOControl(SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
                }
                catch { }

                var clientMap = new ConcurrentDictionary<IPEndPoint, UdpRelaySession>();

                // Periodic idle UDP relay session cleanup (prevents socket leaks)
                _ = Task.Run(async () =>
                {
                    try
                    {
                        while (!token.IsCancellationRequested)
                        {
                            await Task.Delay(TimeSpan.FromSeconds(60), token);
                            DateTime cutoff = DateTime.UtcNow.AddMinutes(-5);
                            foreach (var kv in clientMap.ToArray())
                            {
                                if (kv.Value.LastActivityUtc < cutoff && clientMap.TryRemove(kv.Key, out var stale))
                                {
                                    stale.Dispose();
                                }
                            }
                        }
                    }
                    catch { }
                }, token);

                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        try
                        {
                            var received = await udpListener.ReceiveAsync(token);
                            var senderEp = received.RemoteEndPoint;
                            Interlocked.Add(ref _totalBytesRouted, received.Buffer.Length);
                            InspectPacketForPeerId(received.Buffer, senderEp.Address.ToString(), "UDP Direct (Standard)");

                            var session = clientMap.GetOrAdd(senderEp, ep =>
                            {
                                var u = new UdpClient();
                                try
                                {
                                    const int SIO_UDP_CONNRESET = -1744830452;
                                    u.Client.IOControl(SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
                                }
                                catch { }

                                u.Connect("127.0.0.1", internalHbbsPort);
                                var newSession = new UdpRelaySession(u);

                                _ = Task.Run(async () =>
                                {
                                    try
                                    {
                                        while (!token.IsCancellationRequested)
                                        {
                                            var resp = await u.ReceiveAsync(token);
                                            newSession.LastActivityUtc = DateTime.UtcNow;
                                            Interlocked.Add(ref _totalBytesRouted, resp.Buffer.Length);
                                            await udpListener.SendAsync(resp.Buffer, resp.Buffer.Length, ep);
                                        }
                                    }
                                    catch
                                    {
                                        if (clientMap.TryRemove(ep, out var removed))
                                            removed.Dispose();
                                    }
                                }, token);

                                return newSession;
                            });

                            session.LastActivityUtc = DateTime.UtcNow;
                            await session.Client.SendAsync(received.Buffer, received.Buffer.Length);
                        }
                        catch (OperationCanceledException) { break; }
                        catch
                        {
                            if (token.IsCancellationRequested) break;
                        }
                    }
                }
                finally
                {
                    foreach (var kv in clientMap)
                    {
                        kv.Value.Dispose();
                    }
                    clientMap.Clear();
                }
            }, token);
        }

        private async Task ProxyRawTcpAsync(TcpClient client, int targetLocalPort, CancellationToken token)
        {
            try
            {
                using (client)
                {
                    client.NoDelay = true;
                    using var target = new TcpClient { NoDelay = true };
                    await target.ConnectAsync("127.0.0.1", targetLocalPort, token);

                    using var s1 = client.GetStream();
                    using var s2 = target.GetStream();
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token);

                    var t1 = CopyStreamCountedAsync(s1, s2, linkedCts.Token);
                    var t2 = CopyStreamCountedAsync(s2, s1, linkedCts.Token);
                    await Task.WhenAny(t1, t2);
                    linkedCts.Cancel();
                }
            }
            catch { }
        }

        private async Task HandleBridgeClientAsync(TcpClient client, int internalHbbsPort, CancellationToken token)
        {
            Interlocked.Increment(ref _activeTcpTunnels);
            string remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "Unknown";

            try
            {
                using (client)
                {
                    client.NoDelay = true;
                    using var stream = client.GetStream();

                    byte[] firstByte = new byte[1];
                    int r = await stream.ReadAsync(firstByte, 0, 1, token);
                    if (r == 0) return;

                    if (firstByte[0] == 0xFE)
                    {
                        using var udp = new UdpClient();
                        udp.Connect("127.0.0.1", internalHbbsPort);
                        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                        var ct = linkedCts.Token;

                        var udpToTcp = Task.Run(async () =>
                        {
                            try
                            {
                                while (!ct.IsCancellationRequested)
                                {
                                    var res = await udp.ReceiveAsync(ct);
                                    Interlocked.Add(ref _totalBytesRouted, res.Buffer.Length);
                                    byte[] lenBuf = BitConverter.GetBytes((ushort)res.Buffer.Length);
                                    await stream.WriteAsync(lenBuf, 0, 2, ct);
                                    await stream.WriteAsync(res.Buffer, 0, res.Buffer.Length, ct);
                                    await stream.FlushAsync(ct);
                                }
                            }
                            catch { }
                        }, ct);

                        byte[] lenBytes = new byte[2];
                        while (!ct.IsCancellationRequested)
                        {
                            if (!await ReadExactAsync(stream, lenBytes, 2, ct)) break;
                            int packetLen = BitConverter.ToUInt16(lenBytes, 0);
                            if (packetLen <= 0 || packetLen > 65500) break;

                            byte[] payload = new byte[packetLen];
                            if (!await ReadExactAsync(stream, payload, packetLen, ct)) break;

                            Interlocked.Add(ref _totalBytesRouted, packetLen);
                            InspectPacketForPeerId(payload, remoteIp, "TCP Bridge (0xFE)");

                            await udp.SendAsync(payload, packetLen);
                        }

                        linkedCts.Cancel();
                        try { await udpToTcp; } catch { }
                    }
                    else
                    {
                        using var hbbsTcp = new TcpClient { NoDelay = true };
                        await hbbsTcp.ConnectAsync("127.0.0.1", internalHbbsPort, token);
                        using var hbbsStream = hbbsTcp.GetStream();

                        await hbbsStream.WriteAsync(firstByte, 0, 1, token);
                        Interlocked.Add(ref _totalBytesRouted, 1);

                        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                        var t1 = CopyStreamCountedAsync(stream, hbbsStream, linkedCts.Token);
                        var t2 = CopyStreamCountedAsync(hbbsStream, stream, linkedCts.Token);
                        await Task.WhenAny(t1, t2);
                        linkedCts.Cancel();
                    }
                }
            }
            catch { }
            finally
            {
                Interlocked.Decrement(ref _activeTcpTunnels);
            }
        }

        private async Task CopyStreamCountedAsync(NetworkStream src, NetworkStream dst, CancellationToken token)
        {
            byte[] buffer = new byte[8192];
            try
            {
                while (!token.IsCancellationRequested)
                {
                    int read = await src.ReadAsync(buffer, 0, buffer.Length, token);
                    if (read <= 0) break;
                    Interlocked.Add(ref _totalBytesRouted, read);
                    await dst.WriteAsync(buffer, 0, read, token);
                }
            }
            catch { }
        }

        private void InspectPacketForPeerId(byte[] payload, string ip, string mode)
        {
            try
            {
                string ascii = Encoding.ASCII.GetString(payload);
                var match = Regex.Match(ascii, @"\b([1-9][0-9]{7,10})\b");
                if (match.Success)
                {
                    string peerId = match.Groups[1].Value;
                    bool isNew = !_peers.ContainsKey(peerId);

                    _peers.AddOrUpdate(peerId,
                        id => new PeerSessionInfo
                        {
                            PeerId = id,
                            IpAddress = ip,
                            Mode = mode,
                            FirstSeen = DateTime.Now,
                            LastSeen = DateTime.Now,
                            BytesTransferred = payload.Length
                        },
                        (id, existing) =>
                        {
                            existing.IpAddress = ip;
                            existing.Mode = mode;
                            existing.LastSeen = DateTime.Now;
                            existing.BytesTransferred += payload.Length;
                            return existing;
                        });

                    if (isNew)
                    {
                        AddServerLog($"เครื่องลูกข่าย ID: {peerId} เชื่อมต่อออนไลน์เข้ามาจาก IP: {ip} ({mode})");
                    }
                }
            }
            catch { }
        }

        private async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, int count, CancellationToken token)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = await stream.ReadAsync(buffer, offset, count - offset, token);
                if (read == 0) return false;
                offset += read;
            }
            return true;
        }

        // ==================== 9. Built-in Web Console Server (SVG UI + RustDesk Export) ====================
        private void StartWebConsoleServer(int webPort, string ddns, int idIn, int idOut, int relayIn, int relayOut, string pubKey)
        {
            if (_bridgeCts == null) return;
            var token = _bridgeCts.Token;

            try
            {
                _webConsoleListener = new TcpListener(IPAddress.Any, webPort);
                _webConsoleListener.Start();

                Task.Run(async () =>
                {
                    while (!token.IsCancellationRequested)
                    {
                        try
                        {
                            var client = await _webConsoleListener.AcceptTcpClientAsync(token);
                            _ = HandleWebHttpRequestAsync(client, ddns, idIn, idOut, relayIn, relayOut, pubKey, token);
                        }
                        catch { break; }
                    }
                }, token);
            }
            catch (Exception ex)
            {
                AddServerLog($"[คำเตือน] ไม่สามารถเปิดพอร์ต Web Console :{webPort} ได้ ({ex.Message})");
            }
        }

        private async Task HandleWebHttpRequestAsync(TcpClient client, string ddns, int idIn, int idOut, int relayIn, int relayOut, string pubKey, CancellationToken token)
        {
            using (client)
            {
                try
                {
                    using var stream = client.GetStream();
                    byte[] buf = new byte[4096];
                    int read = await stream.ReadAsync(buf, 0, buf.Length, token);
                    if (read <= 0) return;

                    string req = Encoding.UTF8.GetString(buf, 0, read);
                    string firstLine = req.Split('\r', '\n')[0];
                    string path = "/";
                    var parts = firstLine.Split(' ');
                    if (parts.Length >= 2) path = parts[1];

                    string rustDeskStr = string.IsNullOrEmpty(pubKey)
                        ? ""
                        : GenerateRustDeskConfigString(ddns, idOut, relayOut, pubKey);

                    if (path.StartsWith("/api/status", StringComparison.OrdinalIgnoreCase))
                    {
                        TimeSpan up = _isRunning ? (DateTime.Now - _serverStartTime) : TimeSpan.Zero;
                        var peerList = _peers.Values
                            .OrderByDescending(p => p.IsOnline)
                            .ThenByDescending(p => p.LastSeen)
                            .Select(p => new
                            {
                                id = p.PeerId,
                                ip = p.IpAddress,
                                mode = p.Mode,
                                online = p.IsOnline,
                                lastSeen = p.LastSeen.ToString("HH:mm:ss"),
                                ago = $"{Math.Max(0, (int)(DateTime.Now - p.LastSeen).TotalSeconds)}s ago",
                                traffic = FormatBytes(p.BytesTransferred)
                            }).ToList();

                        var payload = new
                        {
                            online = _isRunning,
                            ddns = $"{ddns}:{idOut}",
                            relay = $"{ddns}:{relayOut}",
                            pubKey = pubKey,
                            rustdeskConfig = rustDeskStr,
                            uptime = $"{(int)up.TotalHours:D2}:{up.Minutes:D2}:{up.Seconds:D2}",
                            onlinePeers = _peers.Values.Count(p => p.IsOnline),
                            totalPeers = _peers.Count,
                            activeTunnels = Math.Max(0, Volatile.Read(ref _activeTcpTunnels)),
                            totalTraffic = FormatBytes(Interlocked.Read(ref _totalBytesRouted)),
                            peers = peerList,
                            logs = _eventLogs.Reverse().Take(30).ToList()
                        };

                        string json = JsonSerializer.Serialize(payload, CompactJsonOptions);
                        await SendHttpResponseAsync(stream, "200 OK", "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json), token);
                    }
                    else if (path.StartsWith("/download-bat", StringComparison.OrdinalIgnoreCase))
                    {
                        string bat = GenerateClientBatScript(ddns, idOut, relayOut, pubKey);
                        byte[] data = new UTF8Encoding(false).GetBytes(bat);
                        await SendFileDownloadAsync(stream, "Setup_TH_DESK_RustDesk_Client.bat", data, token);
                    }
                    else if (path.StartsWith("/download-toml", StringComparison.OrdinalIgnoreCase))
                    {
                        string toml = GenerateClientToml(ddns, idOut, relayOut, pubKey);
                        byte[] data = new UTF8Encoding(false).GetBytes(toml);
                        await SendFileDownloadAsync(stream, "RustDesk2.toml", data, token);
                    }
                    else
                    {
                        string html = GetWebDashboardHtml();
                        await SendHttpResponseAsync(stream, "200 OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html), token);
                    }
                }
                catch { }
            }
        }

        private async Task SendFileDownloadAsync(NetworkStream stream, string fileName, byte[] data, CancellationToken token)
        {
            string header =
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: application/octet-stream\r\n" +
                $"Content-Disposition: attachment; filename=\"{fileName}\"\r\n" +
                $"Content-Length: {data.Length}\r\n" +
                "Cache-Control: no-cache\r\n" +
                "Connection: close\r\n\r\n";
            byte[] hBytes = Encoding.UTF8.GetBytes(header);
            await stream.WriteAsync(hBytes, 0, hBytes.Length, token);
            await stream.WriteAsync(data, 0, data.Length, token);
            await stream.FlushAsync(token);
        }

        private async Task SendHttpResponseAsync(NetworkStream stream, string status, string contentType, byte[] body, CancellationToken token)
        {
            string header =
                $"HTTP/1.1 {status}\r\n" +
                $"Content-Type: {contentType}\r\n" +
                $"Content-Length: {body.Length}\r\n" +
                "Cache-Control: no-cache\r\n" +
                "Connection: close\r\n\r\n";
            byte[] headerBytes = Encoding.UTF8.GetBytes(header);
            await stream.WriteAsync(headerBytes, 0, headerBytes.Length, token);
            await stream.WriteAsync(body, 0, body.Length, token);
            await stream.FlushAsync(token);
        }

        private string GetWebDashboardHtml()
        {
            return @"<!DOCTYPE html>
<html lang='th'>
<head>
<meta charset='utf-8'>
<meta name='viewport' content='width=device-width, initial-scale=1'>
<title>TH_DESK Server — Web Console</title>
<link rel='icon' type='image/svg+xml' href=""data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 24 24' fill='none' stroke='%2338BDF8' stroke-width='2' stroke-linecap='round' stroke-linejoin='round'%3E%3Crect x='2' y='4' width='20' height='7' rx='2'/%3E%3Crect x='2' y='13' width='20' height='7' rx='2'/%3E%3Cline x1='6' y1='7.5' x2='6.01' y2='7.5'/%3E%3Cline x1='6' y1='16.5' x2='6.01' y2='16.5'/%3E%3C/svg%3E"">
<style>
  :root { --bg:#0B0E14; --card:#141926; --border:#222B3E; --blue:#0071FF; --cyan:#38BDF8; --green:#10B981; --purple:#A78BFA; --red:#EF4444; --text:#F8FAFC; --muted:#94A3B8; }
  * { box-sizing:border-box; font-family:'Segoe UI',system-ui,-apple-system,sans-serif; }
  body { margin:0; background:var(--bg); color:var(--text); padding:24px; }
  .container { max-width:1120px; margin:0 auto; }
  .header { display:flex; justify-content:space-between; align-items:center; background:var(--card); border:1px solid var(--border); padding:16px 22px; border-radius:14px; margin-bottom:20px; flex-wrap:wrap; gap:12px; }
  .brand { display:flex; align-items:center; gap:12px; }
  .logo { width:40px; height:40px; border-radius:10px; background:var(--blue); display:flex; align-items:center; justify-content:center; color:#fff; }
  .badge { display:inline-flex; align-items:center; gap:7px; background:#102A25; color:var(--green); border:1px solid var(--green); padding:6px 14px; border-radius:20px; font-size:13px; font-weight:700; }
  .badge.offline { background:#1F1620; color:var(--red); border-color:var(--red); }
  .dot { width:8px; height:8px; border-radius:50%; background:currentColor; display:inline-block; }
  .grid-4 { display:grid; grid-template-columns:repeat(auto-fit,minmax(220px,1fr)); gap:14px; margin-bottom:20px; }
  .card { background:var(--card); border:1px solid var(--border); border-radius:12px; padding:18px; }
  .card-title { display:flex; align-items:center; gap:8px; font-weight:700; font-size:15px; }
  .stat-label { display:flex; align-items:center; gap:7px; color:var(--muted); font-size:13px; }
  .stat-val { font-size:28px; font-weight:700; margin-top:8px; }
  .actions { display:flex; gap:8px; align-items:center; flex-wrap:wrap; }
  .btn { background:var(--blue); color:#fff; border:none; padding:9px 15px; border-radius:8px; font-weight:600; cursor:pointer; text-decoration:none; display:inline-flex; align-items:center; gap:7px; font-size:13px; transition:opacity .15s; }
  .btn:hover { opacity:0.88; }
  .btn-secondary { background:#1E293B; color:var(--cyan); border:1px solid #2A3B55; }
  .icon { width:16px; height:16px; stroke:currentColor; stroke-width:2; fill:none; stroke-linecap:round; stroke-linejoin:round; flex-shrink:0; }
  table { width:100%; border-collapse:collapse; margin-top:12px; }
  th, td { text-align:left; padding:12px; border-bottom:1px solid var(--border); font-size:13.5px; }
  th { color:var(--cyan); background:#10141F; }
  .pill-on { color:var(--green); font-weight:700; display:inline-flex; align-items:center; gap:7px; }
  .pill-off { color:var(--muted); display:inline-flex; align-items:center; gap:7px; }
  .log-box { background:#080A0F; border:1px solid var(--border); border-radius:10px; padding:14px; font-family:Consolas,monospace; font-size:12px; color:var(--muted); height:200px; overflow-y:auto; white-space:pre-wrap; margin-top:10px; }
  .cfg-box { background:#0C0F17; border:1px solid var(--border); padding:12px; border-radius:8px; font-family:Consolas,monospace; font-size:12.5px; color:var(--cyan); word-break:break-all; margin:10px 0 0 0; white-space:pre-wrap; }
  .import-row { display:flex; gap:10px; align-items:stretch; margin-top:10px; flex-wrap:wrap; }
  .import-box { flex:1; min-width:240px; background:#0C0F17; border:1px solid var(--border); padding:10px 12px; border-radius:8px; font-family:Consolas,monospace; font-size:12px; color:#E2E8F0; word-break:break-all; }
</style>
</head>
<body>
<div class='container'>
  <div class='header'>
    <div class='brand'>
      <div class='logo'>
        <svg class='icon' style='width:22px;height:22px;' viewBox='0 0 24 24'><rect x='2' y='4' width='20' height='7' rx='2'/><rect x='2' y='13' width='20' height='7' rx='2'/><line x1='6' y1='7.5' x2='6.01' y2='7.5'/><line x1='6' y1='16.5' x2='6.01' y2='16.5'/></svg>
      </div>
      <div>
        <div style='font-size:18px;font-weight:700;'>TH_DESK SERVER <span style='color:var(--cyan);font-size:13px;'>WEB CONSOLE</span></div>
        <div style='color:var(--muted);font-size:12px;'>Real-time Dashboard — รองรับการเชื่อมต่อและ Export สำหรับ TH_DESK และ RustDesk</div>
      </div>
    </div>
    <div class='actions'>
      <a class='btn' href='/download-bat'>
        <svg class='icon' viewBox='0 0 24 24'><path d='M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4'/><polyline points='7 10 12 15 17 10'/><line x1='12' y1='15' x2='12' y2='3'/></svg>
        ดาวน์โหลด Setup (.BAT)
      </a>
      <a class='btn btn-secondary' href='/download-toml'>
        <svg class='icon' viewBox='0 0 24 24'><path d='M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8z'/><polyline points='14 2 14 8 20 8'/></svg>
        RustDesk2.toml
      </a>
      <span id='statusBadge' class='badge'><span class='dot'></span><span>Online</span></span>
    </div>
  </div>

  <div class='grid-4'>
    <div class='card'>
      <div class='stat-label' style='color:var(--green)'>
        <svg class='icon' viewBox='0 0 24 24'><rect x='2' y='4' width='20' height='13' rx='2'/><line x1='8' y1='21' x2='16' y2='21'/><line x1='12' y1='17' x2='12' y2='21'/><polyline points='9 10.5 11 12.5 15 8.5'/></svg>
        <span style='color:var(--muted)'>เครื่องที่ออนไลน์ (Online Peers)</span>
      </div>
      <div id='stOnline' class='stat-val' style='color:var(--green)'>0</div>
    </div>
    <div class='card'>
      <div class='stat-label' style='color:var(--cyan)'>
        <svg class='icon' viewBox='0 0 24 24'><polyline points='22 12 18 12 15 21 9 3 6 12 2 12'/></svg>
        <span style='color:var(--muted)'>ท่อที่กำลังเชื่อมอยู่</span>
      </div>
      <div id='stTunnels' class='stat-val' style='color:var(--cyan)'>0</div>
    </div>
    <div class='card'>
      <div class='stat-label' style='color:var(--purple)'>
        <svg class='icon' viewBox='0 0 24 24'><line x1='18' y1='20' x2='18' y2='10'/><line x1='12' y1='20' x2='12' y2='4'/><line x1='6' y1='20' x2='6' y2='14'/><line x1='3' y1='20' x2='21' y2='20'/></svg>
        <span style='color:var(--muted)'>ปริมาณข้อมูลสะสม (Traffic)</span>
      </div>
      <div id='stTraffic' class='stat-val' style='color:var(--purple)'>0 B</div>
    </div>
    <div class='card'>
      <div class='stat-label'>
        <svg class='icon' viewBox='0 0 24 24'><circle cx='12' cy='12' r='10'/><polyline points='12 6 12 12 16 14'/></svg>
        <span>เวลาเปิดเซิร์ฟเวอร์ (Uptime)</span>
      </div>
      <div id='stUptime' class='stat-val'>00:00:00</div>
    </div>
  </div>

  <div class='card' style='margin-bottom:20px;'>
    <div class='card-title' style='color:var(--cyan);'>
      <svg class='icon' viewBox='0 0 24 24'><circle cx='7.5' cy='16.5' r='5.5'/><line x1='11.4' y1='12.6' x2='21' y2='3'/><line x1='18' y1='6' x2='21' y2='9'/><line x1='15' y1='9' x2='17.5' y2='11.5'/></svg>
      <span>ข้อมูลสำหรับเชื่อมต่อเซิร์ฟเวอร์ (TH_DESK &amp; RustDesk Endpoint)</span>
    </div>
    <div id='cfgInfo' class='cfg-box'>Loading...</div>
    <div style='color:var(--muted);font-size:12px;margin-top:12px;'>RustDesk Import Server Config String (คัดลอกไปกด Import Server Config ในแอป RustDesk Desktop / Mobile ได้ทันที)</div>
    <div class='import-row'>
      <div id='rdImportBox' class='import-box'>Loading...</div>
      <button id='btnCopyImport' class='btn btn-secondary' onclick='copyImportString()'>
        <svg class='icon' viewBox='0 0 24 24'><rect x='8' y='8' width='14' height='14' rx='2'/><path d='M4 16a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h10a2 2 0 0 1 2 2'/></svg>
        <span id='copyImportLabel'>คัดลอก RustDesk Config</span>
      </button>
    </div>
  </div>

  <div class='card' style='margin-bottom:20px;'>
    <div class='card-title'>
      <svg class='icon' style='color:var(--cyan)' viewBox='0 0 24 24'><path d='M4.9 19.1C1 15.2 1 8.8 4.9 4.9'/><path d='M7.8 16.2c-2.3-2.3-2.3-6.1 0-8.5'/><circle cx='12' cy='12' r='2'/><path d='M16.2 7.8c2.3 2.3 2.3 6.1 0 8.5'/><path d='M19.1 4.9C23 8.8 23 15.2 19.1 19.1'/></svg>
      <span>รายการเครื่องลูกข่ายที่เชื่อมต่อเข้ามา (Connected Client Peers)</span>
    </div>
    <table>
      <thead><tr><th>สถานะ</th><th>หมายเลข ID (Peer ID)</th><th>IP Address</th><th>โหมดการเชื่อมต่อ</th><th>รับส่งข้อมูล</th><th>อัปเดตล่าสุด</th></tr></thead>
      <tbody id='peerTable'><tr><td colspan='6' style='color:var(--muted);text-align:center;'>กำลังรอเครื่องลูกข่ายเชื่อมต่อเข้ามา...</td></tr></tbody>
    </table>
  </div>

  <div class='card'>
    <div class='card-title' style='color:var(--cyan);'>
      <svg class='icon' viewBox='0 0 24 24'><polyline points='4 17 10 11 4 5'/><line x1='12' y1='19' x2='20' y2='19'/></svg>
      <span>บันทึกเหตุการณ์เซิร์ฟเวอร์ล่าสุด (Live Event Logs)</span>
    </div>
    <div id='logBox' class='log-box'>Loading...</div>
  </div>
</div>

<script>
let lastRustDeskConfig = '';
function esc(s) {
  return String(s ?? '').replace(/[&<>'""]/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;',""'"":'&#39;','""':'&quot;'}[c]));
}
async function copyImportString() {
  if (!lastRustDeskConfig) return;
  try {
    await navigator.clipboard.writeText(lastRustDeskConfig);
  } catch {
    const ta = document.createElement('textarea');
    ta.value = lastRustDeskConfig;
    document.body.appendChild(ta);
    ta.select();
    document.execCommand('copy');
    ta.remove();
  }
  const lbl = document.getElementById('copyImportLabel');
  lbl.innerText = 'คัดลอกแล้ว!';
  setTimeout(() => lbl.innerText = 'คัดลอก RustDesk Config', 1800);
}
async function refreshData() {
  try {
    const r = await fetch('/api/status');
    const d = await r.json();
    const badge = document.getElementById('statusBadge');
    badge.className = d.online ? 'badge' : 'badge offline';
    badge.innerHTML = '<span class=""dot""></span><span>' + (d.online ? 'Online' : 'Offline') + '</span>';

    document.getElementById('stOnline').innerText = d.onlinePeers + ' / ' + d.totalPeers;
    document.getElementById('stTunnels').innerText = d.activeTunnels;
    document.getElementById('stTraffic').innerText = d.totalTraffic;
    document.getElementById('stUptime').innerText = d.uptime;
    document.getElementById('cfgInfo').innerText = 'ID Server: ' + d.ddns + '   |   Relay Server: ' + d.relay + '\nPublic Key: ' + d.pubKey;
    lastRustDeskConfig = d.rustdeskConfig || '';
    document.getElementById('rdImportBox').innerText = lastRustDeskConfig || '-';

    const tb = document.getElementById('peerTable');
    if (!d.peers || d.peers.length === 0) {
      tb.innerHTML = '<tr><td colspan=""6"" style=""color:#94A3B8;text-align:center;"">กำลังรอเครื่องลูกข่ายเชื่อมต่อเข้ามา...</td></tr>';
    } else {
      tb.innerHTML = d.peers.map(p => `<tr>
        <td><span class='${p.online ? ""pill-on"" : ""pill-off""}'><span class='dot'></span>${p.online ? ""Online"" : ""Offline""}</span></td>
        <td style='font-weight:bold;color:#38BDF8;font-size:15px;'>${esc(p.id)}</td>
        <td>${esc(p.ip)}</td>
        <td>${esc(p.mode)}</td>
        <td>${esc(p.traffic)}</td>
        <td>${esc(p.lastSeen)} (${esc(p.ago)})</td>
      </tr>`).join('');
    }
    document.getElementById('logBox').innerText = (d.logs || []).join('\n');
  } catch (e) {}
}
refreshData();
setInterval(refreshData, 1500);
</script>
</body>
</html>";
        }

        private void BtnOpenWeb_Click(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(txtWebPort.Text.Trim(), out int webPort)) webPort = 8080;
            if (!_isRunning)
            {
                MessageBox.Show(
                    _currentLang == "TH"
                        ? "กรุณากดปุ่ม 'เปิดระบบ Server' ก่อนเปิดหน้า Web Console ครับ"
                        : "Please start the server first before opening the Web Console.",
                    "TH_DESK Server", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            OpenUrl($"http://localhost:{webPort}");
        }

        private async void BtnCheckPort_Click(object sender, RoutedEventArgs e)
        {
            if (!ValidateInputs(out int idIn, out int idOut, out int relayIn, out int relayOut, out _))
                return;

            bool isTH = (_currentLang == "TH");
            string ddns = txtDdns.Text.Trim();
            btnCheckPort.IsEnabled = false;
            try
            {
                lblStatus.Text = isTH
                    ? $"กำลังตรวจสอบพอร์ต ID ({idOut}) และ Relay ({relayOut}) บน {ddns}..."
                    : $"Checking ID ({idOut}) and Relay ({relayOut}) on {ddns}...";
                lblStatus.Foreground = BrushAmber;

                bool localIdOk = await TestTcpPortAsync("127.0.0.1", idIn, 1200);
                bool localRelayOk = await TestTcpPortAsync("127.0.0.1", relayIn, 1200);

                bool extIdTcpOk = await TestTcpPortAsync(ddns, idOut, 2500);
                bool extRelayTcpOk = await TestTcpPortAsync(ddns, relayOut, 2500);

                if (!localIdOk || !localRelayOk)
                {
                    lblStatus.Text = isTH
                        ? $"พอร์ตในเครื่อง ({idIn}/{relayIn}) ยังไม่ทำงาน! กรุณากดปุ่ม 'เปิดระบบ Server' ก่อนครับ"
                        : $"Local ports ({idIn}/{relayIn}) are not listening. Please start the server first.";
                    lblStatus.Foreground = BrushRed;
                    return;
                }

                if (extIdTcpOk && extRelayTcpOk)
                {
                    lblStatus.Text = isTH
                        ? $"ผ่านทั้งหมด! พอร์ตทั้ง ID ({idOut}) และ Relay ({relayOut}) ทะลุเร้าเตอร์พร้อมใช้งาน 100%"
                        : $"Success! Both ID ({idOut}) and Relay ({relayOut}) ports are OPEN.";
                    lblStatus.Foreground = BrushGreen;
                    AddServerLog($"ทดสอบพอร์ตภายนอก {ddns}:{idOut} และ :{relayOut} -> ผ่าน 100%");
                }
                else
                {
                    string failMsg = isTH
                        ? $"พอร์ตในเครื่องทำงานแล้ว แต่พอร์ตนอกยังติด: ID({idOut})={(extIdTcpOk ? "ผ่าน" : "ไม่ผ่าน")}, Relay({relayOut})={(extRelayTcpOk ? "ผ่าน" : "ไม่ผ่าน")}"
                        : $"Local OK, External status: ID({idOut})={(extIdTcpOk ? "OPEN" : "CLOSED")}, Relay({relayOut})={(extRelayTcpOk ? "OPEN" : "CLOSED")}";
                    lblStatus.Text = failMsg;
                    lblStatus.Foreground = BrushAmber;
                    AddServerLog(failMsg);
                }
            }
            finally
            {
                btnCheckPort.IsEnabled = true;
            }
        }

        private async Task<bool> TestTcpPortAsync(string host, int port, int timeoutMs)
        {
            try
            {
                using var client = new TcpClient();
                using var cts = new CancellationTokenSource(timeoutMs);
                await client.ConnectAsync(host, port, cts.Token);
                return true;
            }
            catch { return false; }
        }

        // ==================== 10. Settings & About Actions ====================
        private void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
        {
            Process.Start("explorer.exe", AppDomain.CurrentDomain.BaseDirectory);
        }

        private void BtnResetKey_Click(object sender, RoutedEventArgs e)
        {
            bool isTH = (_currentLang == "TH");
            var confirm = MessageBox.Show(
                isTH ? "ต้องการลบไฟล์ Key เดิมเพื่อสร้างรหัส Public Key ใหม่ใช่หรือไม่?\n(เครื่องลูกข่ายจะต้องอัปเดต Key ใหม่ด้วย)"
                     : "Are you sure you want to delete and regenerate the Server KeyPair?\n(All clients will need the updated Public Key.)",
                "TH_DESK", MessageBoxButton.YesNo, MessageBoxImage.Question);

            if (confirm == MessageBoxResult.Yes)
            {
                StopServerProcesses();
                SetStoppedUiState(isTH
                    ? "ลบไฟล์ Key เดิมแล้ว กรุณากดเปิด Server เพื่อสร้าง Key ใหม่"
                    : "Old key deleted. Start the server to generate a new Public Key.");

                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                try { File.Delete(Path.Combine(baseDir, "id_ed25519")); } catch { }
                try { File.Delete(Path.Combine(baseDir, "id_ed25519.pub")); } catch { }
                txtPubKey.Text = "-";
                txtClientConfig.Text = "";
                AddServerLog("ลบไฟล์ Key เดิมแล้ว พร้อมสร้างใหม่เมื่อกดเปิด Server");
            }
        }

        private void BtnOpenMyGithub_Click(object sender, RoutedEventArgs e) => OpenUrl("https://github.com/kuromineko/TH_DESK");
        private void BtnOpenRustDesk_Click(object sender, RoutedEventArgs e) => OpenUrl("https://github.com/rustdesk/rustdesk");
        private void BtnOpenLicense_Click(object sender, RoutedEventArgs e) => OpenUrl("https://www.gnu.org/licenses/agpl-3.0.html");

        private void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }

        // ==================== 11. Save & Load Config (Backward Compatible) ====================
        private void SaveConfig()
        {
            try
            {
                static string B(bool? val) => val == true ? "1" : "0";
                string safeDdns = txtDdns.Text.Replace("|", "").Trim();
                string data = string.Join("|",
                    _currentLang,
                    safeDdns,
                    txtIdIn.Text.Trim(),
                    txtIdOut.Text.Trim(),
                    txtRelayIn.Text.Trim(),
                    txtRelayOut.Text.Trim(),
                    B(chkMinimizeToTray.IsChecked),
                    txtWebPort.Text.Trim(),
                    B(chkEnableWebConsole.IsChecked),
                    B(chkAutoRestartWatchdog.IsChecked),
                    B(chkAutoFirewall.IsChecked),
                    B(chkSaveConfig.IsChecked),
                    B(chkKillOnExit.IsChecked));
                File.WriteAllText(_configPath, data, new UTF8Encoding(false));
            }
            catch { }
        }

        private void LoadSavedConfig()
        {
            try
            {
                if (!File.Exists(_configPath)) return;
                string[] parts = File.ReadAllText(_configPath).Split('|');
                if (parts.Length >= 6)
                {
                    _currentLang = (parts[0] == "EN") ? "EN" : "TH";
                    txtDdns.Text = parts[1];
                    txtIdIn.Text = parts[2];
                    txtIdOut.Text = parts[3];
                    txtRelayIn.Text = parts[4];
                    txtRelayOut.Text = parts[5];
                }
                if (parts.Length >= 7) chkMinimizeToTray.IsChecked = (parts[6] == "1");
                if (parts.Length >= 8) txtWebPort.Text = parts[7];
                if (parts.Length >= 9) chkEnableWebConsole.IsChecked = (parts[8] == "1");
                if (parts.Length >= 10) chkAutoRestartWatchdog.IsChecked = (parts[9] == "1");
                if (parts.Length >= 11) chkAutoFirewall.IsChecked = (parts[10] == "1");
                if (parts.Length >= 12) chkSaveConfig.IsChecked = (parts[11] == "1");
                if (parts.Length >= 13) chkKillOnExit.IsChecked = (parts[12] == "1");

                if (int.TryParse(txtWebPort.Text.Trim(), out int savedWebPort))
                {
                    txtOpenWebTop.Text = $"Web Console :{savedWebPort}";
                    lblWebUrlSidebar.Text = $"http://localhost:{savedWebPort}";
                }
            }
            catch { }
        }

        // ==================== 12. Helper Functions & Window Events ====================
        private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left) this.DragMove();
        }

        private void BtnMinimize_Click(object sender, RoutedEventArgs e)
        {
            if (chkMinimizeToTray.IsChecked == true)
                MinimizeToSystemTray(showTip: true);
            else
                this.WindowState = WindowState.Minimized;
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            ExitApplication();
        }

        private void Window_Closing(object? sender, CancelEventArgs e)
        {
            if (!_isExiting)
            {
                CleanupBeforeExit();
            }
        }

        private void CleanupBeforeExit()
        {
            _isExiting = true;
            try { _telemetryTimer?.Stop(); } catch { }
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
            }
            if (chkKillOnExit.IsChecked == true)
                StopServerProcesses();

            SaveConfig();
        }

        private void ExitApplication()
        {
            CleanupBeforeExit();
            Application.Current.Shutdown();
        }

        private void BtnCopy_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(txtClientConfig.Text))
            {
                Clipboard.SetText(txtClientConfig.Text);
                lblStatus.Text = _currentLang == "TH"
                    ? "คัดลอกข้อมูลการตั้งค่าลง Clipboard เรียบร้อยแล้ว!"
                    : "Configuration copied to Clipboard!";
                lblStatus.Foreground = BrushCyan;
            }
        }

        private bool ValidateInputs(out int idIn, out int idOut, out int relayIn, out int relayOut, out int webPort)
        {
            idIn = idOut = relayIn = relayOut = 0;
            webPort = 8080;
            bool isTH = (_currentLang == "TH");

            string ddns = txtDdns.Text.Trim();
            if (string.IsNullOrWhiteSpace(ddns) || ddns.Any(char.IsWhiteSpace))
            {
                MessageBox.Show(
                    isTH ? "กรุณากรอกโดเมน DDNS หรือ Public IP ให้ถูกต้อง (ห้ามเว้นว่าง)"
                         : "Please enter a valid DDNS domain or Public IP (no spaces).",
                    "TH_DESK", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            bool validPorts = int.TryParse(txtIdIn.Text.Trim(), out idIn) && idIn >= 1 && idIn <= 65535 &&
                              int.TryParse(txtIdOut.Text.Trim(), out idOut) && idOut >= 1 && idOut <= 65535 &&
                              int.TryParse(txtRelayIn.Text.Trim(), out relayIn) && relayIn >= 1 && relayIn <= 65535 &&
                              int.TryParse(txtRelayOut.Text.Trim(), out relayOut) && relayOut >= 1 && relayOut <= 65535 &&
                              int.TryParse(txtWebPort.Text.Trim(), out webPort) && webPort >= 1 && webPort <= 65535;

            if (!validPorts)
            {
                MessageBox.Show(
                    isTH ? "หมายเลขพอร์ตต้องอยู่ระหว่าง 1 ถึง 65535 เท่านั้น"
                         : "Ports must be between 1 and 65535.",
                    "TH_DESK", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            bool enableWeb = (chkEnableWebConsole.IsChecked == true);
            if (idIn == relayIn || (enableWeb && (idIn == webPort || relayIn == webPort)))
            {
                MessageBox.Show(
                    isTH ? "พอร์ตในเครื่อง (ID IN / Relay IN / Web Port) ห้ามซ้ำกันครับ"
                         : "Local ports (ID IN, Relay IN, Web Port) must not overlap.",
                    "TH_DESK", MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }

            return true;
        }

        private void AllowProgramInFirewall(string ruleName, string exePath)
        {
            if (string.IsNullOrEmpty(exePath)) return;
            string cmd = $"/C netsh advfirewall firewall delete rule name=\"{ruleName}\" >nul 2>&1 & " +
                         $"netsh advfirewall firewall add rule name=\"{ruleName}\" dir=in action=allow program=\"{exePath}\" enable=yes >nul 2>&1";
            StartHiddenProcess("cmd.exe", cmd)?.WaitForExit();
        }

        private void OpenFirewall(string ruleName, int port, string proto)
        {
            string cmd = $"/C netsh advfirewall firewall delete rule name=\"{ruleName}\" >nul 2>&1 & " +
                         $"netsh advfirewall firewall add rule name=\"{ruleName}\" dir=in action=allow protocol={proto} localport={port} >nul 2>&1";
            StartHiddenProcess("cmd.exe", cmd)?.WaitForExit();
        }

        private Process? StartHiddenProcess(string exe, string args)
        {
            return Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory,
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }

        private void StopServerProcesses()
        {
            try { _bridgeCts?.Cancel(); } catch { }
            try { _bridgeCts?.Dispose(); } catch { }
            _bridgeCts = null;

            try { _tcpBridgeListener?.Stop(); } catch { }
            _tcpBridgeListener = null;

            try { _natTestListener?.Stop(); } catch { }
            _natTestListener = null;

            try { _webConsoleListener?.Stop(); } catch { }
            _webConsoleListener = null;

            try { if (_hbbsProc != null && !_hbbsProc.HasExited) _hbbsProc.Kill(); } catch { }
            try { _hbbsProc?.Dispose(); } catch { }
            _hbbsProc = null;

            try { if (_hbbrProc != null && !_hbbrProc.HasExited) _hbbrProc.Kill(); } catch { }
            try { _hbbrProc?.Dispose(); } catch { }
            _hbbrProc = null;

            foreach (var p in Process.GetProcessesByName("hbbs"))
            {
                try { p.Kill(); p.WaitForExit(1000); p.Dispose(); } catch { }
            }
            foreach (var p in Process.GetProcessesByName("hbbr"))
            {
                try { p.Kill(); p.WaitForExit(1000); p.Dispose(); } catch { }
            }
        }
    }
}
