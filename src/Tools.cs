using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace EfixRestore
{
    /// <summary>Where the app keeps its settings, logs and firmware cache.</summary>
    public static class AppPaths
    {
        public static readonly string Root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "eFix iOS Restore");
        public static string Logs => Ensure(Path.Combine(Root, "logs"));
        public static string Cache => Ensure(Path.Combine(Root, "firmware-cache"));
        public static string SettingsFile => Path.Combine(Ensure(Root), "settings.json");
        public static string ExeDir => AppContext.BaseDirectory;

        static string Ensure(string p) { Directory.CreateDirectory(p); return p; }
    }

    public class Settings
    {
        public string ToolsFolder { get; set; } = "";

        public static Settings Load()
        {
            try
            {
                if (File.Exists(AppPaths.SettingsFile))
                    return JsonSerializer.Deserialize<Settings>(File.ReadAllText(AppPaths.SettingsFile)) ?? new Settings();
            }
            catch { }
            return new Settings();
        }

        public void Save()
        {
            try { File.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(this)); } catch { }
        }
    }

    /// <summary>Finds the libimobiledevice command-line tools.</summary>
    public class ToolSet
    {
        public static readonly string[] Required = { "idevicerestore.exe", "irecovery.exe", "idevice_id.exe", "ideviceinfo.exe" };
        public static readonly string[] Optional = { "ideviceenterrecovery.exe" };

        public string Folder { get; private set; }
        public List<string> Missing { get; } = new List<string>();
        public bool Ready => Missing.Count == 0;

        public string Path(string exe) => Folder == null ? null : System.IO.Path.Combine(Folder, exe);
        public bool Has(string exe) => Folder != null && File.Exists(Path(exe));

        public static ToolSet Locate(string preferred)
        {
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(preferred)) candidates.Add(preferred);
            candidates.Add(System.IO.Path.Combine(AppPaths.ExeDir, "tools"));
            candidates.Add(AppPaths.ExeDir);
            var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
            candidates.AddRange(pathVar.Split(';').Where(p => !string.IsNullOrWhiteSpace(p)));

            var ts = new ToolSet();
            // Best folder = one that holds idevicerestore.exe, else the one with the most tools.
            string best = null; int bestScore = -1;
            foreach (var c in candidates)
            {
                try
                {
                    if (!Directory.Exists(c)) continue;
                    int score = Required.Count(r => File.Exists(System.IO.Path.Combine(c, r)));
                    if (File.Exists(System.IO.Path.Combine(c, "idevicerestore.exe"))) score += 10;
                    if (score > bestScore) { best = c; bestScore = score; }
                    if (score >= 10 + Required.Length) break;
                }
                catch { }
            }
            ts.Folder = bestScore > 0 ? best : null;
            foreach (var r in Required)
                if (!ts.Has(r)) ts.Missing.Add(r);
            return ts;
        }
    }

    public class RunResult
    {
        public int ExitCode = -1;
        public string Output = "";
        public bool TimedOut;
    }

    public static class Runner
    {
        /// <summary>Runs a short command and returns stdout+stderr.</summary>
        public static async Task<RunResult> RunAsync(string exe, string args, int timeoutMs = 10000, string workDir = null)
        {
            var res = new RunResult();
            try
            {
                var psi = new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    WorkingDirectory = workDir ?? System.IO.Path.GetDirectoryName(exe) ?? AppPaths.ExeDir
                };
                using var p = new Process { StartInfo = psi };
                var sb = new StringBuilder();
                p.OutputDataReceived += (s, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
                p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                using var cts = new CancellationTokenSource(timeoutMs);
                try { await p.WaitForExitAsync(cts.Token); }
                catch (OperationCanceledException)
                {
                    res.TimedOut = true;
                    try { p.Kill(true); } catch { }
                }
                if (!res.TimedOut) p.WaitForExit(); // flush async readers
                res.ExitCode = res.TimedOut ? -1 : p.ExitCode;
                lock (sb) res.Output = sb.ToString();
            }
            catch (Exception ex)
            {
                res.Output = ex.Message;
            }
            return res;
        }

        public static Dictionary<string, string> ParseKeyValues(string text)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                int i = line.IndexOf(':');
                if (i <= 0) continue;
                var k = line.Substring(0, i).Trim();
                var v = line.Substring(i + 1).Trim();
                if (!d.ContainsKey(k)) d[k] = v;
            }
            return d;
        }
    }

    public enum DeviceMode { None, Normal, Recovery, DFU, Restore, Unknown }

    public class DeviceInfo
    {
        public DeviceMode Mode = DeviceMode.None;
        public string Udid, ProductType, Model, IosVersion, Serial, Ecid, Name, Note;
        public int Count;
    }

    public static class DeviceProbe
    {
        public static async Task<DeviceInfo> ProbeAsync(ToolSet tools)
        {
            var info = new DeviceInfo();
            if (tools == null || !tools.Ready) return info;

            // 1) Normal (booted) device?
            var ids = await Runner.RunAsync(tools.Path("idevice_id.exe"), "-l", 6000);
            var udids = ids.Output.Split('\n').Select(l => l.Trim().Split(' ')[0])
                .Where(l => l.Length >= 24 && l.All(c => Uri.IsHexDigit(c) || c == '-')).Distinct().ToList();
            if (udids.Count > 0)
            {
                info.Mode = DeviceMode.Normal;
                info.Count = udids.Count;
                info.Udid = udids[0];
                // -s = simple mode: works even if the phone is locked / not trusted
                var r = await Runner.RunAsync(tools.Path("ideviceinfo.exe"), $"-s -u {info.Udid}", 8000);
                var kv = Runner.ParseKeyValues(r.Output);
                kv.TryGetValue("ProductType", out info.ProductType);
                kv.TryGetValue("ProductVersion", out info.IosVersion);
                kv.TryGetValue("SerialNumber", out info.Serial);
                kv.TryGetValue("DeviceName", out info.Name);
                if (kv.TryGetValue("UniqueChipID", out var ecid) && ulong.TryParse(ecid, out var e))
                    info.Ecid = "0x" + e.ToString("X");
                info.Model = Models.Name(info.ProductType);
                return info;
            }

            // 2) Recovery / DFU?
            var q = await Runner.RunAsync(tools.Path("irecovery.exe"), "-q", 6000);
            var kv2 = Runner.ParseKeyValues(q.Output);
            if (kv2.TryGetValue("MODE", out var mode) || kv2.ContainsKey("ECID"))
            {
                mode = (mode ?? "").ToUpperInvariant();
                info.Mode = mode.Contains("DFU") ? DeviceMode.DFU
                          : mode.Contains("RECOVERY") ? DeviceMode.Recovery
                          : mode.Contains("RESTORE") ? DeviceMode.Restore
                          : DeviceMode.Unknown;
                info.Count = 1;
                kv2.TryGetValue("PRODUCT", out info.ProductType);
                kv2.TryGetValue("ECID", out info.Ecid);
                kv2.TryGetValue("SRNM", out info.Serial);
                if (info.Serial != null) info.Serial = info.Serial.Trim('[', ']');
                info.Model = Models.Name(info.ProductType);
            }
            return info;
        }
    }

    public static class Models
    {
        static readonly Dictionary<string, string> Map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["iPhone10,1"] = "iPhone 8", ["iPhone10,4"] = "iPhone 8", ["iPhone10,2"] = "iPhone 8 Plus", ["iPhone10,5"] = "iPhone 8 Plus",
            ["iPhone10,3"] = "iPhone X", ["iPhone10,6"] = "iPhone X",
            ["iPhone11,2"] = "iPhone XS", ["iPhone11,4"] = "iPhone XS Max", ["iPhone11,6"] = "iPhone XS Max", ["iPhone11,8"] = "iPhone XR",
            ["iPhone12,1"] = "iPhone 11", ["iPhone12,3"] = "iPhone 11 Pro", ["iPhone12,5"] = "iPhone 11 Pro Max", ["iPhone12,8"] = "iPhone SE (2nd gen)",
            ["iPhone13,1"] = "iPhone 12 mini", ["iPhone13,2"] = "iPhone 12", ["iPhone13,3"] = "iPhone 12 Pro", ["iPhone13,4"] = "iPhone 12 Pro Max",
            ["iPhone14,4"] = "iPhone 13 mini", ["iPhone14,5"] = "iPhone 13", ["iPhone14,2"] = "iPhone 13 Pro", ["iPhone14,3"] = "iPhone 13 Pro Max",
            ["iPhone14,6"] = "iPhone SE (3rd gen)",
            ["iPhone14,7"] = "iPhone 14", ["iPhone14,8"] = "iPhone 14 Plus", ["iPhone15,2"] = "iPhone 14 Pro", ["iPhone15,3"] = "iPhone 14 Pro Max",
            ["iPhone15,4"] = "iPhone 15", ["iPhone15,5"] = "iPhone 15 Plus", ["iPhone16,1"] = "iPhone 15 Pro", ["iPhone16,2"] = "iPhone 15 Pro Max",
            ["iPhone17,3"] = "iPhone 16", ["iPhone17,4"] = "iPhone 16 Plus", ["iPhone17,1"] = "iPhone 16 Pro", ["iPhone17,2"] = "iPhone 16 Pro Max",
            ["iPhone17,5"] = "iPhone 16e",
            ["iPhone18,3"] = "iPhone 17", ["iPhone18,4"] = "iPhone Air", ["iPhone18,1"] = "iPhone 17 Pro", ["iPhone18,2"] = "iPhone 17 Pro Max",
        };

        public static string Name(string productType)
        {
            if (string.IsNullOrWhiteSpace(productType)) return null;
            return Map.TryGetValue(productType.Trim(), out var n) ? $"{n}  ({productType})" : productType;
        }
    }

    /// <summary>Turns idevicerestore output into friendly stages + progress.</summary>
    public static class ProgressParser
    {
        // Step numbers used by idevicerestore's "progress: <step> <fraction>" lines.
        static readonly string[] Steps =
        {
            "Detecting device",              // 0
            "Preparing phone (sending boot files)", // 1
            "Installing iOS (system files)", // 2
            "Verifying iOS",                 // 3
            "Updating firmware",             // 4
            "Updating baseband (cellular)",  // 5
            "Updating firmware components",  // 6
            "Sending images",                // 7
        };

        static readonly System.Text.RegularExpressions.Regex ProgressRx =
            new System.Text.RegularExpressions.Regex(@"progress:\s*(\d+)\s+([0-9.]+)");
        static readonly System.Text.RegularExpressions.Regex PercentRx =
            new System.Text.RegularExpressions.Regex(@"(\d{1,3}(?:\.\d+)?)\s*%");

        /// <returns>stage (or null), percent 0-100 (or null)</returns>
        public static (string stage, double? pct) Parse(string line, string currentStage)
        {
            var m = ProgressRx.Match(line);
            if (m.Success)
            {
                int step = int.Parse(m.Groups[1].Value);
                double.TryParse(m.Groups[2].Value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var frac);
                var name = step >= 0 && step < Steps.Length ? Steps[step] : $"Step {step}";
                return (name, Math.Clamp(frac * 100.0, 0, 100));
            }

            var l = line.ToLowerInvariant();
            string stage = null;
            if (l.Contains("downloading") && (l.Contains("ipsw") || l.Contains("firmware"))) stage = "Downloading iOS from Apple";
            else if (l.Contains("extracting")) stage = "Extracting firmware";
            else if (l.Contains("tss") || l.Contains("apticket") || l.Contains("shsh")) stage = "Getting Apple signing approval";
            else if (l.Contains("waiting for device to enter restore mode")) stage = "Rebooting into restore mode";
            else if (l.Contains("entering recovery mode") || l.Contains("waiting for device to enter recovery")) stage = "Entering recovery mode";
            else if (l.Contains("restore finished") || l.Contains("status: restore finished")) stage = "Restore finished — phone is rebooting";

            double? pct = null;
            var activeStage = stage ?? currentStage ?? "";
            if (activeStage.StartsWith("Downloading") || activeStage.StartsWith("Extracting"))
            {
                var pm = PercentRx.Match(line);
                if (pm.Success && double.TryParse(pm.Groups[1].Value, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var p))
                    pct = Math.Clamp(p, 0, 100);
            }
            return (stage, pct);
        }

        /// <summary>Plain-English advice for a failed run.</summary>
        public static string Advice(string log, bool erase)
        {
            var l = log.ToLowerInvariant();
            var tips = new List<string>();
            if (l.Contains("no device found") || l.Contains("unable to discover device") || l.Contains("unable to connect to device"))
                tips.Add("The PC lost the phone. Use a good cable straight into a rear USB port (no hub), and make sure Apple's drivers are installed (Apple Devices app or iTunes).");
            if (l.Contains("not being signed") || l.Contains("not signed") || l.Contains("could not get tss") || l.Contains("unable to get shsh") || l.Contains("failed to send tss"))
                tips.Add("Apple refused to approve this iOS version (no longer signed) or the PC is offline. Choose \"Download latest signed iOS\" and check the internet connection.");
            if (l.Contains("ipsw") && (l.Contains("unable to open") || l.Contains("corrupt") || l.Contains("invalid")))
                tips.Add("The IPSW file looks bad or is for a different model. Re-download it from ipsw.me for this exact model.");
            if (l.Contains("no space") || l.Contains("disk full") || l.Contains("not enough space"))
                tips.Add("This PC is low on disk space — the firmware needs roughly 10–20 GB free.");
            if (l.Contains("unable to restore device") || l.Contains("restore failed") || l.Contains("error -"))
                tips.Add("The phone usually stays in Recovery Mode after a failed attempt. Re-plug it and run Update again — a second try often works.");
            if (!erase)
                tips.Add("If Update keeps failing, the next step is Erase — but only once the customer accepts losing the data.");
            return string.Join("\n• ", tips.Prepend("").ToArray()).TrimStart('\n');
        }
    }
}
