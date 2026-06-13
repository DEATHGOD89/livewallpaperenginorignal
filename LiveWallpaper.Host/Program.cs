using System;
using System.IO;
using System.Drawing;
using System.Windows.Forms;
using Microsoft.Win32;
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
        private static ToolStripMenuItem _autoStartItem;

        class AppConfig
        {
            public string VideoFile { get; set; } = "";
            public bool AutoStart { get; set; } = true;
        }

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
                    AutoStart = IsAutoStartEnabled()
                };
                string json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(_configFile, json);
            }
            catch { }
        }

        static string GetExePath()
        {
            string path = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
            if (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                path = path.Replace(".dll", ".exe", StringComparison.OrdinalIgnoreCase);
            return path;
        }

        static bool IsAutoStartEnabled()
        {
            try
            {
                using (var ts = new Microsoft.Win32.TaskScheduler.TaskService())
                {
                    var task = ts.GetTask("LiveWallpaperEngine");
                    return task != null;
                }
            }
            catch { return false; }
        }

        static void SetAutoStart(bool enable)
        {
            try
            {
                using (var ts = new Microsoft.Win32.TaskScheduler.TaskService())
                {
                    if (enable)
                    {
                        var td = ts.NewTask();
                        td.RegistrationInfo.Description = "Live Wallpaper Engine";
                        td.Triggers.Add(new Microsoft.Win32.TaskScheduler.LogonTrigger { Delay = TimeSpan.FromSeconds(15) });
                        td.Actions.Add(new Microsoft.Win32.TaskScheduler.ExecAction(GetExePath(), "", null));
                        td.Settings.DisallowStartIfOnBatteries = false;
                        td.Settings.StopIfGoingOnBatteries = false;
                        
                        ts.RootFolder.RegisterTaskDefinition("LiveWallpaperEngine", td);
                    }
                    else
                    {
                        ts.RootFolder.DeleteTask("LiveWallpaperEngine", false);
                    }
                }
            }
            catch (Exception ex)
            {
                try { File.AppendAllText(_logFile, $"{DateTime.Now:HH:mm:ss} TaskScheduler Error: {ex.Message}\n"); } catch { }
                MessageBox.Show("Could not modify Task Scheduler. Please run as Administrator.", "Live Wallpaper", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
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
            _logFile = Path.Combine(appData, "log.txt");
            _configFile = Path.Combine(appData, "config.json");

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

            _autoStartItem = new ToolStripMenuItem("Run at Windows startup");
            _autoStartItem.Click += OnToggleAutoStart;

            var exitItem = new ToolStripMenuItem("Exit");
            exitItem.Click += OnExit;

            _trayMenu.Items.Add(_toggleItem);
            _trayMenu.Items.Add(changeItem);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(_autoStartItem);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(exitItem);

            _trayIcon.ContextMenuStrip = _trayMenu;
            _trayIcon.Icon = SystemIcons.Application;
            _trayIcon.Text = "Live Wallpaper";
            _trayIcon.Visible = true;
            _trayIcon.DoubleClick += OnToggle;

            var config = LoadConfig();
            _autoStartItem.Checked = IsAutoStartEnabled();

            _videoFile = config.VideoFile;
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

            Application.Run();
        }

        static void OnToggleAutoStart(object sender, EventArgs e)
        {
            bool enable = !_autoStartItem.Checked;
            _autoStartItem.Checked = enable;
            SetAutoStart(enable);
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
                        _engine.Start(_videoFile);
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

        static void OnExit(object sender, EventArgs e)
        {
            _engine.Stop();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            Application.Exit();
        }
    }
}
