using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace EfixRestore
{
    public partial class MainWindow : Window
    {
        Settings _settings = Settings.Load();
        ToolSet _tools;
        DeviceInfo _device = new DeviceInfo();
        readonly DispatcherTimer _poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        bool _probing, _running;
        string _ipsw;

        // restore run state
        Process _proc;
        readonly StringBuilder _runLog = new StringBuilder();
        readonly List<string> _recentLines = new List<string>();
        string _stage;
        DateTime _runStart;
        readonly DispatcherTimer _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        bool _cancelled;

        [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint esFlags);
        const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x00000001, ES_AWAYMODE_REQUIRED = 0x00000040;

        public MainWindow()
        {
            InitializeComponent();
            ModeErase.Checked += (s, e) => UpdateButtons();
            ModeUpdate.Checked += (s, e) => UpdateButtons();
            _poll.Tick += async (s, e) => await ProbeAsync();
            _clock.Tick += (s, e) => UpdateElapsed();
            Loaded += async (s, e) =>
            {
                Log($"eFix iOS Restore v1.0 — {DateTime.Now:yyyy-MM-dd HH:mm}");
                LocateTools();
                _ = CheckDriversAsync();
                await ProbeAsync();
                _poll.Start();
            };
            Closing += OnClosing;
        }

        // ───────────────────────── Tools / drivers ─────────────────────────

        void LocateTools()
        {
            _tools = ToolSet.Locate(_settings.ToolsFolder);
            if (_tools.Ready)
            {
                ToolsDot.Fill = Res("Ok");
                ToolsText.Text = "Restore tools: ready";
                SetupCard.Visibility = Visibility.Collapsed;
                Log($"Tools found in: {_tools.Folder}");
                if (!_tools.Has("ideviceenterrecovery.exe"))
                    Log("Note: ideviceenterrecovery.exe not found — the 'Put in Recovery Mode' button will be unavailable.");
            }
            else
            {
                ToolsDot.Fill = Res("Warn");
                ToolsText.Text = "Restore tools: missing";
                SetupCard.Visibility = Visibility.Visible;
                MissingList.Text = string.Join("\n", _tools.Missing.Select(m => "• " + m));
                Log("Restore tools not found yet. See the setup card on the left.");
            }
            UpdateButtons();
        }

        async Task CheckDriversAsync()
        {
            var r = await Runner.RunAsync("sc.exe", "query \"Apple Mobile Device Service\"", 5000, Environment.SystemDirectory);
            bool ok = r.Output.Contains("STATE");
            bool running = r.Output.Contains("RUNNING");
            DriverDot.Fill = ok && running ? Res("Ok") : Res("Warn");
            DriverText.Text = ok ? (running ? "Apple drivers: OK" : "Apple drivers: service stopped") : "Apple drivers: not found";
            if (!ok)
                Log("Apple Mobile Device Service not found. Install the 'Apple Devices' app (Microsoft Store) or iTunes so Windows can talk to iPhones.");
            else if (!running)
                Log("Apple Mobile Device Service is installed but not running. Start it in Services (services.msc) or reboot the PC.");
        }

        void ChooseTools_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFolderDialog { Title = "Pick the folder that contains idevicerestore.exe" };
            if (dlg.ShowDialog(this) == true)
            {
                _settings.ToolsFolder = dlg.FolderName;
                _settings.Save();
                LocateTools();
                _ = ProbeAsync();
            }
        }

        void Recheck_Click(object sender, RoutedEventArgs e) { LocateTools(); _ = CheckDriversAsync(); _ = ProbeAsync(); }
        void GetTools_Click(object sender, RoutedEventArgs e) => Open("https://github.com/libimobiledevice/idevicerestore/actions/workflows/build.yml");
        void IpswMe_Click(object sender, RoutedEventArgs e) => Open("https://ipsw.me/");

        // ───────────────────────── Device detection ─────────────────────────

        async void Refresh_Click(object sender, RoutedEventArgs e) => await ProbeAsync();

        async Task ProbeAsync()
        {
            if (_probing || _running || _tools == null || !_tools.Ready) { UpdateButtons(); return; }
            _probing = true;
            try
            {
                var d = await DeviceProbe.ProbeAsync(_tools);
                bool changed = d.Mode != _device.Mode || d.Ecid != _device.Ecid || d.Udid != _device.Udid;
                _device = d;
                ShowDevice();
                if (changed && d.Mode != DeviceMode.None)
                    Log($"Device: {d.Mode} — {d.Model ?? "unknown model"}{(d.IosVersion != null ? ", iOS " + d.IosVersion : "")}");
                else if (changed)
                    Log("Device disconnected.");
            }
            finally { _probing = false; UpdateButtons(); }
        }

        void ShowDevice()
        {
            var d = _device;
            InfoModel.Text = d.Model ?? "—";
            InfoIos.Text = d.IosVersion ?? (d.Mode is DeviceMode.Recovery or DeviceMode.DFU ? "unknown (in recovery)" : "—");
            InfoSerial.Text = d.Serial ?? "—";
            InfoEcid.Text = d.Ecid ?? "—";
            InfoName.Text = d.Name ?? "—";

            switch (d.Mode)
            {
                case DeviceMode.None:
                    ModeDot.Fill = Res("Muted"); ModeText.Text = "No device connected";
                    ModeHint.Text = "Plug the iPhone in with a good cable, straight into the PC (no hub).";
                    break;
                case DeviceMode.Normal:
                    ModeDot.Fill = Res("Ok"); ModeText.Text = "Connected (normal mode)";
                    ModeHint.Text = d.Count > 1 ? "More than one iPhone is plugged in — unplug the others before restoring."
                                                : "Phone is booted. You can restore now, or put it in Recovery Mode first.";
                    break;
                case DeviceMode.Recovery:
                    ModeDot.Fill = Res("Red"); ModeText.Text = "Recovery Mode";
                    ModeHint.Text = "Ready to restore. Choose Update to keep the customer's data.";
                    break;
                case DeviceMode.DFU:
                    ModeDot.Fill = Res("Warn"); ModeText.Text = "DFU Mode";
                    ModeHint.Text = "DFU is a deeper mode. Update may still work; if it fails, Erase is the fallback.";
                    break;
                default:
                    ModeDot.Fill = Res("Warn"); ModeText.Text = d.Mode.ToString();
                    ModeHint.Text = "Device found in an unusual state. Try Refresh, or re-enter Recovery Mode.";
                    break;
            }
            if (!_running)
                SubText.Text = d.Mode == DeviceMode.None ? "Connect a device to begin." : "Ready when you are.";
        }

        async void EnterRecovery_Click(object sender, RoutedEventArgs e)
        {
            if (_device.Mode != DeviceMode.Normal || _device.Udid == null) return;
            Log("Sending phone to Recovery Mode…");
            var r = await Runner.RunAsync(_tools.Path("ideviceenterrecovery.exe"), _device.Udid, 20000);
            Log(r.Output.Trim());
            if (r.ExitCode != 0)
                Log("Couldn't switch it automatically (the phone may need to be unlocked/trusted). Use the button steps on the left instead.");
            await Task.Delay(4000);
            await ProbeAsync();
        }

        async void ExitRecovery_Click(object sender, RoutedEventArgs e)
        {
            Log("Asking the phone to leave Recovery Mode and boot normally…");
            var r = await Runner.RunAsync(_tools.Path("irecovery.exe"), "-n", 20000);
            if (!string.IsNullOrWhiteSpace(r.Output)) Log(r.Output.Trim());
            Log(r.ExitCode == 0 ? "Done. If iOS is damaged it will come back to Recovery Mode — then run an Update." : "Exit command failed.");
            await Task.Delay(4000);
            await ProbeAsync();
        }

        // ───────────────────────── Restore ─────────────────────────

        void BrowseIpsw_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog { Filter = "iOS firmware (*.ipsw)|*.ipsw|All files|*.*", Title = "Choose the IPSW for this exact model" };
            if (dlg.ShowDialog(this) == true)
            {
                _ipsw = dlg.FileName;
                IpswPath.Text = Path.GetFileName(_ipsw);
                IpswPath.Foreground = Res("Text");
                FwFile.IsChecked = true;
            }
        }

        async void Start_Click(object sender, RoutedEventArgs e)
        {
            if (_running || !_tools.Ready) return;
            bool erase = ModeErase.IsChecked == true;
            bool useFile = FwFile.IsChecked == true;

            if (useFile && (string.IsNullOrEmpty(_ipsw) || !File.Exists(_ipsw)))
            {
                MessageBox.Show(this, "Choose an IPSW file first, or switch to \"Download latest signed iOS\".", "eFix iOS Restore");
                return;
            }
            if (_device.Mode == DeviceMode.None)
            {
                if (MessageBox.Show(this, "No device detected right now. Start anyway? (idevicerestore will wait/search for it.)",
                        "eFix iOS Restore", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            }
            if (_device.Count > 1)
            {
                MessageBox.Show(this, "More than one iPhone is connected. Unplug the others first so the wrong phone isn't restored.", "eFix iOS Restore");
                return;
            }

            if (erase)
            {
                var typed = PromptWindow.Ask(this, "Erase this phone?",
                    "ERASE deletes EVERYTHING on the phone — photos, messages, apps. It cannot be undone.\n\nType ERASE to confirm.", "");
                if (typed == null || typed.Trim().ToUpperInvariant() != "ERASE") { Log("Erase cancelled."); return; }
            }
            else
            {
                if (MessageBox.Show(this,
                        "Update reinstalls iOS and normally keeps all data.\n\nIt is not a guarantee — if the phone's storage is badly damaged, data can still be lost. Let the customer know before you start.\n\nStart the Update restore?",
                        "Start restore", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK) return;
            }

            var args = new List<string>();
            if (erase) args.Add("-e");
            if (VerboseCheck.IsChecked == true) args.Add("-d");
            args.Add("-C"); args.Add(Quote(AppPaths.Cache));
            if (useFile) args.Add(Quote(_ipsw)); else args.Add("-l");

            await RunRestoreAsync(string.Join(" ", args), erase);
        }

        static string Quote(string s) => "\"" + s.TrimEnd('\\') + "\"";

        async Task RunRestoreAsync(string args, bool erase)
        {
            _running = true; _cancelled = false;
            _poll.Stop();
            _runLog.Clear(); _recentLines.Clear();
            _stage = "Starting";
            ResultBanner.Visibility = Visibility.Collapsed;
            SetStage("Starting…", 0);
            _runStart = DateTime.Now;
            _clock.Start();
            UpdateButtons();
            SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_AWAYMODE_REQUIRED); // keep the PC awake

            Log("");
            Log("════════ " + (erase ? "ERASE" : "UPDATE (keep data)") + " restore started ════════");
            Log($"> idevicerestore {args}");

            int exit = -1;
            try
            {
                var psi = new ProcessStartInfo(_tools.Path("idevicerestore.exe"), args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    WorkingDirectory = AppPaths.Cache
                };
                _proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                _proc.Start();
                var outTask = Task.Run(() => Pump(_proc.StandardOutput));
                var errTask = Task.Run(() => Pump(_proc.StandardError));
                await _proc.WaitForExitAsync();
                await Task.WhenAll(outTask, errTask);
                exit = _proc.ExitCode;
            }
            catch (Exception ex)
            {
                Log("Could not run idevicerestore: " + ex.Message);
            }
            finally
            {
                SetThreadExecutionState(ES_CONTINUOUS);
                _clock.Stop();
                _proc?.Dispose(); _proc = null;
                _running = false;
            }

            var logText = _runLog.ToString();
            bool ok = exit == 0 && !_cancelled;
            if (ok)
            {
                SetStage("Restore complete", 100);
                SubText.Text = "The phone will finish booting on its own (it can take a few minutes on the Apple logo).";
                ShowResult(true, erase
                    ? "Done! The phone was erased and iOS was reinstalled. It will boot to the Hello / setup screen."
                    : "Done! iOS was reinstalled. The phone should boot to the lock screen with the customer's data in place.");
            }
            else if (_cancelled)
            {
                SetStage("Stopped", Progress.Value);
                ShowResult(false, "Restore stopped. The phone is probably in Recovery Mode now — run Update again when ready.");
            }
            else
            {
                SetStage("Restore failed", Progress.Value);
                ShowResult(false, $"Restore failed (exit code {exit}).\n" + ProgressParser.Advice(logText, erase));
            }
            Log($"════════ Finished: {(ok ? "SUCCESS" : _cancelled ? "STOPPED" : "FAILED")} — {Elapsed()} ════════");
            SaveRunLog(ok);
            UpdateButtons();
            _poll.Start();
        }

        // Reads a stream char-by-char so prompts (which don't end in a newline) are seen too.
        void Pump(StreamReader reader)
        {
            var line = new StringBuilder();
            var buf = new char[1];
            var lastChange = DateTime.Now;
            string promptedFor = null;

            var idleWatcher = new System.Threading.Timer(_ =>
            {
                string partial;
                lock (line) partial = line.ToString();
                if (partial.Length == 0 || partial == promptedFor) return;
                if ((DateTime.Now - lastChange).TotalMilliseconds < 800) return;
                if (!LooksLikePrompt(partial)) return;
                promptedFor = partial;
                Dispatcher.Invoke(() => AnswerPrompt(partial));
            }, null, 500, 400);

            try
            {
                while (reader.Read(buf, 0, 1) > 0)
                {
                    char c = buf[0];
                    lock (line)
                    {
                        if (c == '\n' || c == '\r')
                        {
                            if (line.Length > 0)
                            {
                                var text = line.ToString();
                                line.Clear();
                                Dispatcher.BeginInvoke(() => OnRestoreLine(text));
                            }
                        }
                        else line.Append(c);
                        lastChange = DateTime.Now;
                    }
                }
                lock (line)
                    if (line.Length > 0) { var t = line.ToString(); Dispatcher.BeginInvoke(() => OnRestoreLine(t)); }
            }
            catch { }
            finally { idleWatcher.Dispose(); }
        }

        static bool LooksLikePrompt(string s)
        {
            var t = s.TrimEnd();
            if (t.StartsWith("[")) return false; // download bars
            var lower = t.ToLowerInvariant();
            return t.EndsWith(":") || t.EndsWith("?") || t.EndsWith(">") || lower.Contains("select") || lower.Contains("(y/n)") || lower.Contains("enter ");
        }

        void AnswerPrompt(string prompt)
        {
            Log(prompt);
            var context = string.Join("\n", _recentLines.TakeLast(14));
            var answer = PromptWindow.Ask(this, "idevicerestore is asking",
                (context.Length > 0 ? context + "\n\n" : "") + prompt.Trim() +
                "\n\n(For a firmware list, enter the number of the newest version — usually 1.)", "1");
            if (answer == null) { Log("(no answer — stopping)"); Cancel(); return; }
            try
            {
                _proc?.StandardInput.WriteLine(answer);
                _proc?.StandardInput.Flush();
                Log("> " + answer);
            }
            catch (Exception ex) { Log("Couldn't send the answer: " + ex.Message); }
        }

        void OnRestoreLine(string text)
        {
            _runLog.AppendLine(text);
            _recentLines.Add(text);
            if (_recentLines.Count > 60) _recentLines.RemoveAt(0);

            var (stage, pct) = ProgressParser.Parse(text, _stage);
            // Don't spam the log with hundreds of identical progress lines, but keep them in the saved log.
            bool isProgress = text.StartsWith("progress:") || (text.StartsWith("[") && text.Contains("%"));
            if (!isProgress) Log(text);

            if (stage != null && stage != _stage) { _stage = stage; Log("── " + stage); }
            if (stage != null || pct != null) SetStage(_stage, pct ?? (stage != null ? 0 : Progress.Value));
        }

        void SetStage(string stage, double pct)
        {
            StageText.Text = stage;
            Progress.Value = pct;
            PercentText.Text = pct > 0 ? $"{pct:0}%" : "";
        }

        void UpdateElapsed() => SubText.Text = $"Elapsed {Elapsed()} — don't unplug the phone. The PC won't sleep while this runs.";
        string Elapsed() { var t = DateTime.Now - _runStart; return $"{(int)t.TotalMinutes}:{t.Seconds:00}"; }

        void ShowResult(bool ok, string text)
        {
            ResultBanner.Visibility = Visibility.Visible;
            ResultBanner.Background = new SolidColorBrush(ok ? Color.FromArgb(0x26, 0x2F, 0xD2, 0x7A) : Color.FromArgb(0x26, 0xE0, 0x07, 0x00));
            ResultBanner.BorderBrush = ok ? Res("Ok") : Res("Red");
            ResultBanner.BorderThickness = new Thickness(1);
            ResultText.Text = text;
        }

        void Cancel_Click(object sender, RoutedEventArgs e)
        {
            if (!_running) return;
            if (MessageBox.Show(this, "Stop the restore? The phone will be left in Recovery Mode and you'll need to run it again.",
                    "Stop restore", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                Cancel();
        }

        void Cancel()
        {
            _cancelled = true;
            try { _proc?.Kill(true); } catch { }
        }

        void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (!_running) return;
            if (MessageBox.Show(this, "A restore is running. Closing now will interrupt it and leave the phone in Recovery Mode.\n\nClose anyway?",
                    "eFix iOS Restore", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                e.Cancel = true;
            else Cancel();
        }

        // ───────────────────────── Log helpers ─────────────────────────

        void Log(string text)
        {
            if (text == null) return;
            LogBox.AppendText(text + Environment.NewLine);
            if (LogBox.LineCount > 6000) LogBox.Text = LogBox.Text.Substring(LogBox.Text.Length / 2);
            LogBox.ScrollToEnd();
        }

        void SaveRunLog(bool ok)
        {
            try
            {
                var id = (_device.Serial ?? _device.Ecid ?? "device").Replace(":", "");
                var file = Path.Combine(AppPaths.Logs, $"restore-{DateTime.Now:yyyyMMdd-HHmmss}-{id}-{(ok ? "ok" : "fail")}.txt");
                File.WriteAllText(file,
                    $"eFix iOS Restore log\nDate: {DateTime.Now}\nModel: {_device.Model}\nSerial: {_device.Serial}\nECID: {_device.Ecid}\nResult: {(ok ? "SUCCESS" : "FAILED/STOPPED")}\n\n" + _runLog);
                Log("Log saved: " + file);
            }
            catch (Exception ex) { Log("Couldn't save log: " + ex.Message); }
        }

        void CopyLog_Click(object sender, RoutedEventArgs e) { try { Clipboard.SetText(LogBox.Text); } catch { } }
        void ClearLog_Click(object sender, RoutedEventArgs e) => LogBox.Clear();
        void OpenLogs_Click(object sender, RoutedEventArgs e) => Open(AppPaths.Logs);
        void SaveLog_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog { Filter = "Text file (*.txt)|*.txt", FileName = $"efix-restore-{DateTime.Now:yyyyMMdd-HHmm}.txt" };
            if (dlg.ShowDialog(this) == true) File.WriteAllText(dlg.FileName, LogBox.Text);
        }

        // ───────────────────────── UI helpers ─────────────────────────

        void UpdateButtons()
        {
            bool ready = _tools != null && _tools.Ready;
            StartBtn.IsEnabled = ready && !_running;
            CancelBtn.IsEnabled = _running;
            OptionsPanel.IsEnabled = FirmwarePanel.IsEnabled = !_running;
            EnterRecoveryBtn.IsEnabled = ready && !_running && _device.Mode == DeviceMode.Normal && _tools.Has("ideviceenterrecovery.exe");
            ExitRecoveryBtn.IsEnabled = ready && !_running && (_device.Mode == DeviceMode.Recovery);
            StartBtn.Content = _running ? "Restoring…" : (ModeErase.IsChecked == true ? "Start ERASE restore" : "Start restore");
        }

        Brush Res(string key) => (Brush)FindResource(key);

        static void Open(string target)
        {
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch { }
        }
    }
}
