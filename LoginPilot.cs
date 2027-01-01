// ============================================
// LoginPilot v3.7 - Proxy, VPN & Arbeitsplatz Manager
// v3.7: Knopf "Trennen" (VPN beenden) neben "Arbeitsplatz starten" und im Tray; Doppelklick holt das
//       Fenster einer laufenden Instanz sofort; PIN-Fenster von OpenVPN wird erkannt (kein doppelter
//       Connect-Befehl); Protokoll verliert keine Zeilen mehr, wenn zwei Instanzen gleichzeitig schreiben.
// v3.6: Automatisches Verbinden nach dem Programmstart ist jetzt eine Einstellung (Standard: aus).
//       Nach einem Neustart wird erst verbunden, wenn der Nutzer "Arbeitsplatz starten" klickt.
// v3.5: Protokoll (loginpilot.log), Updater neu (wiederholte Pruefung, Proxy-Fallback, SHA-256,
//       Schreibrechte-Pruefung, sicherer Neustart), OpenVPN-Profilpruefung vor dem Connect,
//       Meldung bei nicht erreichbarem RDP-Host, Selbsttest (/selftest), /updatecheck
// v3.4: Kein automatischer VPN-Start nach Standby/Netzwerkwechsel, Verbindungsvorgang robuster
//       (Sperre nach VPN-Timeout behoben, OpenVPN-Fenster nur einmal nach vorn)
// v3.3: WinHTTP-Proxy wird jetzt synchron mit User-Proxy gesetzt/zurueckgesetzt
//       (Fix fuer Microsoft Store / winget / Windows Update Downloads im HomeOffice)
//
// Portabel: Config liegt neben der EXE
// Erststart: Oeffnet automatisch Einstellungen wenn keine Config
// Feature-Toggles: RDP und VPN einzeln aktivierbar
//
// Kompilieren:
// C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /target:winexe /win32icon:loginpilot_icon.ico /out:LoginPilot.exe LoginPilot.cs
//
// Konfiguration oeffnen:
//   LoginPilot.exe /k
//   oder Taste '#' im Hauptfenster druecken
// ============================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Xml.Serialization;
using Microsoft.Win32;

namespace LoginPilot
{
    // ========== DATENMODELL ==========
    public class ProxyProfile
    {
        public string Name { get; set; }
        public string Server { get; set; }
        public int Port { get; set; }
        public string Exceptions { get; set; }
        public string SubnetPrefix { get; set; }
        public string RdpFile { get; set; }
        public bool IsHomeOffice { get; set; }
        public ProxyProfile() { Name = ""; Server = ""; Port = 3128; Exceptions = ""; SubnetPrefix = ""; RdpFile = ""; IsHomeOffice = false; }
        public ProxyProfile(string n, string s, int p, string ex, string sub, string rdp, bool ho = false)
        { Name = n; Server = s; Port = p; Exceptions = ex; SubnetPrefix = sub; RdpFile = rdp; IsHomeOffice = ho; }
        public string ProxyAddress { get { return Server + ":" + Port; } }
    }

    public class AppConfig
    {
        public List<ProxyProfile> Profiles { get; set; }
        public bool AutoDetectOnStart { get; set; }
        public bool AutoConnectOnStart { get; set; }
        public bool ConfigLocked { get; set; }
        public string LogoFile { get; set; }
        public string LastMode { get; set; }
        public string LastProfileName { get; set; }
        public bool AutostartAllUsers { get; set; }
        public bool StartMinimized { get; set; }
        public string RdpFileProxyOff { get; set; }
        public string VpnCommand { get; set; }
        public string VpnArgs { get; set; }
        public bool DarkTheme { get; set; }
        public bool EnableRdp { get; set; }
        public bool EnableVpn { get; set; }

        public AppConfig()
        {
            Profiles = new List<ProxyProfile>();
            AutoDetectOnStart = true;
            AutoConnectOnStart = false; // fehlt in alten Configs -> aus
            ConfigLocked = false;
            LogoFile = "";
            LastMode = "auto";
            LastProfileName = "";
            AutostartAllUsers = false;
            StartMinimized = false;
            RdpFileProxyOff = "";
            VpnCommand = "";
            VpnArgs = "";
            DarkTheme = true;
            EnableRdp = false;
            EnableVpn = false;
        }

        // PORTABEL: Config liegt neben der EXE
        public static string ConfigPath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "loginpilot_config.xml"); }
        }

        public void Save()
        {
            try
            {
                var xs = new XmlSerializer(typeof(AppConfig));
                using (var sw = new StreamWriter(ConfigPath)) { xs.Serialize(sw, this); }
            }
            catch { }
        }

        public static AppConfig Load()
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    var xs = new XmlSerializer(typeof(AppConfig));
                    using (var sr = new StreamReader(ConfigPath)) { return (AppConfig)xs.Deserialize(sr); }
                }
            }
            catch { }
            // Keine Config gefunden -> leere Defaults (Erststart)
            var cfg = new AppConfig();
            return cfg;
        }

        public bool IsFirstStart { get { return Profiles.Count == 0; } }
    }

    // ========== PROXY REGISTRY ==========
    public static class ProxyManager
    {
        [DllImport("wininet.dll")]
        private static extern bool InternetSetOption(IntPtr h, int o, IntPtr b, int l);

        public static void Enable(ProxyProfile p)
        {
            // 1. User-Proxy (HKCU) fuer Browser/IE/Edge
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", true))
            {
                k.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                k.SetValue("ProxyServer", p.ProxyAddress, RegistryValueKind.String);
                k.SetValue("ProxyOverride", p.Exceptions, RegistryValueKind.String);
            }
            Refresh();

            // 2. WinHTTP-Proxy (systemweit) fuer Store/winget/Windows Update
            SetWinHttpProxy(p.ProxyAddress, p.Exceptions);
        }

        public static void Disable()
        {
            // 1. User-Proxy aus
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", true))
            { k.SetValue("ProxyEnable", 0, RegistryValueKind.DWord); }
            Refresh();

            // 2. WinHTTP-Proxy zuruecksetzen (sonst haengen Store/winget zuhause!)
            ResetWinHttpProxy();
        }

        // === v3.3: WinHTTP-Proxy via netsh setzen ===
        static void SetWinHttpProxy(string proxyAddress, string exceptions)
        {
            try
            {
                string bypass = string.IsNullOrEmpty(exceptions) ? "<local>" : exceptions;
                string args = "winhttp set proxy proxy-server=\"" + proxyAddress + "\" bypass-list=\"" + bypass + "\"";
                RunNetsh(args);
            }
            catch { /* silent - WinHTTP-Set nicht kritisch */ }
        }

        // === v3.3: WinHTTP-Proxy via netsh zuruecksetzen ===
        static void ResetWinHttpProxy()
        {
            try { RunNetsh("winhttp reset proxy"); }
            catch { /* silent */ }
        }

        // === v3.3: Self-Healing - WinHTTP an User-Proxy angleichen ===
        // Wird beim Start aufgerufen, um Altlasten (alte WinHTTP-Proxys von v3.2 oder
        // einem frueheren Setup-Skript) automatisch zu bereinigen.
        public static void SyncWinHttpWithUserProxy()
        {
            try
            {
                if (IsEnabled())
                {
                    // User-Proxy ist EIN -> WinHTTP auf gleiche Werte setzen
                    SetWinHttpProxy(GetServer(), GetExceptions());
                }
                else
                {
                    // User-Proxy ist AUS -> WinHTTP auch zuruecksetzen
                    ResetWinHttpProxy();
                }
            }
            catch { /* silent */ }
        }

        static void RunNetsh(string arguments)
        {
            var psi = new ProcessStartInfo("netsh.exe", arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var proc = Process.Start(psi))
            {
                proc.WaitForExit(5000);
            }
        }

        public static bool IsEnabled()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", false))
            { var v = k.GetValue("ProxyEnable"); return v != null && (int)v == 1; }
        }

        public static string GetServer()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", false))
            { var v = k.GetValue("ProxyServer"); return v != null ? v.ToString() : ""; }
        }

        public static string GetExceptions()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", false))
            { var v = k.GetValue("ProxyOverride"); return v != null ? v.ToString() : ""; }
        }

        static void Refresh()
        {
            InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0);
            InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0);
        }
    }

    // ========== NETZWERK-ERKENNUNG ==========
    public static class NetDetect
    {
        public static List<string> GetIPs()
        {
            var list = new List<string>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var ip in ni.GetIPProperties().UnicastAddresses)
                        if (ip.Address.AddressFamily == AddressFamily.InterNetwork)
                            list.Add(ip.Address.ToString());
                }
            }
            catch { }
            return list;
        }

        public static ProxyProfile Detect(List<ProxyProfile> profiles)
        {
            var ips = GetIPs();
            foreach (var ip in ips)
                foreach (var p in profiles)
                    if (!string.IsNullOrEmpty(p.SubnetPrefix) && ip.StartsWith(p.SubnetPrefix))
                        return p;
            return null;
        }

        public static bool IsVpnConnected()
        {
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    string desc = ni.Description.ToLower();
                    string name = ni.Name.ToLower();
                    if (desc.Contains("tap-") || desc.Contains("tap ") || desc.Contains("tun ")
                        || desc.Contains("openvpn") || desc.Contains("wireguard")
                        || desc.Contains("vpn") || name.Contains("vpn")
                        || desc.Contains("fortinet") || desc.Contains("cisco"))
                    {
                        foreach (var ip in ni.GetIPProperties().UnicastAddresses)
                            if (ip.Address.AddressFamily == AddressFamily.InterNetwork)
                                return true;
                    }
                }
            }
            catch { }
            return false;
        }

        // RDP-Host aus .rdp-Datei extrahieren (Zeile "full address:s:hostname")
        public static string ExtractRdpHost(string rdpFilePath)
        {
            try
            {
                if (string.IsNullOrEmpty(rdpFilePath) || !File.Exists(rdpFilePath)) return null;
                foreach (var line in File.ReadAllLines(rdpFilePath))
                {
                    string l = line.Trim().ToLower();
                    if (l.StartsWith("full address:s:"))
                    {
                        string addr = line.Substring(line.IndexOf(":s:") + 3).Trim();
                        // Port entfernen falls vorhanden (host:port)
                        if (addr.Contains(":")) addr = addr.Substring(0, addr.IndexOf(':'));
                        return addr;
                    }
                }
            }
            catch { }
            return null;
        }

        // TCP-Verbindungstest zu einem Host/Port mit Timeout
        public static bool IsTcpReachable(string host, int port, int timeoutMs)
        {
            try
            {
                using (var client = new System.Net.Sockets.TcpClient())
                {
                    var result = client.BeginConnect(host, port, null, null);
                    bool connected = result.AsyncWaitHandle.WaitOne(timeoutMs);
                    if (connected && client.Connected)
                    {
                        client.EndConnect(result);
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }
    }

    // ========== RDP LAUNCHER ==========
    public static class RdpLauncher
    {
        public static string FindRdp(string filename)
        {
            if (string.IsNullOrEmpty(filename)) return null;

            if (Path.IsPathRooted(filename) && File.Exists(filename))
                return filename;

            // Neben der EXE suchen
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            string path = Path.Combine(exeDir, filename);
            if (File.Exists(path)) return path;

            // Auf User-Desktop suchen
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            path = Path.Combine(desktop, filename);
            if (File.Exists(path)) return path;

            // Public Desktop
            string pubDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            path = Path.Combine(pubDesktop, filename);
            if (File.Exists(path)) return path;

            // C:\ZEUS\ als Fallback
            string zeusPath = Path.Combine(@"C:\ZEUS", filename);
            if (File.Exists(zeusPath)) return zeusPath;

            return null;
        }

        public static bool Launch(string filename)
        {
            string path = FindRdp(filename);
            if (path == null) return false;
            try
            {
                System.Diagnostics.Process.Start(path);
                return true;
            }
            catch { return false; }
        }
    }

    // ========== PROTOKOLL ==========
    // loginpilot.log neben der EXE, sonst %LOCALAPPDATA%\LoginPilot\loginpilot.log.
    // Thread-sicher, wirft nie nach aussen. Nie PIN, Passwoerter oder .ovpn-Inhalte protokollieren.
    public static class Log
    {
        public const long MaxBytes = 300 * 1024;
        static readonly object _lock = new object();
        static string _path;

        public static string FilePath
        {
            get { lock (_lock) { if (_path == null) _path = ResolvePath(); return _path; } }
        }

        // Nur fuer den Selbsttest
        public static void SetPath(string path) { lock (_lock) { _path = path; } }

        static string ResolvePath()
        {
            string p = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "loginpilot.log");
            try { using (new FileStream(p, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { } return p; }
            catch { }
            try
            {
                string la = Environment.GetEnvironmentVariable("LOCALAPPDATA");
                if (string.IsNullOrEmpty(la)) la = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string dir = Path.Combine(la, "LoginPilot");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "loginpilot.log");
            }
            catch { return p; }
        }

        public static void Write(string area, string text)
        {
            try
            {
                lock (_lock)
                {
                    string p = FilePath;
                    RotateIfNeeded(p, MaxBytes);
                    string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
                        + " [" + area + "] " + text + Environment.NewLine;
                    byte[] bytes = new System.Text.UTF8Encoding(false).GetBytes(line);
                    // Zweite Instanz kann gleichzeitig schreiben: kurz erneut versuchen statt die Zeile zu verlieren
                    for (int versuch = 0; versuch < 10; versuch++)
                    {
                        try
                        {
                            using (var fs = new FileStream(p, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                                fs.Write(bytes, 0, bytes.Length);
                            break;
                        }
                        catch (IOException) { System.Threading.Thread.Sleep(50); }
                    }
                }
            }
            catch { }
        }

        // Eine Generation: loginpilot.log -> loginpilot.log.1
        public static void RotateIfNeeded(string path, long maxBytes)
        {
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists || fi.Length <= maxBytes) return;
                string old = path + ".1";
                if (File.Exists(old)) File.Delete(old);
                File.Move(path, old);
            }
            catch { }
        }

        public static string Describe(Exception ex)
        {
            if (ex == null) return "";
            return ex.GetType().Name + ": " + ex.Message;
        }
    }

    // ========== AUTO-UPDATE ==========
    // Prueft im Hintergrund: erste Pruefung 20 s nach Start, nach Fehler alle 5 min,
    // nach Erfolg alle 4 h, zusaetzlich 30 s nach Resume/Netzwerkwechsel.
    // Die EXE wird nur ersetzt, wenn ihr SHA-256 zu LoginPilot.exe.sha256 passt.
    public static class AutoUpdater
    {
        public const string CurrentVersion = "3.7";
        const string DefaultBaseUrl = "https://raw.githubusercontent.com/eyeCatcher77/LoginPilot/main/";
        public const string TestUrlEnv = "LOGINPILOT_UPDATE_URL";
        const int SmallTimeoutMs = 15000;
        const int ExeTimeoutMs = 120000;

        public const int ExitUpToDate = 0, ExitUpdated = 10, ExitCheckFailed = 20, ExitNoWriteAccess = 30, ExitHashInvalid = 40;
        const int SkippedThisRun = 1; // neue Version bekannt, Download in diesem Lauf schon versucht

        static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(20);
        static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(5);
        static readonly TimeSpan IntervalAfterSuccess = TimeSpan.FromHours(4);
        static readonly TimeSpan DelayAfterEvent = TimeSpan.FromSeconds(30);
        static readonly TimeSpan MinGap = TimeSpan.FromMinutes(1);

        // Werden aus dem Hintergrund-Thread ausgeloest
        public static event Action<string> Installed; // Parameter: neue Version
        public static event Action<string> Notify;    // Parameter: Hinweistext fuer das Tray

        static readonly object _sync = new object();
        static readonly System.Threading.AutoResetEvent _wake = new System.Threading.AutoResetEvent(false);
        static DateTime _nextCheckUtc = DateTime.MaxValue;
        static bool _started, _downloadAttempted, _writeHintShown;

        public static void StartBackground()
        {
            lock (_sync)
            {
                if (_started) return;
                _started = true;
                _nextCheckUtc = DateTime.UtcNow + FirstDelay;
            }
            var t = new System.Threading.Thread(Loop);
            t.IsBackground = true;
            t.Name = "LoginPilot-Updater";
            t.Start();
            Log.Write("Update", "Hintergrundpruefung gestartet, erste Pruefung in 20 s");
        }

        // Nach Resume oder Netzwerkwechsel: Pruefung in 30 s (falls nicht ohnehin frueher geplant)
        public static void RequestSoon(string reason)
        {
            lock (_sync)
            {
                if (!_started) return;
                DateTime soon = DateTime.UtcNow + DelayAfterEvent;
                if (soon >= _nextCheckUtc) return;
                _nextCheckUtc = soon;
            }
            Log.Write("Update", "Pruefung in 30 s angefordert (" + reason + ")");
            _wake.Set();
        }

        static void Loop()
        {
            DateTime lastRunUtc = DateTime.MinValue;
            while (true)
            {
                try
                {
                    DateTime due;
                    lock (_sync) due = _nextCheckUtc;
                    if (lastRunUtc != DateTime.MinValue && due < lastRunUtc + MinGap) due = lastRunUtc + MinGap;
                    DateTime now = DateTime.UtcNow;
                    if (due > now)
                    {
                        double ms = Math.Min((due - now).TotalMilliseconds, 3600000);
                        _wake.WaitOne((int)Math.Max(ms, 1));
                        continue;
                    }

                    lastRunUtc = DateTime.UtcNow;
                    lock (_sync) _nextCheckUtc = DateTime.MaxValue;
                    string newVersion;
                    int code = RunCheck(true, out newVersion);
                    if (code == ExitUpdated)
                    {
                        var h = Installed;
                        if (h != null) h(newVersion);
                        return; // Neustart folgt, keine weiteren Pruefungen
                    }
                    bool ok = code == ExitUpToDate || code == ExitNoWriteAccess || code == SkippedThisRun
                        || (code == ExitHashInvalid && _downloadAttempted);
                    DateTime next = DateTime.UtcNow + (ok ? IntervalAfterSuccess : RetryAfterFailure);
                    lock (_sync) { if (next < _nextCheckUtc) _nextCheckUtc = next; next = _nextCheckUtc; }
                    Log.Write("Update", "Naechste Pruefung um " + next.ToLocalTime().ToString("HH:mm:ss"));
                }
                catch (Exception ex)
                {
                    Log.Write("Update", "Unerwarteter Fehler im Update-Thread: " + Log.Describe(ex));
                    lock (_sync) { DateTime next = DateTime.UtcNow + RetryAfterFailure; if (next < _nextCheckUtc) _nextCheckUtc = next; }
                }
            }
        }

        // LoginPilot.exe /updatecheck: genau eine Pruefung samt Austausch, ohne Fenster, Mutex und Neustart
        public static int RunHeadless()
        {
            Log.Write("Update", "Kopflos-Pruefung gestartet (v" + CurrentVersion + ", EXE: " + Application.ExecutablePath + ")");
            int code;
            try { string v; code = RunCheck(false, out v); }
            catch (Exception ex) { Log.Write("Update", "Unerwarteter Fehler: " + Log.Describe(ex)); code = ExitCheckFailed; }
            if (code == SkippedThisRun) code = ExitUpToDate;
            Log.Write("Update", "Kopflos-Pruefung beendet, Exit-Code " + code);
            return code;
        }

        static int RunCheck(bool guiMode, out string newVersion)
        {
            newVersion = null;
            // TLS 1.2 erzwingen (GitHub braucht das, .NET 4.0 default ist aelter)
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch { }

            string baseUrl = GetBaseUrl();
            string exePath = Application.ExecutablePath;
            string exeDir = Path.GetDirectoryName(exePath);
            string tmpPath = exePath + ".tmp";
            string bakPath = exePath + ".bak";
            TryDelete(tmpPath); // Reste frueherer Versuche

            string versionText;
            try { versionText = DownloadString(baseUrl + "version.txt"); }
            catch (Exception ex)
            {
                Log.Write("Update", "version.txt nicht abrufbar: " + Log.Describe(ex));
                return ExitCheckFailed;
            }

            Version remote, current;
            if (!TryParseVersion(versionText, out remote))
            {
                string shown = (versionText ?? "").Trim();
                if (shown.Length > 20) shown = shown.Substring(0, 20) + "...";
                Log.Write("Update", "version.txt ungueltig: '" + shown + "'");
                return ExitCheckFailed;
            }
            TryParseVersion(CurrentVersion, out current);
            newVersion = versionText.Trim();
            if (!IsNewer(remote, current))
            {
                Log.Write("Update", "Aktuell (lokal " + CurrentVersion + ", Server " + newVersion + ")");
                return ExitUpToDate;
            }
            Log.Write("Update", "Neue Version " + newVersion + " verfuegbar (lokal " + CurrentVersion + ")");

            if (guiMode && _downloadAttempted)
            {
                Log.Write("Update", "Download wurde in diesem Programmlauf schon versucht, naechster Versuch beim naechsten Start");
                return SkippedThisRun;
            }

            if (!CanWriteDir(exeDir))
            {
                Log.Write("Update", "Keine Schreibrechte im EXE-Ordner " + exeDir + ", Update nicht moeglich");
                if (guiMode && !_writeHintShown)
                {
                    _writeHintShown = true;
                    var h = Notify;
                    if (h != null) h("Update auf Version " + newVersion + " konnte nicht installiert werden (keine Schreibrechte). Bitte IT informieren.");
                }
                return ExitNoWriteAccess;
            }

            string expected;
            try { expected = ParseSha256(DownloadString(baseUrl + "LoginPilot.exe.sha256")); }
            catch (Exception ex)
            {
                Log.Write("Update", "LoginPilot.exe.sha256 nicht abrufbar: " + Log.Describe(ex) + " - kein Austausch");
                return ExitHashInvalid;
            }
            if (expected == null)
            {
                Log.Write("Update", "LoginPilot.exe.sha256 ungueltig (keine 64 Hex-Zeichen) - kein Austausch");
                return ExitHashInvalid;
            }

            _downloadAttempted = true;
            try
            {
                Log.Write("Update", "Lade LoginPilot.exe herunter");
                DownloadFile(baseUrl + "LoginPilot.exe", tmpPath);
            }
            catch (Exception ex)
            {
                Log.Write("Update", "Download fehlgeschlagen: " + Log.Describe(ex));
                TryDelete(tmpPath);
                return ExitCheckFailed;
            }

            string actual = ComputeSha256(tmpPath);
            if (actual != expected)
            {
                Log.Write("Update", "SHA-256 passt nicht (erwartet " + expected + ", erhalten " + actual + ") - kein Austausch");
                TryDelete(tmpPath);
                return ExitHashInvalid;
            }
            Log.Write("Update", "SHA-256 geprueft: " + actual);

            try
            {
                if (File.Exists(bakPath)) File.Delete(bakPath);
                File.Move(exePath, bakPath);
            }
            catch (Exception ex)
            {
                Log.Write("Update", "EXE konnte nicht nach .bak umbenannt werden: " + Log.Describe(ex));
                TryDelete(tmpPath);
                return ExitNoWriteAccess;
            }
            try { File.Move(tmpPath, exePath); }
            catch (Exception ex)
            {
                Log.Write("Update", "Neue EXE konnte nicht eingesetzt werden: " + Log.Describe(ex));
                try { File.Move(bakPath, exePath); Log.Write("Update", "Alte EXE aus .bak wiederhergestellt"); }
                catch (Exception ex2) { Log.Write("Update", "Wiederherstellen aus .bak fehlgeschlagen: " + Log.Describe(ex2)); }
                TryDelete(tmpPath);
                return ExitNoWriteAccess;
            }
            Log.Write("Update", "Version " + newVersion + " installiert");
            return ExitUpdated;
        }

        // ----- Abruf: zuerst System-Proxy mit Standard-Anmeldedaten, bei Fehler direkt -----
        static HttpWebRequest NewRequest(string url, int timeoutMs, bool useProxy)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.UserAgent = "LoginPilot/" + CurrentVersion;
            req.Headers["Cache-Control"] = "no-cache";
            if (useProxy)
            {
                IWebProxy p = WebRequest.GetSystemWebProxy();
                p.Credentials = CredentialCache.DefaultCredentials;
                req.Proxy = p;
            }
            else req.Proxy = null;
            return req;
        }

        static void Fetch(string url, int timeoutMs, Action<Stream> consume)
        {
            try
            {
                using (var resp = NewRequest(url, timeoutMs, true).GetResponse())
                using (var s = resp.GetResponseStream()) consume(s);
                return;
            }
            catch (Exception ex)
            {
                Log.Write("Update", "Abruf ueber System-Proxy fehlgeschlagen (" + Log.Describe(ex) + "), versuche direkt");
            }
            using (var resp = NewRequest(url, timeoutMs, false).GetResponse())
            using (var s = resp.GetResponseStream()) consume(s);
        }

        static string DownloadString(string url)
        {
            string result = null;
            Fetch(url, SmallTimeoutMs, s => { using (var sr = new StreamReader(s)) result = sr.ReadToEnd(); });
            return result;
        }

        static void DownloadFile(string url, string target)
        {
            Fetch(url, ExeTimeoutMs, s =>
            {
                using (var fs = new FileStream(target, FileMode.Create, FileAccess.Write))
                {
                    var buf = new byte[81920];
                    int read;
                    while ((read = s.Read(buf, 0, buf.Length)) > 0) fs.Write(buf, 0, read);
                }
            });
        }

        // ----- Reine Logik (auch im Selbsttest) -----
        public static bool IsAllowedTestUrl(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            if (!value.StartsWith("http://localhost:", StringComparison.OrdinalIgnoreCase)
                && !value.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase)) return false;
            Uri u;
            if (!Uri.TryCreate(value, UriKind.Absolute, out u)) return false;
            if (u.Scheme != Uri.UriSchemeHttp || !string.IsNullOrEmpty(u.UserInfo)) return false;
            return u.Host == "localhost" || u.Host == "127.0.0.1";
        }

        static string GetBaseUrl()
        {
            string v = Environment.GetEnvironmentVariable(TestUrlEnv);
            if (string.IsNullOrEmpty(v)) return DefaultBaseUrl;
            if (!IsAllowedTestUrl(v))
            {
                Log.Write("Update", "Testschalter " + TestUrlEnv + " ignoriert (nur http://localhost:<port> oder http://127.0.0.1:<port> erlaubt): " + v);
                return DefaultBaseUrl;
            }
            if (!v.EndsWith("/")) v += "/";
            Log.Write("Update", "Testschalter aktiv, Basisadresse " + v);
            return v;
        }

        public static bool TryParseVersion(string s, out Version v)
        {
            v = null;
            if (s == null) return false;
            s = s.Trim();
            if (s.Length == 0) return false;
            foreach (char c in s) if (!(c >= '0' && c <= '9') && c != '.') return false;
            Version raw;
            if (!Version.TryParse(s, out raw)) return false;
            // 3.5 und 3.5.0 gleich behandeln
            v = new Version(raw.Major, raw.Minor, Math.Max(raw.Build, 0), Math.Max(raw.Revision, 0));
            return true;
        }

        public static bool IsNewer(Version remote, Version current)
        {
            return remote != null && current != null && remote > current;
        }

        public static bool IsNewer(string remote, string current)
        {
            Version r, c;
            return TryParseVersion(remote, out r) && TryParseVersion(current, out c) && IsNewer(r, c);
        }

        public static string ParseSha256(string text)
        {
            if (text == null) return null;
            string t = text.Trim().TrimStart('\uFEFF').Trim();
            int cut = t.IndexOfAny(new[] { ' ', '\t', '\r', '\n', '*' });
            if (cut >= 0) t = t.Substring(0, cut);
            if (t.Length != 64) return null;
            foreach (char c in t)
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return null;
            return t.ToLowerInvariant();
        }

        public static string ComputeSha256(string path)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            using (var fs = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
        }

        public static bool VerifyFileHash(string path, string expectedHashText)
        {
            try
            {
                string expected = ParseSha256(expectedHashText);
                return expected != null && File.Exists(path) && ComputeSha256(path) == expected;
            }
            catch { return false; }
        }

        // Testdatei anlegen, umbenennen, loeschen
        public static bool CanWriteDir(string dir)
        {
            string a = Path.Combine(dir, "LoginPilot.writetest.tmp");
            string b = a + "2";
            TryDelete(a); TryDelete(b);
            try
            {
                File.WriteAllText(a, "x");
                File.Move(a, b);
                File.Delete(b);
                return true;
            }
            catch (Exception ex)
            {
                Log.Write("Update", "Schreibprobe fehlgeschlagen: " + Log.Describe(ex));
                TryDelete(a); TryDelete(b);
                return false;
            }
        }

        static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    // ========== OPENVPN-PROFILSUCHE ==========
    public static class VpnProfiles
    {
        // Profilname = Wert nach "connect" bzw. "--connect" in VpnArgs, Endung .ovpn optional
        public static string ExtractProfileName(string vpnArgs)
        {
            var tokens = Tokenize(vpnArgs);
            for (int i = 0; i < tokens.Count - 1; i++)
            {
                if (tokens[i].TrimStart('-', '/').ToLowerInvariant() != "connect") continue;
                string name = NormalizeName(tokens[i + 1]);
                return name.Length > 0 ? name : null;
            }
            return null;
        }

        public static string NormalizeName(string name)
        {
            string n = (name ?? "").Trim().Trim('"').Trim();
            if (n.EndsWith(".ovpn", StringComparison.OrdinalIgnoreCase)) n = n.Substring(0, n.Length - 5);
            return n;
        }

        static List<string> Tokenize(string s)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(s)) return list;
            var cur = new System.Text.StringBuilder();
            bool inQuote = false, has = false;
            foreach (char c in s)
            {
                if (c == '"') { inQuote = !inQuote; has = true; continue; }
                if (!inQuote && char.IsWhiteSpace(c))
                {
                    if (has) { list.Add(cur.ToString()); cur.Length = 0; has = false; }
                    continue;
                }
                cur.Append(c); has = true;
            }
            if (has) list.Add(cur.ToString());
            return list;
        }

        // Globaler Ordner (HKLM config_dir, sonst <Installationsordner>\config) und Benutzerordner
        public static List<string> GetSearchDirs(string vpnCommand)
        {
            var dirs = new List<string>();
            string global = ReadRegValue(Registry.LocalMachine, @"SOFTWARE\OpenVPN", "config_dir");
            if (string.IsNullOrEmpty(global) && !string.IsNullOrEmpty(vpnCommand))
            {
                try
                {
                    string binDir = Path.GetDirectoryName(vpnCommand);
                    if (!string.IsNullOrEmpty(binDir))
                    {
                        string install = string.Equals(Path.GetFileName(binDir), "bin", StringComparison.OrdinalIgnoreCase)
                            ? Path.GetDirectoryName(binDir) : binDir;
                        if (!string.IsNullOrEmpty(install)) global = Path.Combine(install, "config");
                    }
                }
                catch { }
            }
            string user = ReadRegValue(Registry.CurrentUser, @"Software\OpenVPN-GUI", "config_dir");
            if (string.IsNullOrEmpty(user))
                user = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @"OpenVPN\config");
            AddDir(dirs, global);
            AddDir(dirs, user);
            return dirs;
        }

        static void AddDir(List<string> dirs, string d)
        {
            if (string.IsNullOrEmpty(d)) return;
            d = Environment.ExpandEnvironmentVariables(d).TrimEnd('\\', '/');
            foreach (var x in dirs) if (string.Equals(x, d, StringComparison.OrdinalIgnoreCase)) return;
            dirs.Add(d);
        }

        static string ReadRegValue(RegistryKey root, string sub, string name)
        {
            try
            {
                using (var k = root.OpenSubKey(sub, false))
                {
                    if (k == null) return null;
                    var v = k.GetValue(name);
                    return v != null ? v.ToString() : null;
                }
            }
            catch { return null; }
        }

        // Alle <name>.ovpn in den Ordnern samt Unterordnern (Gross-/Kleinschreibung egal)
        public static List<string> FindProfiles(string name, IEnumerable<string> dirs)
        {
            var hits = new List<string>();
            string wanted = NormalizeName(name);
            foreach (var d in dirs) Collect(d, wanted, hits, 0);
            return hits;
        }

        static void Collect(string dir, string wanted, List<string> hits, int depth)
        {
            if (depth > 10 || !Directory.Exists(dir)) return;
            try
            {
                foreach (var f in Directory.GetFiles(dir))
                {
                    if (!string.Equals(Path.GetExtension(f), ".ovpn", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.Equals(Path.GetFileNameWithoutExtension(f), wanted, StringComparison.OrdinalIgnoreCase)) continue;
                    bool dup = false;
                    foreach (var h in hits) if (string.Equals(h, f, StringComparison.OrdinalIgnoreCase)) dup = true;
                    if (!dup) hits.Add(f);
                }
                foreach (var sub in Directory.GetDirectories(dir)) Collect(sub, wanted, hits, depth + 1);
            }
            catch (Exception ex) { Log.Write("Verbindung", "Ordner nicht lesbar: " + dir + " (" + Log.Describe(ex) + ")"); }
        }
    }

    // ========== SELBSTTEST (LoginPilot.exe /selftest) ==========
    // Prueft ohne Netz und ohne Fenster die reine Logik mit erfundenen Daten.
    public static class SelfTest
    {
        static System.Text.StringBuilder _out;
        static int _fail, _total;

        static void Check(string name, bool ok)
        {
            _total++;
            if (!ok) _fail++;
            _out.AppendLine((ok ? "OK      " : "FEHLER  ") + name);
        }

        public static int Run()
        {
            _out = new System.Text.StringBuilder();
            _fail = 0; _total = 0;
            string root = Path.Combine(Path.GetTempPath(), "loginpilot-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                Log.SetPath(Path.Combine(root, "selftest.log"));
                _out.AppendLine("LoginPilot " + AutoUpdater.CurrentVersion + " Selbsttest " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));

                // Versionsvergleich
                Check("Version 3.10 > 3.9", AutoUpdater.IsNewer("3.10", "3.9"));
                Check("Version 3.9 nicht > 3.10", !AutoUpdater.IsNewer("3.9", "3.10"));
                Check("Version 3.5 > 3.4", AutoUpdater.IsNewer("3.5", "3.4"));
                Check("Version 3.5 nicht > 3.5", !AutoUpdater.IsNewer("3.5", "3.5"));
                Check("Version 3.5.1 > 3.5", AutoUpdater.IsNewer("3.5.1", "3.5"));
                Check("Version 3.5.0 nicht > 3.5", !AutoUpdater.IsNewer("3.5.0", "3.5"));
                Check("Version 4.0 > 3.99", AutoUpdater.IsNewer("4.0", "3.99"));
                Check("Version mit Zeilenumbruch '3.6\\r\\n' > 3.5", AutoUpdater.IsNewer("3.6\r\n", "3.5"));
                Version v;
                Check("Version 'abc' ungueltig", !AutoUpdater.TryParseVersion("abc", out v));
                Check("Version '3,5' ungueltig", !AutoUpdater.TryParseVersion("3,5", out v));
                Check("Version leer ungueltig", !AutoUpdater.TryParseVersion("", out v));
                Check("Version '3' ungueltig", !AutoUpdater.TryParseVersion("3", out v));
                Check("Ungueltige Server-Version loest kein Update aus", !AutoUpdater.IsNewer("<html>", "3.5"));

                // SHA-256
                string f = Path.Combine(root, "probe.bin");
                File.WriteAllBytes(f, System.Text.Encoding.ASCII.GetBytes("abc"));
                const string abc = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
                Check("SHA-256 passt", AutoUpdater.VerifyFileHash(f, abc + "\r\n"));
                Check("SHA-256 passt (Grossbuchstaben, mit Dateiname)", AutoUpdater.VerifyFileHash(f, abc.ToUpperInvariant() + " *LoginPilot.exe"));
                Check("SHA-256 passt nicht", !AutoUpdater.VerifyFileHash(f, abc.Substring(0, 63) + "0"));
                Check("SHA-256 Datei fehlt", !AutoUpdater.VerifyFileHash(Path.Combine(root, "fehlt.bin"), abc));
                Check("SHA-256 Hash-Text ungueltig", !AutoUpdater.VerifyFileHash(f, "kein-hash"));
                Check("SHA-256 Hash-Text leer", AutoUpdater.ParseSha256("") == null);

                // Profilsuche
                string g = Path.Combine(root, "global"), u = Path.Combine(root, "user");
                Directory.CreateDirectory(Path.Combine(g, "sub"));
                Directory.CreateDirectory(Path.Combine(u, "tief", "er"));
                File.WriteAllText(Path.Combine(g, "sub", "Alpha.ovpn"), "x");
                File.WriteAllText(Path.Combine(g, "alpha.txt"), "x");
                File.WriteAllText(Path.Combine(u, "beta.OVPN"), "x");
                File.WriteAllText(Path.Combine(g, "Gamma.ovpn"), "x");
                File.WriteAllText(Path.Combine(u, "tief", "er", "gamma.ovpn"), "x");
                var dirs = new List<string> { g, u, Path.Combine(root, "gibtsnicht") };
                Check("Profilsuche 0 Treffer", VpnProfiles.FindProfiles("Delta", dirs).Count == 0);
                Check("Profilsuche 1 Treffer im Unterordner, andere Schreibweise", VpnProfiles.FindProfiles("ALPHA", dirs).Count == 1);
                Check("Profilsuche Endung optional", VpnProfiles.FindProfiles("Beta.ovpn", dirs).Count == 1);
                Check("Profilsuche 2 Treffer (global + Benutzer)", VpnProfiles.FindProfiles("gamma", dirs).Count == 2);
                Check("Profilsuche zaehlt .txt nicht", VpnProfiles.FindProfiles("alpha", new List<string> { g }).Count == 1);

                // Profilname aus VpnArgs
                Check("VpnArgs '--command connect Buero'", VpnProfiles.ExtractProfileName("--command connect Buero") == "Buero");
                Check("VpnArgs '--connect \"Home Office.ovpn\"'", VpnProfiles.ExtractProfileName("--connect \"Home Office.ovpn\"") == "Home Office");
                Check("VpnArgs '--silent_connection 1 --connect test.OVPN'", VpnProfiles.ExtractProfileName("--silent_connection 1 --connect test.OVPN") == "test");
                Check("VpnArgs '--command connect' ohne Namen", VpnProfiles.ExtractProfileName("--command connect") == null);
                Check("VpnArgs '--command disconnect_all'", VpnProfiles.ExtractProfileName("--command disconnect_all") == null);
                Check("VpnArgs leer", VpnProfiles.ExtractProfileName("") == null);

                // Testschalter
                Check("Testschalter http://localhost:8080/ erlaubt", AutoUpdater.IsAllowedTestUrl("http://localhost:8080/"));
                Check("Testschalter http://127.0.0.1:9000 erlaubt", AutoUpdater.IsAllowedTestUrl("http://127.0.0.1:9000"));
                Check("Testschalter https://example.com/ abgelehnt", !AutoUpdater.IsAllowedTestUrl("https://example.com/"));
                Check("Testschalter http://localhost.example.com/ abgelehnt", !AutoUpdater.IsAllowedTestUrl("http://localhost.example.com/"));
                Check("Testschalter http://localhost:80@example.com/ abgelehnt", !AutoUpdater.IsAllowedTestUrl("http://localhost:80@example.com/"));
                Check("Testschalter leer abgelehnt", !AutoUpdater.IsAllowedTestUrl(""));

                // Protokoll-Rotation
                string lp = Path.Combine(root, "rot.log");
                Log.SetPath(lp);
                File.WriteAllText(lp, new string('a', (int)Log.MaxBytes + 10));
                Log.Write("Test", "nach Rotation");
                Check("Rotation: .1 angelegt", File.Exists(lp + ".1") && new FileInfo(lp + ".1").Length > Log.MaxBytes);
                Check("Rotation: neue Datei klein und mit Zeilenform", File.Exists(lp) && new FileInfo(lp).Length < 200
                    && System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(lp), @"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d \[Test\] nach Rotation"));
                File.WriteAllText(lp, new string('b', (int)Log.MaxBytes + 10));
                Log.Write("Test", "zweite Rotation");
                Check("Rotation: nur eine Generation (.1 ersetzt, kein .2)", File.ReadAllText(lp + ".1").StartsWith("b") && !File.Exists(lp + ".2"));
                Log.Write("Test", "klein");
                Check("Keine Rotation unter 300 KB", File.ReadAllText(lp).Contains("zweite Rotation"));

                // Benutzer-Autostart: Entscheidung ohne Registry
                string want = AutostartManager.BuildRunCommand(@"C:\Program Files\Login Pilot\LoginPilot.exe");
                Check("Autostart-Befehlszeile mit Leerzeichen im Pfad", want == "\"C:\\Program Files\\Login Pilot\\LoginPilot.exe\" /autostart");
                string[] curNames = { "Eintrag fehlt", "Eintrag stimmt", "falscher Pfad" };
                string[] curVals = { null, want, "\"C:\\Alt\\LoginPilot.exe\" /autostart" };
                var N = AutostartManager.UserAction.Nothing; var R = AutostartManager.UserAction.Remove;
                var exp = new AutostartManager.UserAction[] {
                    AutostartManager.UserAction.Set, N, AutostartManager.UserAction.Repair, // Aufgabe nein, abgeschaltet nein
                    N, R, R,  // Aufgabe nein, abgeschaltet ja
                    N, R, R,  // Aufgabe ja, abgeschaltet nein
                    N, R, R }; // Aufgabe ja, abgeschaltet ja
                foreach (bool task in new[] { false, true })
                    foreach (bool dis in new[] { false, true })
                        for (int i = 0; i < 3; i++)
                        {
                            var e = exp[(task ? 6 : 0) + (dis ? 3 : 0) + i];
                            Check("Autostart Aufgabe " + (task ? "ja" : "nein") + ", abgeschaltet " + (dis ? "ja" : "nein") + ", " + curNames[i] + " -> " + e,
                                AutostartManager.DecideUserAutostart(task, dis, curVals[i], want) == e);
                        }
                Check("Autostart Eintrag stimmt (andere Gross-/Kleinschreibung) -> Nothing", AutostartManager.DecideUserAutostart(false, false, want.ToUpperInvariant(), want) == N);
                Check("Autostart leerer Eintrag gilt als fehlend -> Set", AutostartManager.DecideUserAutostart(false, false, "", want) == AutostartManager.UserAction.Set);
            }
            catch (Exception ex)
            {
                _total++; _fail++;
                _out.AppendLine("FEHLER  Unerwartete Ausnahme: " + Log.Describe(ex));
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
            _out.AppendLine("Faelle: " + _total + ", Fehler: " + _fail);
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "loginpilot-selftest.txt"), _out.ToString()); } catch { }
            return _fail;
        }
    }

    // ========== AUTOSTART ==========
    public static class AutostartManager
    {
        const string TaskName = "LoginPilot_Autostart";

        // ---- Autostart je Benutzer (HKCU Run-Schluessel, ohne Adminrechte) ----
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunValue = "LoginPilot";
        const string SettingsKey = @"Software\LoginPilot";
        const string DisabledValue = "AutostartDisabled";

        public enum UserAction { Nothing, Set, Repair, Remove }

        // Reine Entscheidung ohne Registry-Zugriff (im Selbsttest geprueft)
        public static UserAction DecideUserAutostart(bool taskExists, bool disabled, string current, string desired)
        {
            bool has = !string.IsNullOrEmpty(current);
            if (taskExists || disabled) return has ? UserAction.Remove : UserAction.Nothing;
            if (!has) return UserAction.Set;
            return string.Equals(current.Trim(), desired, StringComparison.OrdinalIgnoreCase) ? UserAction.Nothing : UserAction.Repair;
        }

        public static string BuildRunCommand(string exePath) { return "\"" + exePath + "\" /autostart"; }

        public static bool IsUserAutostartEnabled()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(SettingsKey, false))
                {
                    object v = k == null ? null : k.GetValue(DisabledValue);
                    return !(v is int && (int)v == 1);
                }
            }
            catch { return true; }
        }

        // Setzt, repariert oder entfernt den Run-Eintrag; Fehler werden nur protokolliert
        public static string EnsureUserAutostart()
        {
            string result;
            try
            {
                bool task = IsInstalled();
                bool disabled = !IsUserAutostartEnabled();
                string desired = BuildRunCommand(Application.ExecutablePath);
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    string current = k.GetValue(RunValue) as string;
                    switch (DecideUserAutostart(task, disabled, current, desired))
                    {
                        case UserAction.Set: k.SetValue(RunValue, desired); result = "Autostart-Eintrag gesetzt: " + desired; break;
                        case UserAction.Repair: k.SetValue(RunValue, desired); result = "Autostart-Eintrag repariert: " + current + " -> " + desired; break;
                        case UserAction.Remove: k.DeleteValue(RunValue, false); result = "Autostart-Eintrag entfernt (" + (task ? "geplante Aufgabe vorhanden" : "abgeschaltet") + ")"; break;
                        default: result = task ? "Autostart-Eintrag uebersprungen (geplante Aufgabe vorhanden)" : disabled ? "Autostart fuer diesen Benutzer abgeschaltet" : "Autostart-Eintrag stimmt"; break;
                    }
                }
            }
            catch (Exception ex) { result = "Autostart-Eintrag Fehler: " + Log.Describe(ex); }
            Log.Write("Autostart", result);
            return result;
        }

        public static void SetUserAutostart(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(SettingsKey))
                {
                    if (on) k.DeleteValue(DisabledValue, false);
                    else k.SetValue(DisabledValue, 1, RegistryValueKind.DWord);
                }
                Log.Write("Autostart", "Autostart fuer diesen Benutzer " + (on ? "eingeschaltet" : "abgeschaltet"));
            }
            catch (Exception ex) { Log.Write("Autostart", "Autostart-Schalter Fehler: " + Log.Describe(ex)); }
            EnsureUserAutostart();
        }

        // LoginPilot.exe /autostartcheck: nur EnsureUserAutostart, ohne Fenster und Mutex
        public static int RunCheckHeadless()
        {
            string r = EnsureUserAutostart();
            try { Console.WriteLine(r); } catch { }
            return 0;
        }

        // Startup-Ordner-Pfade (nur noch fuer Altbestand-Bereinigung)
        static string StartupFolder { get { return Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup); } }
        static string LnkPath { get { return Path.Combine(StartupFolder, "LoginPilot.lnk"); } }
        static string BatPath { get { return Path.Combine(StartupFolder, "LoginPilot.bat"); } }

        public static bool IsInstalled()
        {
            // Scheduled Task pruefen (neue Methode)
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("schtasks.exe",
                    "/Query /TN \"" + TaskName + "\" /FO LIST")
                { CreateNoWindow = true, UseShellExecute = false,
                  RedirectStandardOutput = true, RedirectStandardError = true };
                var p = System.Diagnostics.Process.Start(psi);
                p.WaitForExit(3000);
                if (p.ExitCode == 0) return true;
            }
            catch { }
            // Fallback: alter Startup-Ordner-Eintrag
            return File.Exists(LnkPath) || File.Exists(BatPath);
        }

        public static bool InstallSimple()
        {
            try
            {
                // Alte Startup-Ordner-Eintraege aufraemen falls vorhanden
                try { if (File.Exists(BatPath)) File.Delete(BatPath); } catch { }
                try { if (File.Exists(LnkPath)) File.Delete(LnkPath); } catch { }

                // Scheduled Task anlegen:
                // - AtLogon: startet fuer jeden User beim Login
                // - HIGHEST: hoehere Startprioritat als normale Startup-Programme
                // - DELAY PT10S: 10 Sekunden nach Login (gibt Windows-Shell Zeit zum Laden,
                //   aber LoginPilot startet trotzdem deutlich vor manuellen Startup-Eintraegen)
                string exePath = Application.ExecutablePath;
                string xml = "<?xml version=\"1.0\" encoding=\"UTF-16\"?>"
                    + "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">"
                    + "<Triggers><LogonTrigger><Enabled>true</Enabled>"
                    + "<Delay>PT10S</Delay>"
                    + "</LogonTrigger></Triggers>"
                    + "<Principals><Principal id=\"Author\">"
                    + "<GroupId>S-1-5-32-545</GroupId>"  // Gruppe "Benutzer" - alle lokalen User
                    + "<RunLevel>LeastPrivilege</RunLevel>"
                    + "</Principal></Principals>"
                    + "<Settings>"
                    + "<MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>"
                    + "<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>"
                    + "<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>"
                    + "<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>"
                    + "<Priority>4</Priority>"  // Windows-Prioritaet 4 = AboveNormal
                    + "</Settings>"
                    + "<Actions><Exec>"
                    + "<Command>" + exePath + "</Command>"
                    + "</Exec></Actions>"
                    + "</Task>";

                // XML in Temp-Datei schreiben, dann per schtasks importieren
                string tmpXml = Path.Combine(Path.GetTempPath(), "loginpilot_task.xml");
                File.WriteAllText(tmpXml, xml, System.Text.Encoding.Unicode);

                var psi = new System.Diagnostics.ProcessStartInfo("schtasks.exe",
                    "/Create /TN \"" + TaskName + "\" /XML \"" + tmpXml + "\" /F")
                { CreateNoWindow = true, UseShellExecute = false,
                  RedirectStandardOutput = true, RedirectStandardError = true };
                var proc = System.Diagnostics.Process.Start(psi);
                proc.WaitForExit(10000);

                try { File.Delete(tmpXml); } catch { }

                return proc.ExitCode == 0;
            }
            catch { return false; }
        }

        public static bool Uninstall()
        {
            bool ok = true;
            // Scheduled Task entfernen
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("schtasks.exe",
                    "/Delete /TN \"" + TaskName + "\" /F")
                { CreateNoWindow = true, UseShellExecute = false,
                  RedirectStandardOutput = true, RedirectStandardError = true };
                var proc = System.Diagnostics.Process.Start(psi);
                proc.WaitForExit(5000);
                if (proc.ExitCode != 0) ok = false;
            }
            catch { ok = false; }
            // Alte Startup-Ordner-Eintraege ebenfalls entfernen (Altbestand)
            try { if (File.Exists(LnkPath)) File.Delete(LnkPath); } catch { }
            try { if (File.Exists(BatPath)) File.Delete(BatPath); } catch { }
            return ok;
        }
    }

    // ========== FARBEN (Theme) ==========
    public static class Clr
    {
        public static bool IsDark = true;

        public static Color Bg, Card, CardHi, Brd, T1, T2, Inp;
        public static Color Grn = Color.FromArgb(46, 204, 113);
        public static Color GrnD = Color.FromArgb(30, 140, 78);
        public static Color GrnHi = Color.FromArgb(60, 220, 130);
        public static Color Red = Color.FromArgb(231, 76, 60);
        public static Color RedD = Color.FromArgb(160, 50, 38);
        public static Color RedHi = Color.FromArgb(245, 100, 85);
        public static Color Blu = Color.FromArgb(52, 152, 219);
        public static Color BluD = Color.FromArgb(35, 120, 180);
        public static Color BluHi = Color.FromArgb(75, 175, 235);
        public static Color Org = Color.FromArgb(243, 156, 18);
        public static Color OrgD = Color.FromArgb(180, 115, 10);
        public static Color OrgHi = Color.FromArgb(255, 175, 40);

        static Clr() { SetDark(); }

        public static void SetDark()
        {
            IsDark = true;
            Bg = Color.FromArgb(25, 27, 33);
            Card = Color.FromArgb(38, 40, 48);
            CardHi = Color.FromArgb(50, 53, 65);
            Brd = Color.FromArgb(58, 60, 70);
            T1 = Color.FromArgb(238, 238, 243);
            T2 = Color.FromArgb(155, 158, 168);
            Inp = Color.FromArgb(30, 32, 39);

            Grn = Color.FromArgb(46, 204, 113);
            GrnD = Color.FromArgb(30, 140, 78);
            GrnHi = Color.FromArgb(60, 220, 130);
            Red = Color.FromArgb(231, 76, 60);
            RedD = Color.FromArgb(160, 50, 38);
            RedHi = Color.FromArgb(245, 100, 85);
            Blu = Color.FromArgb(52, 152, 219);
            BluD = Color.FromArgb(35, 120, 180);
            BluHi = Color.FromArgb(75, 175, 235);
            Org = Color.FromArgb(243, 156, 18);
            OrgD = Color.FromArgb(180, 115, 10);
            OrgHi = Color.FromArgb(255, 175, 40);
        }

        public static void SetLight()
        {
            IsDark = false;
            Bg = Color.FromArgb(243, 244, 246);
            Card = Color.FromArgb(255, 255, 255);
            CardHi = Color.FromArgb(238, 240, 244);
            Brd = Color.FromArgb(210, 214, 220);
            T1 = Color.FromArgb(40, 44, 52);
            T2 = Color.FromArgb(108, 114, 128);
            Inp = Color.FromArgb(249, 250, 251);

            // Gedaempfte Farben fuer Light-Theme
            Grn = Color.FromArgb(34, 139, 94);
            GrnD = Color.FromArgb(30, 120, 82);
            GrnHi = Color.FromArgb(40, 155, 105);
            Red = Color.FromArgb(180, 62, 52);
            RedD = Color.FromArgb(158, 55, 45);
            RedHi = Color.FromArgb(195, 72, 62);
            Blu = Color.FromArgb(45, 112, 180);
            BluD = Color.FromArgb(38, 98, 160);
            BluHi = Color.FromArgb(55, 128, 198);
            Org = Color.FromArgb(182, 120, 20);
            OrgD = Color.FromArgb(160, 105, 15);
            OrgHi = Color.FromArgb(198, 135, 30);
        }
    }

    // ========== STYLED BUTTON ==========
    public class SButton : Control
    {
        public Color BgNormal { get; set; }
        public Color BgHover { get; set; }
        public bool IsActive { get; set; }
        bool _hover;
        ToolTip _tt;

        public SButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            ForeColor = Clr.T1; BgNormal = Clr.Blu; BgHover = Clr.BluHi;
            IsActive = false; Cursor = Cursors.Hand; Height = 36;
            _tt = new ToolTip();
        }

        public void SetTooltip(string text) { _tt.SetToolTip(this, text); }
        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            var path = RR(r, 8);
            using (var br = new SolidBrush(_hover ? BgHover : BgNormal)) g.FillPath(br, path);
            if (IsActive)
            {
                Color ac = Clr.IsDark ? Color.White : Color.FromArgb(60, 65, 75);
                using (var pen = new Pen(ac, 2.5f)) g.DrawPath(pen, RR(new Rectangle(1, 1, Width - 3, Height - 3), 8));
            }
            else if (_hover)
                using (var pen = new Pen(Color.FromArgb(80, 255, 255, 255), 1f)) g.DrawPath(pen, RR(new Rectangle(1, 1, Width - 3, Height - 3), 8));
            TextRenderer.DrawText(g, Text, Font, r, ForeColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        static GraphicsPath RR(Rectangle r, int rad)
        {
            var p = new GraphicsPath(); int d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure(); return p;
        }
    }

    // ========== HAUPTFENSTER ==========
    public class MainForm : Form
    {
        const int W = 440, M = 25, CW = 390, SCW = 368; // SCW = Config-Breite abzgl. Scrollbar

        AppConfig _cfg;
        bool _configAllowed;
        bool _isFirstStart;
        NotifyIcon _tray;
        ContextMenuStrip _trayMenu;
        SButton _btnTrennen;
        Icon _appIcon;

        Panel _mainPage, _cfgPage, _statusIndicator;
        PictureBox _logoBox;
        ComboBox _cmbProfile;
        SButton _btnAn, _btnAus, _btnAuto, _btnWts, _btnSettings;
        Label _lblStatus, _lblStatusDetail, _lblProxy, _lblExceptions, _lblNetwork, _lblStandort, _lblWtsInfo;

        ListBox _lstProfiles;
        SButton _btnAdd, _btnRemove, _btnSave, _btnBack, _btnBrowseLogo;
        Label _lblAutostartHint;
        CheckBox _chkUserAutostart;
        CheckBox _chkAutoDetect, _chkAutoConnect, _chkLockConfig, _chkAutostart, _chkStartMin, _chkEnableRdp, _chkEnableVpn, _chkHomeOffice;
        TextBox _txtName, _txtServer, _txtPort, _txtExceptions, _txtSubnet, _txtRdp, _txtLogo, _txtRdpOff, _txtVpnCmd, _txtVpnArgs;
        Panel _pnlRdpSettings, _pnlVpnSettings;

        readonly System.Threading.SynchronizationContext _ui;
        Timer _restartTimer;

        public MainForm(bool configMode, bool justUpdated)
        {
            _cfg = AppConfig.Load();
            _isFirstStart = _cfg.IsFirstStart;
            _configAllowed = configMode || !_cfg.ConfigLocked;
            if (_cfg.DarkTheme) Clr.SetDark(); else Clr.SetLight();
            try { string p = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "loginpilot_icon.ico"); if (File.Exists(p)) _appIcon = new Icon(p); } catch { }

            // v3.3: Self-Healing - alten WinHTTP-Proxy bereinigen falls noch von v3.2 oder einem frueheren Setup-Skript vorhanden
            ProxyManager.SyncWinHttpWithUserProxy();

            InitForm(); InitTray(); BuildMainPage(); BuildConfigPage(); LoadLogo(); UpdateMainLayout();
            InitNetworkWatcher();

            if (_isFirstStart)
            {
                // Erststart -> direkt Einstellungen zeigen
                ShowConfig();
            }
            else
            {
                ApplyLastMode();
                if (_cfg.StartMinimized) { WindowState = FormWindowState.Minimized; ShowInTaskbar = false; Visible = false; }
            }

            // Updater meldet sich aus dem Hintergrund-Thread -> auf den UI-Thread umleiten
            _ui = System.Threading.SynchronizationContext.Current;
            AutoUpdater.Installed += v => PostUi(() => OnUpdateInstalled(v));
            AutoUpdater.Notify += text => PostUi(() => ShowTrayInfo(text));
            if (justUpdated)
            {
                var hint = new Timer { Interval = 3000 };
                hint.Tick += (s, e) => { hint.Stop(); hint.Dispose(); ShowTrayInfo("LoginPilot wurde auf Version " + AutoUpdater.CurrentVersion + " aktualisiert"); };
                hint.Start();
            }
        }

        void PostUi(Action a)
        {
            try { if (_ui != null) _ui.Post(_ => { try { a(); } catch (Exception ex) { Log.Write("Fehler", Log.Describe(ex)); } }, null); }
            catch { }
        }

        void ShowTrayInfo(string text)
        {
            Log.Write("Hinweis", text);
            try { _tray.ShowBalloonTip(8000, "LoginPilot", text, ToolTipIcon.Info); } catch { }
        }

        // ========== NEUSTART NACH UPDATE ==========
        // Nie waehrend eines laufenden Verbindungsvorgangs, sondern danach.
        void OnUpdateInstalled(string version)
        {
            Log.Write("Update", "Neustart auf Version " + version + " vorgemerkt");
            TryRestartForUpdate();
        }

        void TryRestartForUpdate()
        {
            if (_rdpLaunchInProgress)
            {
                if (_restartTimer == null)
                {
                    Log.Write("Update", "Verbindungsvorgang laeuft, Neustart wird verschoben");
                    _restartTimer = new Timer { Interval = 2000 };
                    _restartTimer.Tick += (s, e) => TryRestartForUpdate();
                    _restartTimer.Start();
                }
                return;
            }
            if (_restartTimer != null) { _restartTimer.Stop(); _restartTimer.Dispose(); _restartTimer = null; }
            try { System.Diagnostics.Process.Start(Application.ExecutablePath, "/updated"); }
            catch (Exception ex) { Log.Write("Update", "Neustart fehlgeschlagen: " + Log.Describe(ex)); return; }
            Log.Write("Update", "Neue Instanz gestartet, alte Instanz beendet sich");
            try { _tray.Visible = false; _tray.Dispose(); } catch { }
            Program.ReleaseSingleInstance();
            Application.Exit();
        }

        void OpenLog()
        {
            Log.Write("Start", "Protokoll geoeffnet");
            try { System.Diagnostics.Process.Start("notepad.exe", "\"" + Log.FilePath + "\""); }
            catch (Exception ex) { MessageBox.Show("Protokoll konnte nicht ge\u00f6ffnet werden:\n" + Log.FilePath + "\n\n" + ex.Message, "LoginPilot", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        // Meldungsfenster im Vordergrund mit zwei Knoepfen. true = erster Knopf.
        bool AskChoice(string title, string text, string yesText, string noText)
        {
            using (var f = new Form())
            {
                f.Text = title;
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.MaximizeBox = false; f.MinimizeBox = false;
                f.StartPosition = FormStartPosition.CenterScreen;
                f.TopMost = true;
                f.ShowInTaskbar = true;
                f.Font = new Font("Segoe UI", 9.5f);
                if (_appIcon != null) f.Icon = _appIcon;
                var lbl = new Label { Text = text, AutoSize = true, MaximumSize = new Size(520, 0), Location = new Point(16, 16) };
                f.Controls.Add(lbl);
                Size ps = lbl.PreferredSize;
                int y = 16 + ps.Height + 20;
                var no = new Button { Text = noText, DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(110, 30) };
                var yes = new Button { Text = yesText, DialogResult = DialogResult.OK, AutoSize = true, MinimumSize = new Size(140, 30) };
                f.Controls.Add(no); f.Controls.Add(yes);
                int width = Math.Max(ps.Width + 32, 340);
                no.Location = new Point(width - 16 - no.PreferredSize.Width, y);
                yes.Location = new Point(no.Left - 10 - yes.PreferredSize.Width, y);
                f.ClientSize = new Size(width, y + 30 + 16);
                f.CancelButton = no;
                f.Shown += (s, e) => { f.Activate(); SetForegroundWindow(f.Handle); };
                return f.ShowDialog() == DialogResult.OK;
            }
        }

        // Prueft vor dem Connect, ob das OpenVPN-Profil genau einmal vorhanden ist. false = nicht verbinden.
        bool CheckVpnProfile(int gen)
        {
            string name = VpnProfiles.ExtractProfileName(_cfg.VpnArgs);
            if (name == null) { Log.Write("Verbindung", "Profilname aus VPN-Argumenten nicht ermittelbar, Profilpruefung uebersprungen"); return true; }
            var dirs = VpnProfiles.GetSearchDirs(_cfg.VpnCommand);
            var hits = VpnProfiles.FindProfiles(name, dirs);
            Log.Write("Verbindung", "Profilpruefung '" + name + "': " + hits.Count + " Treffer in " + string.Join("; ", dirs.ToArray())
                + (hits.Count > 0 ? " -> " + string.Join("; ", hits.ToArray()) : ""));
            if (hits.Count == 1) return true;
            if (hits.Count == 0)
            {
                EndLaunch("\u26a0 OpenVPN-Profil nicht gefunden", Clr.Red, false);
                MessageBox.Show("OpenVPN-Profil \u201e" + name + "\u201c wurde nicht gefunden.\n\nDurchsuchte Ordner (mit Unterordnern):\n" + string.Join("\n", dirs.ToArray()),
                    "Arbeitsplatz", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            bool go = AskChoice("OpenVPN-Profil",
                "Das Profil ist mehrfach vorhanden. OpenVPN verwendet dann nur eines oder keines. Bitte IT informieren.\n\nGefundene Dateien:\n"
                + string.Join("\n", hits.ToArray()), "Trotzdem verbinden", "Abbrechen");
            if (gen != _launchGen) return false;
            if (!go) { EndLaunch("OpenVPN-Profil mehrfach vorhanden \u2013 abgebrochen", Clr.T2, false); return false; }
            Log.Write("Verbindung", "Profil mehrfach vorhanden, Nutzer verbindet trotzdem");
            return true;
        }

        Label AL(string text, Font font, Color color, int x, int y)
        { return new Label { Text = text, Font = font, ForeColor = color, BackColor = Color.Transparent, Location = new Point(x, y), AutoSize = true }; }

        TextBox TB(int x, int y, int w)
        { return new TextBox { Location = new Point(x, y), Size = new Size(w, 26), BorderStyle = BorderStyle.FixedSingle, BackColor = Clr.Inp, ForeColor = Clr.T1, Font = new Font("Segoe UI", 10f) }; }

        CheckBox CB(string text, int x, int y, bool chk)
        { return new CheckBox { Text = "  " + text, Location = new Point(x, y), Size = new Size(CW, 22), ForeColor = Clr.T1, Font = new Font("Segoe UI", 9f), BackColor = Clr.Bg, Checked = chk }; }

        void InitForm()
        {
            Text = "LoginPilot";
            Size = new Size(W, 870); MinimumSize = new Size(W, 500); MaximumSize = new Size(W, 920);
            FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen; BackColor = Clr.Bg;
            KeyPreview = true;
            KeyPress += (s, e) =>
            {
                if (e.KeyChar == '#')
                {
                    _configAllowed = !_configAllowed;
                    _btnSettings.Visible = _configAllowed;
                    e.Handled = true;
                }
            };
            if (_appIcon != null) Icon = _appIcon;
        }

        void ApplyLastMode()
        {
            // Gespeichertes Profil im Dropdown waehlen
            if (!string.IsNullOrEmpty(_cfg.LastProfileName))
                for (int i = 0; i < _cfg.Profiles.Count; i++)
                    if (_cfg.Profiles[i].Name == _cfg.LastProfileName) { _cmbProfile.SelectedIndex = i; break; }

            string mode = (_cfg.LastMode ?? "").ToLower();

            // Pruefen ob gewaehltes Profil ein HomeOffice-Profil ist
            ProxyProfile selectedProfile = null;
            if (_cmbProfile.SelectedIndex >= 0 && _cmbProfile.SelectedIndex < _cfg.Profiles.Count)
                selectedProfile = _cfg.Profiles[_cmbProfile.SelectedIndex];

            if (mode == "on" && selectedProfile != null && !selectedProfile.IsHomeOffice)
            {
                ProxyManager.Enable(selectedProfile); SetActive(_btnAn);
            }
            else if (mode == "off" || (selectedProfile != null && selectedProfile.IsHomeOffice))
            {
                ProxyManager.Disable(); SetActive(_btnAus);
            }
            else
            {
                SetActive(_btnAuto); AutoDetect(); return; // AutoDetect ruft selbst RefreshStatus etc. auf
            }
            RefreshStatus(); UpdateTrayIcon(); UpdateWtsInfo();
        }

        void SaveLast(string mode, string name) { _cfg.LastMode = mode; _cfg.LastProfileName = name; _cfg.Save(); }

        // Dynamische Fensterhöhe je nach Features
        void UpdateMainLayout()
        {
            bool showRdp = _cfg.EnableRdp;
            _btnWts.Visible = showRdp;
            _lblWtsInfo.Visible = showRdp;

            int baseY = 458; // nach Standort-Label
            int y = baseY + 20;

            if (showRdp)
            {
                _btnWts.Top = y; _btnTrennen.Top = y; y += 50;
                _lblWtsInfo.Top = y; y += 28;
            }

            _btnSettings.Top = y; y += 42;

            // Theme-Button folgt
            foreach (Control c in _mainPage.Controls)
                if (c is SButton && c != _btnAn && c != _btnAus && c != _btnAuto && c != _btnWts && c != _btnSettings && c.Tag != null && c.Tag.ToString() == "theme")
                    c.Top = y;
            y += 40;

            // Version Label
            foreach (Control c in _mainPage.Controls)
                if (c.Tag != null && c.Tag.ToString() == "version")
                    c.Top = y;

            int formH = y + 60;
            if (formH < 500) formH = 500;
            Size = new Size(W, formH);
            MinimumSize = new Size(W, formH);
            MaximumSize = new Size(W, formH + 50);
            UpdateWtsInfo();
        }

        // ========== TRAY ==========
        void InitTray()
        {
            _trayMenu = new ContextMenuStrip { BackColor = Clr.Card, ForeColor = Clr.T1 };
            _trayMenu.Renderer = new DarkRenderer();
            RebuildTrayMenu();
            _tray = new NotifyIcon { Text = "LoginPilot", Icon = MkTrayIcon(Clr.T2, ""), ContextMenuStrip = _trayMenu, Visible = true };
            _tray.DoubleClick += (s, e) => { Show(); ShowInTaskbar = true; WindowState = FormWindowState.Normal; BringToFront(); };
        }

        void RebuildTrayMenu()
        {
            _trayMenu.Items.Clear();
            foreach (var pr in _cfg.Profiles)
            {
                var p = pr;
                if (p.IsHomeOffice)
                    _trayMenu.Items.Add("\u2302  " + p.Name, null, (s, e) => { ProxyManager.Disable(); SaveLast("off", p.Name); RefreshStatus(); UpdateTrayIcon(); UpdateWtsInfo(); });
                else
                    _trayMenu.Items.Add("\u2713  " + p.Name, null, (s, e) => { ProxyManager.Enable(p); SaveLast("on", p.Name); RefreshStatus(); UpdateTrayIcon(); UpdateWtsInfo(); });
            }
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add("\u2298  Proxy AUS", null, (s, e) => { ProxyManager.Disable(); SaveLast("off", ""); RefreshStatus(); UpdateTrayIcon(); UpdateWtsInfo(); });
            _trayMenu.Items.Add("\u26a1  Automatik", null, (s, e) => { SaveLast("auto", ""); AutoDetect(); });
            if (_cfg.EnableRdp)
            {
                _trayMenu.Items.Add(new ToolStripSeparator());
                _trayMenu.Items.Add("\u25b6  Arbeitsplatz starten", null, (s, e) => { Log.Write("Verbindung", "Tray: Arbeitsplatz starten"); LaunchWts(); });
            }
            if (_cfg.EnableVpn)
            {
                _trayMenu.Items.Add("\u23cf  VPN trennen", null, (s, e) => DisconnectVpn("Tray"));
            }
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add("Protokoll \u00f6ffnen", null, (s, e) => OpenLog());
            _trayMenu.Items.Add("\u00d6ffnen", null, (s, e) => { Show(); ShowInTaskbar = true; WindowState = FormWindowState.Normal; BringToFront(); });
            _trayMenu.Items.Add("Beenden", null, (s, e) => { _tray.Visible = false; Application.Exit(); });
        }

        // ========== HAUPTSEITE ==========
        void BuildMainPage()
        {
            _mainPage = new Panel { Dock = DockStyle.Fill, BackColor = Clr.Bg };
            Controls.Add(_mainPage);

            _logoBox = new PictureBox { Location = new Point(145, 8), Size = new Size(150, 50), SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Transparent };
            _mainPage.Controls.Add(_logoBox);

            var t = AL("LoginPilot", new Font("Segoe UI", 18f, FontStyle.Bold), Clr.T1, 0, 15);
            t.AutoSize = false; t.Size = new Size(W, 35); t.TextAlign = ContentAlignment.MiddleCenter;
            _mainPage.Controls.Add(t);

            var s = AL("Proxy, VPN & Arbeitsplatz Manager", new Font("Segoe UI", 9.5f), Clr.T2, 0, 52);
            s.AutoSize = false; s.Size = new Size(W, 22); s.TextAlign = ContentAlignment.MiddleCenter;
            _mainPage.Controls.Add(s);

            // Status Card
            var card = new Panel { Location = new Point(M, 88), Size = new Size(CW, 150), BackColor = Clr.Card };
            _mainPage.Controls.Add(card);
            _statusIndicator = new Panel { Location = new Point(0, 0), Size = new Size(6, 150) };
            card.Controls.Add(_statusIndicator);
            card.Controls.Add(AL("STATUS", new Font("Segoe UI", 8f, FontStyle.Bold), Clr.T2, 20, 12));
            _lblStatus = AL("Proxy AUS", new Font("Segoe UI", 15f, FontStyle.Bold), Clr.Red, 20, 36);
            card.Controls.Add(_lblStatus);
            _lblStatusDetail = AL("", new Font("Segoe UI", 9.5f), Clr.T2, 20, 70);
            card.Controls.Add(_lblStatusDetail);
            _lblProxy = AL("", new Font("Segoe UI", 9.5f), Clr.T2, 20, 93);
            card.Controls.Add(_lblProxy);
            _lblExceptions = AL("", new Font("Segoe UI", 9.5f), Clr.T2, 20, 116);
            card.Controls.Add(_lblExceptions);

            // Netzwerk Card
            var net = new Panel { Location = new Point(M, 252), Size = new Size(CW, 50), BackColor = Clr.Card };
            _mainPage.Controls.Add(net);
            net.Controls.Add(AL("NETZWERK", new Font("Segoe UI", 8f, FontStyle.Bold), Clr.T2, 15, 6));
            _lblNetwork = AL("", new Font("Segoe UI", 9.5f), Clr.T1, 15, 28);
            net.Controls.Add(_lblNetwork);

            // Standort
            _mainPage.Controls.Add(AL("STANDORT W\u00c4HLEN", new Font("Segoe UI", 8f, FontStyle.Bold), Clr.T2, M, 320));

            _cmbProfile = new ComboBox
            {
                Location = new Point(M, 342), Size = new Size(CW, 36),
                DropDownStyle = ComboBoxStyle.DropDownList, BackColor = Clr.Inp, ForeColor = Clr.T1,
                FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI", 11f),
                DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 28
            };
            _cmbProfile.DrawItem += (snd, ev) =>
            {
                if (ev.Index < 0) return;
                ev.Graphics.FillRectangle((ev.State & DrawItemState.Selected) != 0 ? new SolidBrush(Clr.CardHi) : new SolidBrush(Clr.Inp), ev.Bounds);
                TextRenderer.DrawText(ev.Graphics, _cmbProfile.Items[ev.Index].ToString(), ev.Font, ev.Bounds, Clr.T1, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            };
            PopulateCombo();
            _mainPage.Controls.Add(_cmbProfile);

            // Proxy Buttons
            int by = 400, bw = 120, bh = 44;
            _btnAn = new SButton { Text = "\u25cf PROXY EIN", Location = new Point(M, by), Size = new Size(bw, bh) };
            _btnAn.SetTooltip("Proxy mit gew\u00e4hltem Standort einschalten");
            _btnAn.Click += BtnAn_Click;
            _mainPage.Controls.Add(_btnAn);

            _btnAus = new SButton { Text = "\u25cb PROXY AUS", Location = new Point(M + bw + 12, by), Size = new Size(bw, bh) };
            _btnAus.SetTooltip("Proxy ausschalten (Homeoffice)");
            _btnAus.Click += BtnAus_Click;
            _mainPage.Controls.Add(_btnAus);

            _btnAuto = new SButton { Text = "\u26a1 AUTO", Location = new Point(M + 2 * (bw + 12), by), Size = new Size(bw + 2, bh) };
            _btnAuto.SetTooltip("Standort automatisch erkennen");
            _btnAuto.Click += (sn, ev) => { SetActive(_btnAuto); SaveLast("auto", ""); AutoDetect(); };
            _mainPage.Controls.Add(_btnAuto);
            ApplyProxyButtonTheme();

            _lblStandort = AL("", new Font("Segoe UI", 9.5f), Clr.T2, M, 458);
            _lblStandort.AutoSize = false; _lblStandort.Size = new Size(CW, 22); _lblStandort.TextAlign = ContentAlignment.MiddleCenter;
            _mainPage.Controls.Add(_lblStandort);

            // WTS Button (Position wird dynamisch durch UpdateMainLayout gesetzt)
            _btnWts = new SButton
            {
                Text = "\u25b6  ARBEITSPLATZ STARTEN",
                Location = new Point(M, 498),
                Size = new Size(CW, 44),
                BgNormal = Clr.OrgD,
                BgHover = Clr.OrgHi,
                Font = new Font("Segoe UI", 10f, FontStyle.Bold)
            };
            _btnWts.SetTooltip("Passende RDP-Verbindung starten");
            _wtsClickHandler = (sn, ev) => OnWtsButtonClick();
            _btnWts.Click += _wtsClickHandler;
            _mainPage.Controls.Add(_btnWts);

            // Trennen (nur sichtbar, solange das VPN steht)
            _btnTrennen = new SButton
            {
                Text = "\u23cf  Trennen",
                Location = new Point(M + CW - 110, 498),
                Size = new Size(110, 44),
                BgNormal = Clr.Card,
                BgHover = Clr.CardHi,
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                Visible = false
            };
            _btnTrennen.SetTooltip("VPN-Verbindung beenden");
            _btnTrennen.Click += (sn, ev) => DisconnectVpn("Knopf");
            _mainPage.Controls.Add(_btnTrennen);

            _lblWtsInfo = AL("", new Font("Segoe UI", 8.5f), Clr.T2, M, 548);
            _lblWtsInfo.AutoSize = false; _lblWtsInfo.Size = new Size(CW, 20); _lblWtsInfo.TextAlign = ContentAlignment.MiddleCenter;
            _mainPage.Controls.Add(_lblWtsInfo);

            // Einstellungen
            _btnSettings = new SButton { Text = "\u2699  Einstellungen", Location = new Point(M, 578), Size = new Size(CW, 40), BgNormal = Clr.Card, BgHover = Clr.CardHi, Font = new Font("Segoe UI", 9.5f) };
            _btnSettings.Visible = _configAllowed;
            _btnSettings.Click += (sn, ev) => ShowConfig();
            _mainPage.Controls.Add(_btnSettings);

            // Theme Toggle
            var btnTheme = new SButton
            {
                Text = Clr.IsDark ? "\u2600  Helles Design" : "\u263d  Dunkles Design",
                Location = new Point(M, 620),
                Size = new Size(CW, 36),
                BgNormal = Clr.Card,
                BgHover = Clr.CardHi,
                Font = new Font("Segoe UI", 9f),
                Tag = "theme"
            };
            btnTheme.Click += (sn, ev) =>
            {
                _cfg.DarkTheme = !_cfg.DarkTheme;
                _cfg.Save();
                MessageBox.Show("Das Design wird beim n\u00e4chsten Start von LoginPilot angewendet.", "Design", MessageBoxButtons.OK, MessageBoxIcon.Information);
            };
            _mainPage.Controls.Add(btnTheme);

            var ver = AL("v" + AutoUpdater.CurrentVersion,new Font("Segoe UI", 7.5f), Clr.Brd, CW, 800);
            ver.Tag = "version";
            _mainPage.Controls.Add(ver);
        }

        // ========== CONFIG ==========
        void BuildConfigPage()
        {
            _cfgPage = new Panel { Dock = DockStyle.Fill, BackColor = Clr.Bg, Visible = false, AutoScroll = true };
            _cfgPage.HorizontalScroll.Maximum = 0;
            _cfgPage.AutoScrollMargin = new Size(0, 20);
            Controls.Add(_cfgPage);

            int y = 15;
            var fl = new Font("Segoe UI", 9f, FontStyle.Bold);
            int sp = 48;

            _cfgPage.Controls.Add(AL("\u2699  Einstellungen", new Font("Segoe UI", 16f, FontStyle.Bold), Clr.T1, M, y)); y += 40;

            if (_isFirstStart)
            {
                var welcome = AL("Willkommen! Bitte konfiguriere mindestens einen Standort.", new Font("Segoe UI", 9.5f), Clr.Org, M, y);
                welcome.AutoSize = false; welcome.Size = new Size(CW, 22);
                _cfgPage.Controls.Add(welcome); y += 28;
            }

            _cfgPage.Controls.Add(AL("STANDORT-PROFILE", new Font("Segoe UI", 8f, FontStyle.Bold), Clr.T2, M, y)); y += 21;

            _lstProfiles = new ListBox { Location = new Point(M, y), Size = new Size(170, 85), BackColor = Clr.Inp, ForeColor = Clr.T1, Font = new Font("Segoe UI", 10f), BorderStyle = BorderStyle.FixedSingle };
            _lstProfiles.SelectedIndexChanged += LstProf_Changed;
            _cfgPage.Controls.Add(_lstProfiles);

            _btnAdd = new SButton { Text = "+", Location = new Point(205, y + 4), Size = new Size(40, 30), BgNormal = Clr.GrnD, BgHover = Clr.GrnHi };
            _btnAdd.Click += BtnAdd_Click; _cfgPage.Controls.Add(_btnAdd);

            _btnRemove = new SButton { Text = "\u2212", Location = new Point(205, y + 42), Size = new Size(40, 30), BgNormal = Clr.RedD, BgHover = Clr.RedHi };
            _btnRemove.Click += BtnRem_Click; _cfgPage.Controls.Add(_btnRemove);

            y += 95;

            // Breiten fuer Config-Seite (SCW = schmaler wegen Scrollbar)
            int tbw = SCW - 60; // TextBox-Breite bei Browse-Button
            int bbx = M + tbw + 5; // Browse-Button X-Position
            int portX = M + SCW - 85; // Port-Feld X

            _cfgPage.Controls.Add(AL("Name", fl, Clr.T2, M, y));
            _txtName = TB(M, y + 19, SCW); _cfgPage.Controls.Add(_txtName); y += sp;

            _chkHomeOffice = new CheckBox { Text = "  HomeOffice / Au\u00dfendienst (kein Proxy)", Location = new Point(M, y), Size = new Size(SCW, 22), ForeColor = Clr.Blu, Font = new Font("Segoe UI", 9f, FontStyle.Bold), BackColor = Clr.Bg, Checked = false };
            _chkHomeOffice.CheckedChanged += (sn, ev) => ToggleProxyFields(!_chkHomeOffice.Checked);
            _cfgPage.Controls.Add(_chkHomeOffice); y += 28;

            _cfgPage.Controls.Add(AL("Proxy-Server", fl, Clr.T2, M, y));
            _cfgPage.Controls.Add(AL("Port", fl, Clr.T2, portX, y));
            _txtServer = TB(M, y + 19, portX - M - 8); _cfgPage.Controls.Add(_txtServer);
            _txtPort = TB(portX, y + 19, SCW - (portX - M)); _cfgPage.Controls.Add(_txtPort); y += sp;

            _cfgPage.Controls.Add(AL("Ausnahmen (Semikolon-getrennt)", fl, Clr.T2, M, y));
            _txtExceptions = TB(M, y + 19, SCW); _cfgPage.Controls.Add(_txtExceptions); y += sp;

            _cfgPage.Controls.Add(AL("Subnetz-Prefix (z.B. 192.168.1.)", fl, Clr.T2, M, y));
            _txtSubnet = TB(M, y + 19, SCW); _cfgPage.Controls.Add(_txtSubnet); y += sp;

            _cfgPage.Controls.Add(AL("RDP-Datei f\u00fcr diesen Standort", fl, Clr.Org, M, y));
            _txtRdp = TB(M, y + 19, tbw); _cfgPage.Controls.Add(_txtRdp);
            var btnBrowseRdp = new SButton { Text = "...", Location = new Point(bbx, y + 18), Size = new Size(50, 28), BgNormal = Clr.Card, BgHover = Clr.CardHi };
            btnBrowseRdp.Click += (sn, ev) => { using (var d = new OpenFileDialog()) { d.Filter = "RDP-Dateien|*.rdp|Alle|*.*"; d.InitialDirectory = @"C:\ZEUS"; if (d.ShowDialog() == DialogResult.OK) _txtRdp.Text = d.FileName; } };
            _cfgPage.Controls.Add(btnBrowseRdp); y += sp;

            // --- Feature-Toggles ---
            var sep1 = new Panel { Location = new Point(M, y), Size = new Size(SCW, 1), BackColor = Clr.Brd };
            _cfgPage.Controls.Add(sep1); y += 10;

            _cfgPage.Controls.Add(AL("FEATURES", new Font("Segoe UI", 8f, FontStyle.Bold), Clr.T2, M, y)); y += 22;

            _chkEnableRdp = new CheckBox { Text = "  Arbeitsplatz-Verbindung (RDP) aktivieren", Location = new Point(M, y), Size = new Size(SCW, 22), ForeColor = Clr.Org, Font = new Font("Segoe UI", 9f, FontStyle.Bold), BackColor = Clr.Bg, Checked = _cfg.EnableRdp };
            _chkEnableRdp.CheckedChanged += (sn, ev) => { _pnlRdpSettings.Visible = _chkEnableRdp.Checked; };
            _cfgPage.Controls.Add(_chkEnableRdp); y += 26;

            _pnlRdpSettings = new Panel { Location = new Point(0, y), Size = new Size(M + SCW + 5, 54), BackColor = Clr.Bg, Visible = _cfg.EnableRdp };
            _pnlRdpSettings.Controls.Add(AL("RDP-Datei wenn Proxy AUS (Homeoffice)", fl, Clr.Org, M, 2));
            _txtRdpOff = TB(M, 21, tbw); _txtRdpOff.Text = _cfg.RdpFileProxyOff; _pnlRdpSettings.Controls.Add(_txtRdpOff);
            var btnBrowseRdpOff = new SButton { Text = "...", Location = new Point(bbx, 20), Size = new Size(50, 28), BgNormal = Clr.Card, BgHover = Clr.CardHi };
            btnBrowseRdpOff.Click += (sn, ev) => { using (var d = new OpenFileDialog()) { d.Filter = "RDP-Dateien|*.rdp|Alle|*.*"; d.InitialDirectory = @"C:\ZEUS"; if (d.ShowDialog() == DialogResult.OK) _txtRdpOff.Text = d.FileName; } };
            _pnlRdpSettings.Controls.Add(btnBrowseRdpOff);
            _cfgPage.Controls.Add(_pnlRdpSettings); y += 58;

            _chkEnableVpn = new CheckBox { Text = "  VPN-Verbindung aktivieren (Homeoffice)", Location = new Point(M, y), Size = new Size(SCW, 22), ForeColor = Clr.Org, Font = new Font("Segoe UI", 9f, FontStyle.Bold), BackColor = Clr.Bg, Checked = _cfg.EnableVpn };
            _chkEnableVpn.CheckedChanged += (sn, ev) => { _pnlVpnSettings.Visible = _chkEnableVpn.Checked; };
            _cfgPage.Controls.Add(_chkEnableVpn); y += 26;

            _pnlVpnSettings = new Panel { Location = new Point(0, y), Size = new Size(M + SCW + 5, 102), BackColor = Clr.Bg, Visible = _cfg.EnableVpn };
            _pnlVpnSettings.Controls.Add(AL("VPN-Programm", fl, Clr.Org, M, 2));
            _txtVpnCmd = TB(M, 21, tbw); _txtVpnCmd.Text = _cfg.VpnCommand; _pnlVpnSettings.Controls.Add(_txtVpnCmd);
            var btnBrowseVpn = new SButton { Text = "...", Location = new Point(bbx, 20), Size = new Size(50, 28), BgNormal = Clr.Card, BgHover = Clr.CardHi };
            btnBrowseVpn.Click += (sn, ev) => { using (var d = new OpenFileDialog()) { d.Filter = "Programme|*.exe|Alle|*.*"; d.InitialDirectory = @"C:\Program Files"; if (d.ShowDialog() == DialogResult.OK) _txtVpnCmd.Text = d.FileName; } };
            _pnlVpnSettings.Controls.Add(btnBrowseVpn);
            _pnlVpnSettings.Controls.Add(AL("VPN-Argumente", fl, Clr.T2, M, 52));
            _txtVpnArgs = TB(M, 71, SCW); _txtVpnArgs.Text = _cfg.VpnArgs; _pnlVpnSettings.Controls.Add(_txtVpnArgs);
            _cfgPage.Controls.Add(_pnlVpnSettings); y += 106;

            // --- Allgemeine Einstellungen ---
            var sep2 = new Panel { Location = new Point(M, y), Size = new Size(SCW, 1), BackColor = Clr.Brd };
            _cfgPage.Controls.Add(sep2); y += 10;

            _cfgPage.Controls.Add(AL("ALLGEMEIN", new Font("Segoe UI", 8f, FontStyle.Bold), Clr.T2, M, y)); y += 22;

            _cfgPage.Controls.Add(AL("Logo-Datei (PNG, optional)", fl, Clr.T2, M, y));
            _txtLogo = TB(M, y + 19, tbw); _txtLogo.Text = _cfg.LogoFile; _cfgPage.Controls.Add(_txtLogo);
            _btnBrowseLogo = new SButton { Text = "...", Location = new Point(bbx, y + 18), Size = new Size(50, 28), BgNormal = Clr.Card, BgHover = Clr.CardHi };
            _btnBrowseLogo.Click += (sn, ev) => { using (var d = new OpenFileDialog()) { d.Filter = "Bilder|*.png;*.jpg;*.bmp;*.gif"; if (d.ShowDialog() == DialogResult.OK) _txtLogo.Text = d.FileName; } };
            _cfgPage.Controls.Add(_btnBrowseLogo); y += sp + 2;

            var fc = new Font("Segoe UI", 9f);
            _chkAutoDetect = new CheckBox { Text = "  Standort beim Start automatisch erkennen", Location = new Point(M, y), Size = new Size(SCW, 22), ForeColor = Clr.T1, Font = fc, BackColor = Clr.Bg, Checked = _cfg.AutoDetectOnStart };
            _cfgPage.Controls.Add(_chkAutoDetect); y += 24;
            _chkAutoConnect = new CheckBox { Text = "  Nach dem Start automatisch verbinden (Arbeitsplatz starten)", Location = new Point(M, y), Size = new Size(SCW, 22), ForeColor = Clr.T1, Font = fc, BackColor = Clr.Bg, Checked = _cfg.AutoConnectOnStart };
            _cfgPage.Controls.Add(_chkAutoConnect); y += 24;

            bool taskInstalled = AutostartManager.IsInstalled();
            _chkUserAutostart = new CheckBox { Text = "  Autostart f\u00fcr diesen Benutzer (ohne Adminrechte)", Location = new Point(M, y), Size = new Size(SCW, 22), ForeColor = Clr.T1, Font = fc, BackColor = Clr.Bg, Checked = AutostartManager.IsUserAutostartEnabled() };
            _cfgPage.Controls.Add(_chkUserAutostart); y += 24;

            // Hoehe 34: langer Text darf bei schmaler Seite umbrechen
            _chkAutostart = new CheckBox { Text = "  Autostart f\u00fcr alle Benutzer (geplante Aufgabe, Adminrechte)", Location = new Point(M, y), Size = new Size(SCW, 34), ForeColor = Clr.T1, Font = fc, BackColor = Clr.Bg, Checked = taskInstalled };
            _cfgPage.Controls.Add(_chkAutostart); y += 36;

            _lblAutostartHint = AL("Autostart l\u00e4uft \u00fcber die geplante Aufgabe", new Font("Segoe UI", 8f, FontStyle.Italic), Clr.T2, M, y);
            _lblAutostartHint.Visible = taskInstalled;
            _cfgPage.Controls.Add(_lblAutostartHint); y += 20;

            _chkStartMin = new CheckBox { Text = "  Minimiert starten (nur Tray-Icon)", Location = new Point(M, y), Size = new Size(SCW, 22), ForeColor = Clr.T1, Font = fc, BackColor = Clr.Bg, Checked = _cfg.StartMinimized };
            _cfgPage.Controls.Add(_chkStartMin); y += 24;

            _chkLockConfig = new CheckBox { Text = "  Einstellungen f\u00fcr Benutzer sperren", Location = new Point(M, y), Size = new Size(SCW, 22), ForeColor = Clr.Org, Font = new Font("Segoe UI", 9f, FontStyle.Bold), BackColor = Clr.Bg, Checked = _cfg.ConfigLocked };
            _cfgPage.Controls.Add(_chkLockConfig); y += 22;

            _cfgPage.Controls.Add(AL("Tipp: Gesperrte Einstellungen mit # oder /k \u00f6ffnen", new Font("Segoe UI", 8f, FontStyle.Italic), Clr.T2, M, y));
            y += 28;

            int btnW = (SCW - 10) / 2;
            _btnSave = new SButton { Text = "\ud83d\udcbe  Speichern", Location = new Point(M, y), Size = new Size(btnW, 38), BgNormal = Clr.GrnD, BgHover = Clr.GrnHi };
            _btnSave.Click += BtnSave_Click; _cfgPage.Controls.Add(_btnSave);

            _btnBack = new SButton { Text = "\u2190 Zur\u00fcck", Location = new Point(M + btnW + 10, y), Size = new Size(btnW, 38), BgNormal = Clr.Card, BgHover = Clr.CardHi };
            _btnBack.Click += (sn, ev) => ShowMain(); _cfgPage.Controls.Add(_btnBack);

            RefreshProfileList();
        }

        // ========== LOGO ==========
        void LoadLogo()
        {
            _logoBox.Visible = false;
            string lp = _cfg.LogoFile;
            if (string.IsNullOrEmpty(lp)) lp = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logo.png");
            try
            {
                if (File.Exists(lp))
                {
                    _logoBox.Image = Image.FromFile(lp); _logoBox.Visible = true;
                    foreach (Control c in _mainPage.Controls) if (c != _logoBox) c.Top += 45;
                }
            }
            catch { }
        }

        // ========== ARBEITSPLATZ STARTEN ==========
        string GetCurrentRdpFile()
        {
            if (!_cfg.EnableRdp) return null;

            if (ProxyManager.IsEnabled())
            {
                string srv = ProxyManager.GetServer();
                foreach (var p in _cfg.Profiles)
                    if (!p.IsHomeOffice && p.ProxyAddress == srv && !string.IsNullOrEmpty(p.RdpFile))
                        return p.RdpFile;
            }
            else
            {
                // Schaue ob ein HomeOffice-Profil gewaehlt ist und eine eigene RDP hat
                string last = _cfg.LastProfileName ?? "";
                foreach (var p in _cfg.Profiles)
                    if (p.IsHomeOffice && p.Name == last && !string.IsNullOrEmpty(p.RdpFile))
                        return p.RdpFile;
            }

            // Fallback: globale HomeOffice-RDP
            if (!string.IsNullOrEmpty(_cfg.RdpFileProxyOff))
                return _cfg.RdpFileProxyOff;
            return null;
        }

        // ---------- Verbindungsvorgang: zentrale Verwaltung ----------
        // Alle Timer eines Verbindungsvorgangs werden hier registriert, damit
        // Abbrechen, Timeout und Resume sie garantiert gemeinsam stoppen.
        readonly List<Timer> _launchTimers = new List<Timer>();
        int _launchGen = 0;          // wird bei jedem Start/Ende erhoeht -> Ticks alter Vorgaenge werden ignoriert
        bool _vpnWaitActive = false; // true solange auf VPN/2FA gewartet wird (Button zeigt ABBRECHEN)

        Timer NewLaunchTimer(int intervalMs)
        {
            var t = new Timer();
            t.Interval = intervalMs;
            _launchTimers.Add(t);
            return t;
        }

        void StopLaunchTimer(Timer t)
        {
            try { t.Stop(); t.Dispose(); } catch { }
            _launchTimers.Remove(t);
        }

        void StopAllLaunchTimers()
        {
            foreach (var t in _launchTimers.ToArray()) { try { t.Stop(); t.Dispose(); } catch { } }
            _launchTimers.Clear();
        }

        // Beendet einen laufenden Verbindungsvorgang vollstaendig (Abbruch, Timeout, Fehler, Resume).
        // info == null -> Standard-Infotext anzeigen. notify -> Tray-Hinweis, falls Fenster versteckt.
        void EndLaunch(string info, Color infoColor, bool notify)
        {
            _launchGen++;
            StopAllLaunchTimers();
            _rdpLaunchInProgress = false;
            _vpnWaitActive = false;
            Log.Write("Verbindung", "Vorgang beendet" + (info != null ? ": " + info : ""));
            ResetWtsButton();
            if (info == null) { UpdateWtsInfo(); return; }
            _lblWtsInfo.ForeColor = infoColor;
            _lblWtsInfo.Text = info;
            if (notify) NotifyTray(info);
        }

        // Rueckmeldung per Tray-Sprechblase, wenn das Hauptfenster nicht sichtbar ist
        void NotifyTray(string text)
        {
            try
            {
                if (Visible && WindowState != FormWindowState.Minimized) return;
                _tray.ShowBalloonTip(6000, "LoginPilot", text, ToolTipIcon.Warning);
            }
            catch { }
        }

        internal void ShowMainWindow()
        {
            Show(); ShowInTaskbar = true; WindowState = FormWindowState.Normal; BringToFront(); Activate();
        }

        // Klick auf den Arbeitsplatz-Button: waehrend der VPN-Wartezeit = Abbrechen, sonst Starten
        void OnWtsButtonClick()
        {
            if (_vpnWaitActive)
            {
                Log.Write("Verbindung", "Klick: Abbrechen");
                EndLaunch("VPN-Verbindung abgebrochen", Clr.T2, false);
                return;
            }
            Log.Write("Verbindung", "Klick: Arbeitsplatz starten");
            LaunchWts();
        }

        void SetWtsBusy(string buttonText, string info)
        {
            _lblWtsInfo.ForeColor = Clr.Org;
            _lblWtsInfo.Text = info;
            _btnWts.Enabled = false;
            _btnWts.Text = buttonText;
            _btnWts.BgNormal = Clr.OrgD; _btnWts.BgHover = Clr.OrgHi;
            _btnWts.Invalidate();
        }

        void LaunchWts()
        {
            if (!_cfg.EnableRdp) return;
            // Laeuft bereits ein Vorgang (z.B. Start aus dem Tray): Fenster mit Status zeigen statt still nichts zu tun
            if (_rdpLaunchInProgress) { Log.Write("Verbindung", "Vorgang laeuft bereits, Fenster gezeigt"); ShowMainWindow(); return; }

            _rdpLaunchInProgress = true;
            Log.Write("Verbindung", "Verbindungsvorgang gestartet");
            _wtsConnected = false; // Bei jedem Klick zuruecksetzen
            _startupAutoLaunchDone = true; // nach dem ersten Start (auch manuell) nie mehr automatisch verbinden
            int gen = ++_launchGen;
            StopAllLaunchTimers();
            ResetWtsButton();

            string rdpFile = GetCurrentRdpFile();
            if (string.IsNullOrEmpty(rdpFile))
            {
                EndLaunch(null, Clr.T2, false);
                MessageBox.Show("Keine RDP-Datei konfiguriert f\u00fcr den aktuellen Modus.", "Arbeitsplatz", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string found = RdpLauncher.FindRdp(rdpFile);
            if (found == null)
            {
                EndLaunch(null, Clr.T2, false);
                MessageBox.Show("RDP-Datei nicht gefunden:\n" + rdpFile + "\n\nBitte in C:\\ZEUS\\ ablegen oder vollst\u00e4ndigen Pfad in den Einstellungen angeben.",
                    "Arbeitsplatz", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // Im Buero (Proxy EIN) -> direkt RDP starten
            if (ProxyManager.IsEnabled())
            {
                Log.Write("Verbindung", "Proxy aktiv (Buero), RDP direkt");
                DoLaunchRdp(rdpFile, found);
                return;
            }

            // HomeOffice: VPN pruefen
            if (_cfg.EnableVpn)
            {
                if (NetDetect.IsVpnConnected())
                {
                    // VPN steht bereits -> Tunnel-Check, dann RDP
                    Log.Write("Verbindung", "VPN bereits verbunden, Tunnelpruefung");
                    SetWtsBusy("\u23f3  PR\u00dcFE TUNNEL...", "\u23f3 VPN verbunden \u2013 pr\u00fcfe Tunnel...");
                    StartTunnelCheck(rdpFile, found, gen);
                    return;
                }

                // VPN nicht verbunden -> VPN starten
                if (!string.IsNullOrEmpty(_cfg.VpnCommand))
                {
                    if (!File.Exists(_cfg.VpnCommand))
                    {
                        EndLaunch("\u26a0 VPN-Programm nicht gefunden", Clr.Red, false);
                        MessageBox.Show("Das VPN-Programm wurde nicht gefunden:\n" + _cfg.VpnCommand + "\n\nBitte den Pfad in den Einstellungen pr\u00fcfen.",
                            "Arbeitsplatz", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    if (!CheckVpnProfile(gen)) return;
                    StartVpnAndWait(rdpFile, found, gen);
                    return;
                }
            }

            // Fallback: Kein VPN konfiguriert oder VPN deaktiviert -> direkt RDP
            Log.Write("Verbindung", "Kein VPN konfiguriert, RDP direkt");
            DoLaunchRdp(rdpFile, found);
        }

        bool IsVpnGuiRunning()
        {
            try
            {
                string exeName = Path.GetFileNameWithoutExtension(_cfg.VpnCommand);
                var procs = System.Diagnostics.Process.GetProcessesByName(exeName);
                bool running = procs.Length > 0;
                foreach (var pr in procs) pr.Dispose();
                return running;
            }
            catch { return false; }
        }

        // Stellt sicher, dass die OpenVPN-GUI laeuft, sendet den Connect-Befehl
        // und wartet auf die Verbindung (2FA). Wird nur nach einem Klick des Nutzers aufgerufen.
        void StartVpnAndWait(string rdpFile, string found, int gen)
        {
            _vpnWaitActive = true;
            _lblWtsInfo.ForeColor = Clr.Org;
            _lblWtsInfo.Text = "\u23f3 Warte auf VPN-Verbindung (2FA)...";
            _btnWts.Enabled = true;
            _btnWts.Text = "\u2716  ABBRECHEN";
            _btnWts.BgNormal = Clr.RedD; _btnWts.BgHover = Clr.RedHi;
            _btnWts.Invalidate();

            if (IsVpnGuiRunning())
            {
                // GUI laeuft schon -> direkt connect senden
                Log.Write("Verbindung", "OpenVPN-GUI laeuft bereits");
                SendVpnConnect(gen, true);
            }
            else
            {
                // GUI erst starten
                Log.Write("Verbindung", "OpenVPN-GUI wird gestartet");
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo();
                    psi.FileName = _cfg.VpnCommand;
                    psi.UseShellExecute = true;
                    System.Diagnostics.Process.Start(psi);
                }
                catch
                {
                    EndLaunch("\u26a0 VPN-Programm konnte nicht gestartet werden", Clr.Red, true);
                    return;
                }

                // Warten bis der GUI-Prozess wirklich da ist (max. 15s), dann connect senden
                int waitedMs = 0;
                var guiTimer = NewLaunchTimer(500);
                guiTimer.Tick += (gs, ge) =>
                {
                    if (gen != _launchGen) { StopLaunchTimer(guiTimer); return; }
                    waitedMs += 500;
                    if (IsVpnGuiRunning())
                    {
                        StopLaunchTimer(guiTimer);
                        // Die GUI braucht nach dem Prozessstart noch etwas, bis sie Befehle annimmt
                        var graceTimer = NewLaunchTimer(3000);
                        graceTimer.Tick += (rs, re) =>
                        {
                            StopLaunchTimer(graceTimer);
                            if (gen != _launchGen) return;
                            SendVpnConnect(gen, true);
                        };
                        graceTimer.Start();
                    }
                    else if (waitedMs >= 15000)
                    {
                        EndLaunch("\u26a0 VPN-Programm startet nicht \u2013 bitte OpenVPN pr\u00fcfen", Clr.Red, true);
                    }
                };
                guiTimer.Start();
            }
            if (gen != _launchGen) return; // SendVpnConnect ist bereits fehlgeschlagen

            // Warte auf VPN-Verbindung (2FA etc.)
            int elapsed = 0;
            int maxWait = 120;
            var vpnTimer = NewLaunchTimer(2000);
            vpnTimer.Tick += (ts, te) =>
            {
                if (gen != _launchGen) { StopLaunchTimer(vpnTimer); return; }
                elapsed += 2;
                if (NetDetect.IsVpnConnected())
                {
                    Log.Write("Verbindung", "VPN-Verbindung erkannt nach " + elapsed + " s");
                    StopAllLaunchTimers(); // auch das Nach-vorne-holen von OpenVPN beenden
                    _vpnWaitActive = false;
                    SetWtsBusy("\u23f3  PR\u00dcFE TUNNEL...", "\u23f3 VPN verbunden \u2013 pr\u00fcfe Tunnel-Stabilit\u00e4t...");
                    StartTunnelCheck(rdpFile, found, gen);
                }
                else if (elapsed >= maxWait)
                {
                    // Sperre wird hier (anders als bis v3.3) wieder geloest -> erneuter Klick funktioniert
                    EndLaunch("\u26a0 VPN-Timeout \u2013 keine Verbindung nach " + maxWait + "s", Clr.Red, true);
                }
                else
                {
                    _lblWtsInfo.Text = "\u23f3 Warte auf VPN... (" + elapsed + "s) \u2013 2FA best\u00e4tigen oder abbrechen";
                }
            };
            vpnTimer.Start();
        }

        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
        delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);

        // Holt ein sichtbares OpenVPN-Fenster nach vorn. true = Fenster gefunden.
        bool BringOpenVpnToFront()
        {
            bool found = false;
            try
            {
                string exeName = Path.GetFileNameWithoutExtension(_cfg.VpnCommand);
                var procs = System.Diagnostics.Process.GetProcessesByName(exeName);
                var pids = new System.Collections.Generic.HashSet<uint>();
                foreach (var p in procs) { pids.Add((uint)p.Id); p.Dispose(); }
                if (pids.Count == 0) return false;
                // Das PIN-/Anmeldefenster der OpenVPN-GUI ist ein eigenes Fenster und nicht immer das
                // MainWindowHandle des Prozesses: alle sichtbaren Hauptfenster des Prozesses pruefen.
                IntPtr ziel = IntPtr.Zero;
                EnumWindows((h, l) =>
                {
                    uint pid;
                    GetWindowThreadProcessId(h, out pid);
                    if (pids.Contains(pid) && IsWindowVisible(h) && GetWindow(h, 4 /* GW_OWNER */) == IntPtr.Zero)
                    {
                        ziel = h;
                        return false; // erstes Fenster genuegt
                    }
                    return true;
                }, IntPtr.Zero);
                if (ziel != IntPtr.Zero)
                {
                    if (IsIconic(ziel)) ShowWindow(ziel, 9); // SW_RESTORE
                    SetForegroundWindow(ziel);
                    found = true;
                }
            }
            catch { }
            return found;
        }

        // Sendet den Connect-Befehl an die OpenVPN-GUI und holt deren Fenster EINMAL nach vorn.
        // allowRetry: Befehl einmalig wiederholen, falls 10s lang kein OpenVPN-Fenster erscheint
        // (GUI hat den Befehl verschluckt). Solange ein Fenster offen ist (PIN-Eingabe), wird nichts wiederholt.
        void SendVpnConnect(int gen, bool allowRetry)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo();
                psi.FileName = _cfg.VpnCommand;
                psi.Arguments = _cfg.VpnArgs;
                psi.UseShellExecute = true;
                System.Diagnostics.Process.Start(psi);
                Log.Write("Verbindung", "Connect-Befehl gesendet" + (allowRetry ? "" : " (Wiederholung)"));
            }
            catch (Exception ex)
            {
                Log.Write("Verbindung", "Connect-Befehl fehlgeschlagen: " + Log.Describe(ex));
                EndLaunch("\u26a0 VPN-Verbindungsbefehl fehlgeschlagen", Clr.Red, true);
                return;
            }

            int tries = 0;
            var frontTimer = NewLaunchTimer(1000);
            frontTimer.Tick += (bt, be) =>
            {
                if (gen != _launchGen || NetDetect.IsVpnConnected()) { StopLaunchTimer(frontTimer); return; }
                tries++;
                if (BringOpenVpnToFront()) { StopLaunchTimer(frontTimer); return; } // einmal nach vorn, danach in Ruhe lassen
                if (tries >= 10)
                {
                    StopLaunchTimer(frontTimer);
                    if (allowRetry) SendVpnConnect(gen, false);
                    else _lblWtsInfo.Text = "\u23f3 Kein OpenVPN-Fenster sichtbar \u2013 bitte OpenVPN-Symbol pr\u00fcfen";
                }
            };
            frontTimer.Start();
        }

        void StartTunnelCheck(string rdpFile, string foundPath, int gen)
        {
            var stabilityTimer = NewLaunchTimer(2500);
            int stabilityChecks = 0;
            int successCount = 0;
            int requiredSuccesses = 2;
            int maxStabilityChecks = 12;
            stabilityTimer.Tick += (ss, se) =>
            {
                if (gen != _launchGen) { StopLaunchTimer(stabilityTimer); return; }
                stabilityChecks++;
                string rdpHost = NetDetect.ExtractRdpHost(foundPath);
                bool reachable = false;
                if (!string.IsNullOrEmpty(rdpHost))
                    reachable = NetDetect.IsTcpReachable(rdpHost, 3389, 2000);
                else
                    reachable = stabilityChecks >= 4;

                if (reachable)
                    successCount++;
                else
                    successCount = 0;
                Log.Write("Verbindung", "Tunnelpruefung " + stabilityChecks + "/" + maxStabilityChecks + ": "
                    + (string.IsNullOrEmpty(rdpHost) ? "kein Host in RDP-Datei, Wartezeit" : "Host " + rdpHost + ":3389 " + (reachable ? "erreichbar" : "nicht erreichbar")));

                if (successCount >= requiredSuccesses)
                {
                    StopLaunchTimer(stabilityTimer);
                    _lblWtsInfo.ForeColor = Clr.Grn;
                    _lblWtsInfo.Text = "\u2713 VPN-Tunnel steht \u2013 starte RDP...";
                    var launchTimer = NewLaunchTimer(2000);
                    launchTimer.Tick += (ls, le) =>
                    {
                        StopLaunchTimer(launchTimer);
                        if (gen != _launchGen) return;
                        DoLaunchRdp(rdpFile, foundPath);
                    };
                    launchTimer.Start();
                }
                else if (stabilityChecks >= maxStabilityChecks)
                {
                    Log.Write("Verbindung", "Tunnelpruefung fehlgeschlagen: Host " + rdpHost + " nach " + stabilityChecks + " Versuchen nicht erreichbar");
                    EndLaunch("\u26a0 VPN steht, aber RDP-Host nicht erreichbar", Clr.Red, false);
                    bool go = AskChoice("Arbeitsplatz",
                        "Das VPN ist verbunden, aber der Arbeitsplatz-Rechner antwortet nicht (" + stabilityChecks + " Versuche).\n\n"
                        + "M\u00f6gliche Ursachen: Der VPN-Tunnel ist noch nicht vollst\u00e4ndig aufgebaut, das falsche VPN-Profil wurde verwendet "
                        + "oder der Arbeitsplatz-Rechner ist ausgeschaltet.\n\n"
                        + "\u201eTrotzdem verbinden\u201c startet die Remotedesktop-Verbindung ohne weitere Pr\u00fcfung.",
                        "Trotzdem verbinden", "Schlie\u00dfen");
                    if (go && !_rdpLaunchInProgress)
                    {
                        Log.Write("Verbindung", "Nutzer: Trotzdem verbinden");
                        DoLaunchRdp(rdpFile, foundPath);
                    }
                    else Log.Write("Verbindung", "Nutzer: Schliessen");
                }
                else
                {
                    string dots = new string('.', (stabilityChecks % 3) + 1);
                    _lblWtsInfo.Text = "\u23f3 Tunnel wird stabilisiert" + dots + " (" + (stabilityChecks * 2.5).ToString("0") + "s)";
                }
            };
            stabilityTimer.Start();
        }

        void DoLaunchRdp(string rdpFile, string foundPath)
        {
            _launchGen++;
            StopAllLaunchTimers();
            _rdpLaunchInProgress = false;
            _vpnWaitActive = false;
            if (RdpLauncher.Launch(rdpFile))
            {
                Log.Write("Verbindung", "RDP gestartet: " + Path.GetFileName(foundPath));
                SetWtsConnected(rdpFile);
            }
            else
            {
                Log.Write("Verbindung", "RDP-Start fehlgeschlagen: " + Path.GetFileName(foundPath));
                ResetWtsButton();
                MessageBox.Show("Fehler beim Starten von:\n" + foundPath, "Arbeitsplatz", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        bool _wtsConnected = false;
        bool _rdpLaunchInProgress = false; // FIX: Guard gegen doppelten RDP-Start
        EventHandler _wtsClickHandler;

        void ResetWtsButton()
        {
            if (_wtsConnected) return; // Nicht zuruecksetzen wenn gerade verbunden
            _btnWts.BgNormal = Clr.OrgD; _btnWts.BgHover = Clr.OrgHi;
            _btnWts.Text = "\u25b6  ARBEITSPLATZ STARTEN"; _btnWts.Enabled = true;
            _btnWts.Invalidate();
        }

        void SetWtsConnected(string rdpFile)
        {
            _wtsConnected = true;
            _btnWts.Enabled = true; // Immer klickbar!
            _btnWts.BgNormal = Clr.GrnD; _btnWts.BgHover = Clr.GrnHi;
            _btnWts.Text = "\u2713  VERBUNDEN \u2022 erneut \u25b6"; _btnWts.Invalidate();
            UpdateTrennenButton();
            _lblWtsInfo.ForeColor = Clr.Grn;
            _lblWtsInfo.Text = "\u25b6 " + Path.GetFileName(rdpFile) + " gestartet";
        }

        // Trennen-Knopf neben "Arbeitsplatz starten" ein-/ausblenden
        void UpdateTrennenButton()
        {
            if (_btnTrennen == null || _btnWts == null) return;
            // waehrend der VPN-Wartezeit ist der Hauptknopf schon "Abbrechen" -> dann kein zweiter Knopf
            bool zeigen = _cfg.EnableRdp && _cfg.EnableVpn && _btnWts.Visible
                && !_vpnWaitActive && NetDetect.IsVpnConnected();
            _btnTrennen.Visible = zeigen;
            int breite = zeigen ? CW - 116 : CW;
            if (_btnWts.Width != breite) { _btnWts.Width = breite; _btnWts.Invalidate(); }
        }

        // VPN ueber die OpenVPN-GUI beenden (gleicher Weg wie beim Verbinden)
        void DisconnectVpn(string quelle)
        {
            Log.Write("Verbindung", "Klick: Trennen (" + quelle + ")");
            if (_rdpLaunchInProgress) EndLaunch("VPN-Verbindung abgebrochen", Clr.T2, false);
            string profil = VpnProfiles.ExtractProfileName(_cfg.VpnArgs);
            string arg = string.IsNullOrEmpty(profil) ? "--command disconnect_all" : "--command disconnect \"" + profil + "\"";
            try
            {
                if (string.IsNullOrEmpty(_cfg.VpnCommand) || !File.Exists(_cfg.VpnCommand))
                    throw new FileNotFoundException("VPN-Programm nicht gefunden: " + _cfg.VpnCommand);
                var psi = new System.Diagnostics.ProcessStartInfo();
                psi.FileName = _cfg.VpnCommand;
                psi.Arguments = arg;
                psi.UseShellExecute = true;
                System.Diagnostics.Process.Start(psi);
                Log.Write("Verbindung", "Trennen-Befehl gesendet: " + arg);
            }
            catch (Exception ex)
            {
                Log.Write("Verbindung", "Trennen fehlgeschlagen: " + Log.Describe(ex));
                _lblWtsInfo.ForeColor = Clr.Red;
                _lblWtsInfo.Text = "\u26a0 Trennen fehlgeschlagen";
                NotifyTray("Trennen fehlgeschlagen");
                return;
            }
            _wtsConnected = false;
            ResetWtsButton();
            _lblWtsInfo.ForeColor = Clr.T2;
            _lblWtsInfo.Text = "\u23f3 VPN wird getrennt...";
            // Status nach kurzer Zeit neu lesen (Adapter braucht einen Moment)
            int runden = 0;
            var t = new Timer { Interval = 1500 };
            t.Tick += (s, e) =>
            {
                runden++;
                if (!NetDetect.IsVpnConnected() || runden >= 8)
                {
                    t.Stop(); t.Dispose();
                    Log.Write("Verbindung", NetDetect.IsVpnConnected() ? "VPN nach 12 s noch verbunden" : "VPN getrennt");
                    RefreshStatus(); UpdateTrayIcon(); UpdateWtsInfo();
                }
            };
            t.Start();
        }

        void UpdateWtsInfo()
        {
            UpdateTrennenButton();
            if (!_cfg.EnableRdp) { _lblWtsInfo.Text = ""; return; }
            if (_rdpLaunchInProgress) return; // laufenden Verbindungsvorgang nicht ueberschreiben
            if (!_wtsConnected) ResetWtsButton();
            string rdp = GetCurrentRdpFile();
            if (!string.IsNullOrEmpty(rdp))
            {
                string found = RdpLauncher.FindRdp(rdp);
                if (found == null)
                {
                    _lblWtsInfo.ForeColor = Clr.RedHi;
                    _lblWtsInfo.Text = "\u26a0 " + Path.GetFileName(rdp) + " nicht gefunden";
                }
                else if (_cfg.EnableVpn && !ProxyManager.IsEnabled() && !NetDetect.IsVpnConnected())
                {
                    _lblWtsInfo.ForeColor = Clr.Org;
                    _lblWtsInfo.Text = "\u26a0 VPN nicht verbunden \u2022 " + Path.GetFileName(rdp);
                }
                else
                {
                    _lblWtsInfo.ForeColor = Clr.T2;
                    _lblWtsInfo.Text = "RDP: " + Path.GetFileName(rdp);
                }
            }
            else
            {
                _lblWtsInfo.ForeColor = Clr.T2;
                _lblWtsInfo.Text = "Keine RDP konfiguriert";
            }
        }

        // ========== EVENTS ==========
        void BtnAn_Click(object sender, EventArgs e)
        {
            if (_cmbProfile.SelectedIndex < 0 || _cmbProfile.SelectedIndex >= _cfg.Profiles.Count)
            { MessageBox.Show("Bitte zuerst einen Standort w\u00e4hlen.", "Hinweis", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            var p = _cfg.Profiles[_cmbProfile.SelectedIndex];
            _wtsConnected = false;
            if (p.IsHomeOffice)
            {
                // HomeOffice: Proxy AUS
                ProxyManager.Disable(); SetActive(_btnAus); SaveLast("off", p.Name);
            }
            else
            {
                ProxyManager.Enable(p); SetActive(_btnAn); SaveLast("on", p.Name);
            }
            RefreshStatus(); UpdateTrayIcon(); UpdateWtsInfo();
        }

        void BtnAus_Click(object sender, EventArgs e)
        { _wtsConnected = false; ProxyManager.Disable(); SetActive(_btnAus); SaveLast("off", ""); RefreshStatus(); UpdateTrayIcon(); UpdateWtsInfo(); }

        void ApplyProxyButtonTheme()
        {
            if (Clr.IsDark)
            {
                var norm = Color.FromArgb(55, 58, 68);
                var hover = Color.FromArgb(68, 72, 84);
                _btnAn.BgNormal = norm; _btnAn.BgHover = hover;
                _btnAus.BgNormal = norm; _btnAus.BgHover = hover;
                _btnAuto.BgNormal = norm; _btnAuto.BgHover = hover;
            }
            else
            {
                var norm = Color.FromArgb(200, 204, 212);
                var hover = Color.FromArgb(180, 185, 195);
                _btnAn.BgNormal = norm; _btnAn.BgHover = hover;
                _btnAus.BgNormal = norm; _btnAus.BgHover = hover;
                _btnAuto.BgNormal = norm; _btnAuto.BgHover = hover;
            }
            _btnAn.Invalidate(); _btnAus.Invalidate(); _btnAuto.Invalidate();
        }

        void SetActive(SButton b)
        {
            _btnAn.IsActive = b == _btnAn;
            _btnAus.IsActive = b == _btnAus;
            _btnAuto.IsActive = b == _btnAuto;

            if (Clr.IsDark)
            {
                // Dark: Inaktive neutral-dunkelgrau, aktiver dezente Farbe
                var norm = Color.FromArgb(55, 58, 68);
                var hover = Color.FromArgb(68, 72, 84);
                _btnAn.BgNormal = norm; _btnAn.BgHover = hover;
                _btnAus.BgNormal = norm; _btnAus.BgHover = hover;
                _btnAuto.BgNormal = norm; _btnAuto.BgHover = hover;

                if (b == _btnAn) { _btnAn.BgNormal = Color.FromArgb(35, 95, 62); _btnAn.BgHover = Color.FromArgb(42, 112, 74); }
                else if (b == _btnAus) { _btnAus.BgNormal = Color.FromArgb(105, 45, 40); _btnAus.BgHover = Color.FromArgb(125, 55, 48); }
                else if (b == _btnAuto) { _btnAuto.BgNormal = Color.FromArgb(35, 75, 120); _btnAuto.BgHover = Color.FromArgb(42, 90, 140); }
            }
            else
            {
                // Light: Inaktive grau, aktiver dezente Farbe
                var norm = Color.FromArgb(200, 204, 212);
                var hover = Color.FromArgb(180, 185, 195);
                _btnAn.BgNormal = norm; _btnAn.BgHover = hover;
                _btnAus.BgNormal = norm; _btnAus.BgHover = hover;
                _btnAuto.BgNormal = norm; _btnAuto.BgHover = hover;

                if (b == _btnAn) { _btnAn.BgNormal = Color.FromArgb(180, 215, 195); _btnAn.BgHover = Color.FromArgb(165, 205, 182); }
                else if (b == _btnAus) { _btnAus.BgNormal = Color.FromArgb(218, 192, 190); _btnAus.BgHover = Color.FromArgb(205, 180, 178); }
                else if (b == _btnAuto) { _btnAuto.BgNormal = Color.FromArgb(185, 205, 225); _btnAuto.BgHover = Color.FromArgb(170, 192, 215); }
            }

            _btnAn.Invalidate(); _btnAus.Invalidate(); _btnAuto.Invalidate();
        }

        void AutoDetect()
        {
            var d = NetDetect.Detect(_cfg.Profiles);
            if (d != null && !d.IsHomeOffice)
            {
                ProxyManager.Enable(d); _lblStandort.ForeColor = Clr.Grn;
                _lblStandort.Text = "\u26a1 Erkannt: " + d.Name + " \u2013 mit Firmennetzwerk verbunden";
                for (int i = 0; i < _cfg.Profiles.Count; i++) if (_cfg.Profiles[i].Name == d.Name) { _cmbProfile.SelectedIndex = i; break; }
            }
            else
            {
                ProxyManager.Disable();
                // HomeOffice-Profil automatisch waehlen
                bool hoFound = false;
                for (int i = 0; i < _cfg.Profiles.Count; i++)
                {
                    if (_cfg.Profiles[i].IsHomeOffice)
                    {
                        _cmbProfile.SelectedIndex = i;
                        _lblStandort.ForeColor = Clr.Blu;
                        _lblStandort.Text = "\u26a1 " + _cfg.Profiles[i].Name + " \u2013 nicht im Firmennetzwerk";
                        hoFound = true;
                        break;
                    }
                }
                if (!hoFound)
                {
                    _lblStandort.ForeColor = Clr.Org;
                    _lblStandort.Text = "\u26a1 Kein Firmennetzwerk erkannt \u2013 nicht im Firmennetzwerk";
                }
            }
            RefreshStatus(); UpdateTrayIcon(); UpdateWtsInfo();
        }

        void ToggleProxyFields(bool show)
        {
            _txtServer.Enabled = show; _txtPort.Enabled = show;
            _txtExceptions.Enabled = show; _txtSubnet.Enabled = show;
            Color c = show ? Clr.Inp : Clr.Card;
            _txtServer.BackColor = c; _txtPort.BackColor = c;
            _txtExceptions.BackColor = c; _txtSubnet.BackColor = c;
        }

        void LstProf_Changed(object sender, EventArgs e)
        {
            if (_lstProfiles.SelectedIndex < 0) return;
            var p = _cfg.Profiles[_lstProfiles.SelectedIndex];
            _txtName.Text = p.Name; _txtServer.Text = p.Server; _txtPort.Text = p.Port.ToString();
            _txtExceptions.Text = p.Exceptions; _txtSubnet.Text = p.SubnetPrefix;
            _txtRdp.Text = p.RdpFile;
            _chkHomeOffice.Checked = p.IsHomeOffice;
            ToggleProxyFields(!p.IsHomeOffice);
        }

        void BtnAdd_Click(object s, EventArgs e)
        { _cfg.Profiles.Add(new ProxyProfile("Neuer Standort", "", 3128, "<local>", "", "")); RefreshProfileList(); _lstProfiles.SelectedIndex = _lstProfiles.Items.Count - 1; }

        void BtnRem_Click(object s, EventArgs e)
        {
            if (_lstProfiles.SelectedIndex < 0) return;
            if (MessageBox.Show("\"" + _cfg.Profiles[_lstProfiles.SelectedIndex].Name + "\" l\u00f6schen?", "L\u00f6schen", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            { _cfg.Profiles.RemoveAt(_lstProfiles.SelectedIndex); RefreshProfileList(); }
        }

        void BtnSave_Click(object sender, EventArgs e)
        {
            if (_lstProfiles.SelectedIndex >= 0)
            {
                var p = _cfg.Profiles[_lstProfiles.SelectedIndex];
                p.Name = _txtName.Text.Trim(); p.Server = _txtServer.Text.Trim();
                int pt; p.Port = int.TryParse(_txtPort.Text.Trim(), out pt) ? pt : 3128;
                p.Exceptions = _txtExceptions.Text.Trim(); p.SubnetPrefix = _txtSubnet.Text.Trim();
                p.RdpFile = _txtRdp.Text.Trim();
                p.IsHomeOffice = _chkHomeOffice.Checked;
            }
            _cfg.AutoDetectOnStart = _chkAutoDetect.Checked;
            _cfg.AutoConnectOnStart = _chkAutoConnect.Checked;
            _cfg.ConfigLocked = _chkLockConfig.Checked;
            _cfg.StartMinimized = _chkStartMin.Checked;
            _cfg.LogoFile = _txtLogo.Text.Trim();
            _cfg.EnableRdp = _chkEnableRdp.Checked;
            _cfg.EnableVpn = _chkEnableVpn.Checked;
            _cfg.RdpFileProxyOff = _txtRdpOff.Text.Trim();
            _cfg.VpnCommand = _txtVpnCmd.Text.Trim();
            _cfg.VpnArgs = _txtVpnArgs.Text.Trim();
            _cfg.Save();

            if (_chkAutostart.Checked && !AutostartManager.IsInstalled())
            { if (!AutostartManager.InstallSimple()) MessageBox.Show("Autostart konnte nicht eingerichtet werden.\nBitte als Administrator.", "Hinweis", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            else if (!_chkAutostart.Checked && AutostartManager.IsInstalled()) AutostartManager.Uninstall();
            // Benutzer-Autostart: Schalter umsetzen bzw. Eintrag an geaenderte Aufgabe anpassen
            if (_chkUserAutostart.Checked != AutostartManager.IsUserAutostartEnabled()) AutostartManager.SetUserAutostart(_chkUserAutostart.Checked);
            else AutostartManager.EnsureUserAutostart();
            _lblAutostartHint.Visible = AutostartManager.IsInstalled();

            _isFirstStart = false;
            RefreshProfileList(); PopulateCombo(); RebuildTrayMenu();
            _btnSettings.Visible = !_cfg.ConfigLocked;
            UpdateMainLayout();
            MessageBox.Show("Einstellungen gespeichert!\n\nConfig: " + AppConfig.ConfigPath, "OK", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        void ShowConfig()
        {
            _mainPage.Visible = false; _cfgPage.Visible = true; _cfgPage.BringToFront();
            bool taskInstalled = AutostartManager.IsInstalled();
            _chkAutostart.Checked = taskInstalled;
            _lblAutostartHint.Visible = taskInstalled;
            _chkUserAutostart.Checked = AutostartManager.IsUserAutostartEnabled();
            RefreshProfileList(); if (_lstProfiles.Items.Count > 0) _lstProfiles.SelectedIndex = 0;
        }

        void ShowMain() { _cfgPage.Visible = false; _mainPage.Visible = true; _mainPage.BringToFront(); RefreshStatus(); UpdateWtsInfo(); }

        void RefreshStatus()
        {
            bool on = ProxyManager.IsEnabled(); string srv = ProxyManager.GetServer(); string exc = ProxyManager.GetExceptions(); var ips = NetDetect.GetIPs();
            if (on)
            {
                string name = "Unbekannt"; foreach (var p in _cfg.Profiles) if (p.ProxyAddress == srv) { name = p.Name; break; }
                _lblStatus.Text = "\u25cf Im Firmennetzwerk"; _lblStatus.ForeColor = Clr.Grn; _statusIndicator.BackColor = Clr.Grn;
                _lblStatusDetail.Text = "Mit dem Firmennetzwerk verbunden (Proxy Ein)";
                _lblProxy.Text = "Server: " + srv;
                _lblExceptions.Text = "Ausnahmen: " + (exc.Length > 42 ? exc.Substring(0, 39) + "..." : exc);
            }
            else
            {
                bool vpnUp = _cfg.EnableVpn && NetDetect.IsVpnConnected();
                if (vpnUp)
                {
                    _lblStatus.Text = "\u25cb HO / Extern"; _lblStatus.ForeColor = Clr.Blu; _statusIndicator.BackColor = Clr.Blu;
                    _lblStatusDetail.Text = "\u00dcber VPN mit dem Firmennetzwerk verbunden (Proxy Aus)";
                }
                else
                {
                    _lblStatus.Text = "\u25cb HO / Extern"; _lblStatus.ForeColor = Clr.Org; _statusIndicator.BackColor = Clr.Org;
                    _lblStatusDetail.Text = "Keine Verbindung zum Firmennetzwerk (Proxy Aus)";
                }
                _lblProxy.Text = ""; _lblExceptions.Text = "";
            }
            _lblNetwork.Text = "IP: " + (ips.Count > 0 ? string.Join(", ", ips) : "Keine Verbindung");
        }

        void UpdateTrayIcon()
        {
            bool proxyOn = ProxyManager.IsEnabled();
            string profileName = "";
            ProxyProfile activeProfile = null;

            if (proxyOn)
            {
                foreach (var p in _cfg.Profiles)
                    if (!p.IsHomeOffice && p.ProxyAddress == ProxyManager.GetServer()) { profileName = p.Name; activeProfile = p; break; }
            }
            else
            {
                // HomeOffice: Schaue ob ein HomeOffice-Profil als letztes gewählt war
                string last = _cfg.LastProfileName ?? "";
                foreach (var p in _cfg.Profiles)
                    if (p.IsHomeOffice && p.Name == last) { profileName = p.Name; activeProfile = p; break; }
            }

            Color iconColor;
            string tooltip;
            string label = "";

            if (proxyOn)
            {
                iconColor = Clr.Grn;
                tooltip = "LoginPilot: " + profileName;
                if (profileName.Length >= 2)
                    label = profileName.Substring(0, 2).ToUpper();
                else if (profileName.Length > 0)
                    label = profileName.Substring(0, 1).ToUpper();
            }
            else if (_cfg.EnableVpn && NetDetect.IsVpnConnected())
            {
                iconColor = Clr.Blu;
                tooltip = "LoginPilot: " + (profileName.Length > 0 ? profileName : "HomeOffice") + " (VPN)";
                label = "HO";
            }
            else
            {
                iconColor = Clr.Org;
                tooltip = "LoginPilot: " + (profileName.Length > 0 ? profileName : "HomeOffice") + " (kein VPN)";
                label = "HO";
            }

            _tray.Icon = MkTrayIcon(iconColor, label);
            _tray.Text = tooltip;
        }

        void RefreshProfileList() { _lstProfiles.Items.Clear(); foreach (var p in _cfg.Profiles) _lstProfiles.Items.Add(p.Name); }
        void PopulateCombo() { _cmbProfile.Items.Clear(); foreach (var p in _cfg.Profiles) _cmbProfile.Items.Add(p.Name); if (_cmbProfile.Items.Count > 0) _cmbProfile.SelectedIndex = 0; }

        Icon MkTrayIcon(Color c, string label = "")
        {
            var b = new Bitmap(16, 16);
            using (var g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                g.Clear(Color.Transparent);

                // Hintergrund-Kreis
                using (var br = new SolidBrush(c)) g.FillEllipse(br, 0, 0, 15, 15);
                using (var pn = new Pen(Color.FromArgb(180, 255, 255, 255), 1.2f)) g.DrawEllipse(pn, 0, 0, 15, 15);

                // Text-Label im Icon
                if (!string.IsNullOrEmpty(label))
                {
                    float fontSize = label.Length > 2 ? 5.5f : (label.Length > 1 ? 6f : 7.5f);
                    using (var f = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var tb = new SolidBrush(Color.White))
                    {
                        var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                        g.DrawString(label, f, tb, new RectangleF(0, 0, 16, 16), sf);
                    }
                }
            }
            return Icon.FromHandle(b.GetHicon());
        }

        protected override void OnFormClosing(FormClosingEventArgs e) { if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); } else _tray.Visible = false; }
        protected override void OnLoad(EventArgs e) { base.OnLoad(e); UpdateTrayIcon(); UpdateWtsInfo(); }

        // ========== NETZWERK-WATCHER ==========
        Timer _netDebounce;
        string _lastNetworkHash = "";

        void InitNetworkWatcher()
        {
            // Bei IP-Adress\u00e4nderungen (WLAN-Wechsel, Kabel rein/raus, VPN connect/disconnect)
            NetworkChange.NetworkAddressChanged += OnNetworkChanged;
            // Bei Resume aus Sleep/Hibernate
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            // Nach Entsperren / Bildschirmwechsel das Fenster komplett neu zeichnen
            // (sonst bleiben nach Standby teils leere oder dunkle Flaechen stehen)
            SystemEvents.SessionSwitch += (s, e) =>
            {
                if (e.Reason == SessionSwitchReason.SessionUnlock || e.Reason == SessionSwitchReason.SessionLogon
                    || e.Reason == SessionSwitchReason.ConsoleConnect || e.Reason == SessionSwitchReason.RemoteConnect)
                    RepaintSoon();
            };
            SystemEvents.DisplaySettingsChanged += (s, e) => RepaintSoon();
        }

        // Zeichnet das gesamte Fenster inkl. aller Unterelemente neu
        void ForceRepaint()
        {
            try { if (!IsDisposed && Visible) { Invalidate(true); Update(); } } catch { }
        }

        // Neuzeichnen sofort und nochmals nach 1,5s (direkt nach dem Aufwachen ist die Anzeige oft noch nicht bereit)
        void RepaintSoon()
        {
            try
            {
                if (IsDisposed || !IsHandleCreated) return;
                if (InvokeRequired) { BeginInvoke(new Action(RepaintSoon)); return; }
                ForceRepaint();
                var t = new Timer();
                t.Interval = 1500;
                t.Tick += (s, e) => { t.Stop(); t.Dispose(); ForceRepaint(); };
                t.Start();
            }
            catch { }
        }

        protected override void OnActivated(EventArgs e) { base.OnActivated(e); try { Invalidate(true); } catch { } }

        void OnNetworkChanged(object sender, EventArgs e)
        {
            // Debounce: Netzwerk\u00e4nderungen kommen oft in Salven (2-5 Events hintereinander)
            AutoUpdater.RequestSoon("Netzwerkwechsel");
            if (InvokeRequired) { try { Invoke(new Action(() => ScheduleNetworkRecheck())); } catch { } return; }
            ScheduleNetworkRecheck();
        }

        void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume)
            {
                if (InvokeRequired) { try { Invoke(new Action(() => HandleResume())); } catch { } return; }
                HandleResume();
            }
        }

        readonly DateTime _appStartUtc = DateTime.UtcNow;
        bool _startupAutoLaunchDone = false;

        void HandleResume()
        {
            // Hard-Reset: laufenden Verbindungsvorgang inkl. aller Timer beenden, Button zuruecksetzen
            Log.Write("System", "Resume aus Standby/Ruhezustand");
            AutoUpdater.RequestSoon("Resume");
            _wtsConnected = false;
            _startupAutoLaunchDone = true; // nach Standby/Hibernate nie automatisch verbinden
            EndLaunch(null, Clr.T2, false);

            // Netzwerk-Hash zuruecksetzen damit DoNetworkRecheck auf jeden Fall durchlaeuft
            _lastNetworkHash = "";

            // Nach Resume warten bis Netzwerk steht, dann Neuerkennung (nur Proxy/Standort, kein VPN-Start)
            ScheduleNetworkRecheck(5000);
            RepaintSoon();
        }

        void ScheduleNetworkRecheck(int delayMs = 2000)
        {
            if (_netDebounce != null) { _netDebounce.Stop(); _netDebounce.Dispose(); }
            _netDebounce = new Timer();
            _netDebounce.Interval = delayMs;
            _netDebounce.Tick += (s, ev) =>
            {
                _netDebounce.Stop(); _netDebounce.Dispose(); _netDebounce = null;
                DoNetworkRecheck();
                ForceRepaint();
            };
            _netDebounce.Start();
        }

        void DoNetworkRecheck()
        {
            // Nur im AUTO-Modus automatisch reagieren
            if ((_cfg.LastMode ?? "").ToLower() != "auto") return;

            // Pr\u00fcfen ob sich das Netzwerk tats\u00e4chlich ge\u00e4ndert hat
            string currentHash = GetNetworkHash();
            if (currentHash == _lastNetworkHash) return;
            _lastNetworkHash = currentHash;
            Log.Write("System", "Netzwerkwechsel erkannt, Standort wird neu ermittelt");

            // Neuerkennung durchf\u00fchren
            _wtsConnected = false;
            SetActive(_btnAuto);
            AutoDetect();
            RebuildTrayMenu();

            // Automatischer Start von VPN + RDP nur einmalig direkt nach dem Programmstart (Anmeldung),
            // NICHT nach Standby/Aufklappen oder spaeteren Netzwerkwechseln. Sonst startet der Nutzer
            // die Verbindung selbst ueber "Arbeitsplatz starten".
            bool startupWindow = (DateTime.UtcNow - _appStartUtc).TotalSeconds < 120;
            if (_cfg.EnableRdp && startupWindow && !_startupAutoLaunchDone && !_cfg.AutoConnectOnStart
                && !ProxyManager.IsEnabled() && !_wtsConnected && !_rdpLaunchInProgress)
            {
                // Einstellung aus (Standard): nicht verbinden, nur einmal protokollieren
                _startupAutoLaunchDone = true;
                Log.Write("Verbindung", "Kein automatischer Start nach Programmstart (Einstellung aus)");
            }
            if (_cfg.EnableRdp && startupWindow && !_startupAutoLaunchDone && _cfg.AutoConnectOnStart
                && !ProxyManager.IsEnabled() && !_wtsConnected && !_rdpLaunchInProgress)
            {
                _startupAutoLaunchDone = true;
                // Kurz warten bis Netzwerk stabil ist, dann Arbeitsplatz starten
                var autoLaunchTimer = new Timer();
                autoLaunchTimer.Interval = 3000;
                autoLaunchTimer.Tick += (s, ev) =>
                {
                    autoLaunchTimer.Stop(); autoLaunchTimer.Dispose();
                    Log.Write("Verbindung", "Automatischer Start nach Programmstart");
                    LaunchWts();
                };
                autoLaunchTimer.Start();
            }
        }

        string GetNetworkHash()
        {
            try
            {
                var ips = new List<string>();
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                        if (addr.Address.AddressFamily == AddressFamily.InterNetwork)
                            ips.Add(addr.Address.ToString());
                }
                ips.Sort();
                return string.Join(",", ips);
            }
            catch { return ""; }
        }
    }

    public class DarkRenderer : ToolStripProfessionalRenderer
    {
        public DarkRenderer() : base(new DarkColors()) { }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) { e.TextColor = Clr.T1; base.OnRenderItemText(e); }
    }

    public class DarkColors : ProfessionalColorTable
    {
        public override Color MenuItemSelected { get { return Clr.CardHi; } }
        public override Color MenuItemBorder { get { return Clr.Brd; } }
        public override Color ToolStripDropDownBackground { get { return Clr.Card; } }
        public override Color ImageMarginGradientBegin { get { return Clr.Card; } }
        public override Color ImageMarginGradientMiddle { get { return Clr.Card; } }
        public override Color ImageMarginGradientEnd { get { return Clr.Card; } }
        public override Color SeparatorDark { get { return Clr.Brd; } }
        public override Color SeparatorLight { get { return Clr.Card; } }
    }

    static class Program
    {
        static System.Threading.Mutex _mutex;

        // Vor dem Neustart nach einem Update (auf dem UI-Thread = Besitzer-Thread aufrufen)
        public static void ReleaseSingleInstance()
        {
            try { if (_mutex != null) { _mutex.ReleaseMutex(); _mutex.Dispose(); _mutex = null; } } catch { }
        }

        // Zweite Instanz (Doppelklick) bittet die laufende Instanz ueber dieses Ereignis, ihr Fenster zu zeigen
        const string ShowEventName = "LoginPilot_ShowWindow";
        static System.Threading.EventWaitHandle _showEvent;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool AllowSetForegroundWindow(int dwProcessId);

        static void StartShowWindowListener(MainForm form)
        {
            try
            {
                _showEvent = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset, ShowEventName);
                var t = new System.Threading.Thread(() =>
                {
                    while (true)
                    {
                        _showEvent.WaitOne();
                        Log.Write("Start", "Zweite Instanz hat das Fenster angefordert");
                        try { if (form.IsHandleCreated) form.BeginInvoke(new Action(form.ShowMainWindow)); } catch { }
                    }
                }) { IsBackground = true, Name = "ShowWindowListener" };
                t.Start();
            }
            catch (Exception ex) { Log.Write("Start", "Fenster-Ereignis nicht verfuegbar: " + Log.Describe(ex)); }
        }

        // true = laufende Instanz lauscht und wurde benachrichtigt (aeltere Versionen lauschen nicht)
        static bool SignalShowWindow()
        {
            try
            {
                using (var ev = System.Threading.EventWaitHandle.OpenExisting(ShowEventName))
                {
                    AllowSetForegroundWindow(-1); // ASFW_ANY: laufende Instanz darf in den Vordergrund
                    return ev.Set();
                }
            }
            catch { return false; }
        }

        [STAThread]
        static int Main(string[] args)
        {
            bool cfg = false, updated = false, autostart = false;
            foreach (string a in args)
            {
                string l = a.ToLowerInvariant();
                if (l == "/updatecheck") return AutoUpdater.RunHeadless(); // ohne Fenster, Mutex, Neustart
                if (l == "/autostartcheck") return AutostartManager.RunCheckHeadless(); // ohne Fenster, Mutex
                if (l == "/selftest") return SelfTest.Run();
                if (l == "/k" || l == "-k") cfg = true;
                if (l == "/updated") updated = true;
                if (l == "/autostart") autostart = true;
            }

            // Prozess-Prioritaet erhoehen: LoginPilot startet schneller als normale
            // Hintergrundprozesse beim Windows-Login
            try { System.Diagnostics.Process.GetCurrentProcess().PriorityClass =
                System.Diagnostics.ProcessPriorityClass.AboveNormal; } catch { }

            Log.Write("Start", "LoginPilot v" + AutoUpdater.CurrentVersion + " gestartet, EXE: " + Application.ExecutablePath + (updated ? " (nach Update)" : ""));

            // Ist der Mutex belegt, still bis zu 15 s warten: der Updater aus 3.3/3.4 startet
            // die neue EXE ohne /updated und beendet die alte Instanz erst danach
            _mutex = new System.Threading.Mutex(false, "LoginPilot_SingleInstance");
            bool owned;
            try { owned = _mutex.WaitOne(0, false); }
            catch (System.Threading.AbandonedMutexException) { owned = true; }
            if (!owned && autostart)
            {
                // Run-Eintrag und geplante Aufgabe koennen beide starten: zweite Instanz still beenden
                Log.Write("Start", "Zweite Instanz (/autostart) still beendet");
                return 0;
            }
            if (!owned && !updated && SignalShowWindow())
            {
                // Laufende Instanz (ab 3.5) hat das Fenster geholt. Kurz pruefen, ob sie sich gerade beendet;
                // dann normal starten statt ohne LoginPilot dazustehen.
                bool frei;
                try { frei = _mutex.WaitOne(1500, false); }
                catch (System.Threading.AbandonedMutexException) { frei = true; }
                if (!frei)
                {
                    Log.Write("Start", "Andere Instanz laeuft bereits, Fenster der laufenden Instanz angefordert");
                    return 0;
                }
                owned = true;
                Log.Write("Start", "Laufende Instanz hat sich beendet, starte normal");
            }
            if (!owned)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try { owned = _mutex.WaitOne(15000, false); }
                catch (System.Threading.AbandonedMutexException) { owned = true; }
                if (owned) Log.Write("Start", "Auf Freigabe der alten Instanz gewartet: " + (sw.ElapsedMilliseconds / 1000.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s");
            }
            if (!owned && !updated && SignalShowWindow())
            {
                Log.Write("Start", "Andere Instanz laeuft bereits, Fenster der laufenden Instanz angefordert");
                return 0;
            }
            if (!owned)
            {
                Log.Write("Start", "Andere Instanz laeuft bereits, Start abgebrochen");
                MessageBox.Show("LoginPilot läuft bereits.\n\nDoppelklick auf das Tray-Icon zum Öffnen.", "LoginPilot", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);

            var form = new MainForm(cfg, updated);
            StartShowWindowListener(form);
            // Benutzer-Autostart setzen/reparieren, im Hintergrund (schtasks-Abfrage blockiert den Start nicht)
            System.Threading.ThreadPool.QueueUserWorkItem(_ => AutostartManager.EnsureUserAutostart());
            // Auto-Update im Hintergrund pruefen - blockiert den Start nicht
            AutoUpdater.StartBackground();
            Application.Run(form);
            return 0;
        }
    }
}
