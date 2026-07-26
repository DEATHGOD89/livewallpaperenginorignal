using System;
using System.IO;
using System.Drawing;
using System.Windows.Forms;
using System.Text.Json;

namespace LiveWallpaper.Host
{
    static class Program
    {
        private static NotifyIcon _trayIcon;
        private static ContextMenuStrip _trayMenu;
        private static WallpaperEngine _engine;
        private static string _logFile;
        private static string _configFile;
        private static string _videoFile;
        private static ToolStripMenuItem _toggleItem;
        private static Mutex _appMutex;

        class AppConfig
        {
            public string VideoFile { get; set; } = "";
            public bool EcoMode { get; set; } = false;
            public bool PauseOnBattery { get; set; } = true;
        }

        private static ToolStripMenuItem _ecoItem;
        private static ToolStripMenuItem _batteryItem;

        static AppConfig LoadConfig()
        {
            try
            {
                if (File.Exists(_configFile))
                {
                    string json = File.ReadAllText(_configFile);
                    return JsonSerializer.Deserialize<AppConfig>(json) ?? new AppConfig();
                }
            }
            catch { }
            return new AppConfig();
        }

        static void SaveConfig()
        {
            try
            {
                var config = new AppConfig
                {
                    VideoFile = _videoFile ?? "",
                    EcoMode = _ecoItem?.Checked ?? false,
                    PauseOnBattery = _batteryItem?.Checked ?? true,
                };
                string json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(_configFile, json);
            }
            catch { }
        }

        static bool ValidateFFmpegDlls()
        {
            string[] dlls = { "avcodec-62.dll", "avutil-60.dll", "avformat-62.dll", "swscale-9.dll" };
            foreach (var dll in dlls)
            {
                if (!File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, dll)))
                {
                    try { File.AppendAllText(_logFile, $"{DateTime.Now:HH:mm:ss} Missing FFmpeg DLL: {dll}\n"); } catch { }
                    return false;
                }
            }
            return true;
        }

        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string appData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LiveWallpaper");
            Directory.CreateDirectory(appData);

            bool createdNew;
            _appMutex = new Mutex(true, "LiveWallpaperEngine_SingleInstance_Mutex", out createdNew);

            if (!createdNew)
            {
                if (args.Length > 0 && File.Exists(args[0]))
                {
                    try { File.WriteAllText(Path.Combine(appData, "new_wallpaper.txt"), args[0]); } catch { }
                }
                return;
            }

            _logFile = Path.Combine(appData, "log.txt");
            _configFile = Path.Combine(appData, "config.json");

            // Rotate the log so it can never grow unbounded (it previously grew
            // forever — "Frame N" lines alone add up over months).
            try
            {
                var logInfo = new FileInfo(_logFile);
                if (logInfo.Exists && logInfo.Length > 5_000_000)
                {
                    File.Copy(_logFile, Path.Combine(appData, "log.old.txt"), true);
                    File.Delete(_logFile);
                }
            }
            catch { }

            if (!ValidateFFmpegDlls())
            {
                MessageBox.Show("Missing FFmpeg DLLs. Reinstall the application.", "Live Wallpaper - Fatal Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            _engine = new WallpaperEngine(_logFile);
            _engine.Stopped += OnEngineStopped;
            _engine.Crashed += OnEngineCrashed;

            AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
            {
                string msg = $"FATAL: {args.ExceptionObject}";
                try { File.AppendAllText(_logFile, $"{DateTime.Now:HH:mm:ss} {msg}\n"); } catch { }
                try { MessageBox.Show(msg, "Live Wallpaper - Fatal Error", MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
            };

            try { File.AppendAllText(_logFile, $"{DateTime.Now:HH:mm:ss} === Live Wallpaper started ===\n"); } catch { }

            _trayIcon = new NotifyIcon();
            _trayMenu = new ContextMenuStrip();

            _toggleItem = new ToolStripMenuItem("Start Wallpaper");
            _toggleItem.Click += OnToggle;

            var changeItem = new ToolStripMenuItem("Change Wallpaper...");
            changeItem.Click += OnChange;

            var autoStartItem = new ToolStripMenuItem("Start with Windows");
            autoStartItem.CheckOnClick = true;
            autoStartItem.Checked = IsAutoStartEnabled();
            autoStartItem.Click += OnAutoStartToggle;

            _ecoItem = new ToolStripMenuItem("Eco Mode (half frame rate)");
            _ecoItem.CheckOnClick = true;
            _ecoItem.Click += (s, e) => { _engine.EcoMode = _ecoItem.Checked; SaveConfig(); };

            _batteryItem = new ToolStripMenuItem("Pause on Battery");
            _batteryItem.CheckOnClick = true;
            _batteryItem.Click += (s, e) => { _engine.PauseOnBattery = _batteryItem.Checked; SaveConfig(); };

            var exitItem = new ToolStripMenuItem("Exit");
            exitItem.Click += OnExit;

            _trayMenu.Items.Add(_toggleItem);
            _trayMenu.Items.Add(changeItem);
            _trayMenu.Items.Add(autoStartItem);
            _trayMenu.Items.Add(_ecoItem);
            _trayMenu.Items.Add(_batteryItem);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(exitItem);

            // Force handle creation so BeginInvoke from the engine's render thread
            // always works — previously, if the menu had never been opened, the
            // Stopped/Crashed handlers silently no-oped and the toggle text went stale.
            _ = _trayMenu.Handle;

            _trayIcon.ContextMenuStrip = _trayMenu;
            _trayIcon.Icon = SystemIcons.Application;
            _trayIcon.Text = "Live Wallpaper";
            _trayIcon.Visible = true;
            _trayIcon.DoubleClick += OnToggle;

            var config = LoadConfig();
            _videoFile = config.VideoFile;
            _ecoItem.Checked = config.EcoMode;
            _batteryItem.Checked = config.PauseOnBattery;
            _engine.EcoMode = config.EcoMode;
            _engine.PauseOnBattery = config.PauseOnBattery;

            // Pause while the session is locked — rendering behind the lock
            // screen is invisible and wastes battery.
            Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;

            if (args.Length > 0 && File.Exists(args[0]))
            {
                _videoFile = args[0];
                SaveConfig();
            }

            if (!string.IsNullOrEmpty(_videoFile) && File.Exists(_videoFile))
            {
                StartWallpaper();
                _toggleItem.Text = "Stop Wallpaper";
            }

            var timer = new System.Windows.Forms.Timer { Interval = 1000 };
            timer.Tick += (s, e) => 
            {
                string cmdFile = Path.Combine(appData, "new_wallpaper.txt");
                if (File.Exists(cmdFile))
                {
                    try
                    {
                        string newVid = File.ReadAllText(cmdFile);
                        File.Delete(cmdFile);
                        if (File.Exists(newVid))
                        {
                            _videoFile = newVid;
                            SaveConfig();
                            if (_engine.IsRunning) StopWallpaper();
                            StartWallpaper();
                            _toggleItem.Text = "Stop Wallpaper";
                        }
                    }
                    catch { }
                }
            };
            timer.Start();

            Application.Run();
        }

        static void StartWallpaper()
        {
            if (string.IsNullOrEmpty(_videoFile) || !File.Exists(_videoFile))
            {
                MessageBox.Show("Video file not found.", "Live Wallpaper",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            _engine.Start(_videoFile);
        }

        static void StopWallpaper()
        {
            _engine.Stop();
        }

        static void OnEngineStopped()
        {
            if (_trayMenu.IsHandleCreated)
            {
                _trayMenu.BeginInvoke(() =>
                {
                    _toggleItem.Text = "Start Wallpaper";
                });
            }
        }

        const int MaxCrashRetries = 10;

        static void OnEngineCrashed()
        {
            try
            {
                if (_engine.CrashCount >= MaxCrashRetries)
                {
                    try { File.AppendAllText(_logFile, $"{DateTime.Now:HH:mm:ss} Engine crashed {MaxCrashRetries}+ times — giving up\n"); } catch { }
                    return;
                }

                int delay = Math.Min(_engine.CrashCount * 2000, 10000);
                Thread.Sleep(delay);

                if (!_trayMenu.IsHandleCreated) return;
                _trayMenu.BeginInvoke(() =>
                {
                    if (!_engine.IsRunning && !string.IsNullOrEmpty(_videoFile) && File.Exists(_videoFile))
                    {
                        // Automatic restart must NOT reset the crash counter,
                        // otherwise MaxCrashRetries can never trigger.
                        _engine.Start(_videoFile, resetCrashCount: false);
                        _toggleItem.Text = "Stop Wallpaper";
                    }
                });
            }
            catch { }
        }

        static void OnToggle(object sender, EventArgs e)
        {
            if (_engine.IsRunning)
            {
                StopWallpaper();
                _toggleItem.Text = "Start Wallpaper";
            }
            else
            {
                if (string.IsNullOrEmpty(_videoFile) || !File.Exists(_videoFile))
                {
                    OnChange(sender, e);
                    return;
                }
                StartWallpaper();
                _toggleItem.Text = "Stop Wallpaper";
            }
        }

        static void OnChange(object sender, EventArgs e)
        {
            bool wasRunning = _engine.IsRunning;
            if (wasRunning)
                StopWallpaper();

            using var dialog = new OpenFileDialog();
            dialog.Filter = "Video Files|*.mp4;*.avi;*.mkv;*.mov;*.wmv;*.flv;*.webm|All Files|*.*";
            dialog.Title = "Select Wallpaper Video";
            if (dialog.ShowDialog() == DialogResult.OK)
            {
                _videoFile = dialog.FileName;
                SaveConfig();
                if (wasRunning || !_engine.IsRunning)
                {
                    StartWallpaper();
                    _toggleItem.Text = "Stop Wallpaper";
                }
            }
            else if (wasRunning)
            {
                StartWallpaper();
            }
        }

        static void OnSessionSwitch(object sender, Microsoft.Win32.SessionSwitchEventArgs e)
        {
            if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLock)
                _engine.ExternalPause = true;
            else if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock)
                _engine.ExternalPause = false;
        }

        const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunValueName = "LiveWallpaper";

        static bool IsAutoStartEnabled()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath);
                return key?.GetValue(RunValueName) != null;
            }
            catch { return false; }
        }

        static void OnAutoStartToggle(object sender, EventArgs e)
        {
            var item = (ToolStripMenuItem)sender;
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKeyPath);
                if (item.Checked)
                    key.SetValue(RunValueName, $"\"{Application.ExecutablePath}\"");
                else
                    key.DeleteValue(RunValueName, false);
            }
            catch (Exception ex)
            {
                try { File.AppendAllText(_logFile, $"{DateTime.Now:HH:mm:ss} AutoStart toggle failed: {ex.Message}\n"); } catch { }
                item.Checked = IsAutoStartEnabled(); // revert UI to actual state
            }
        }

        static void OnExit(object sender, EventArgs e)
        {
            try { Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch; } catch { }
            _engine.Stop();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            Application.Exit();
        }
    }
}
