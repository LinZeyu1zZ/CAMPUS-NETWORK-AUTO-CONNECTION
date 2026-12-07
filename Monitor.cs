using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace CampusNetwork
{
    public sealed class Settings
    {
        private const string RunEntry = "CampusNetworkKeeper";
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private static readonly string DirectoryPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), RunEntry);
        private static readonly string FilePath = Path.Combine(DirectoryPath, "settings.json");

        public int Interval { get; set; }
        public bool KeepHotspot { get; set; }
        public string ProtectedCredentials { get; set; }
        public string CampusNetworks { get; set; }
        public string WifiProfile { get; set; }

        public Settings()
        {
            Interval = 15;
            KeepHotspot = true;
            CampusNetworks = "ahu.dot1x, ahu.portal";
            WifiProfile = "ahu.portal";
        }

        internal static Settings Load()
        {
            if (!File.Exists(FilePath)) return new Settings();
            var settings = new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
            settings.Interval = Math.Max(5, Math.Min(300, settings.Interval));
            return settings;
        }

        internal void Save()
        {
            Directory.CreateDirectory(DirectoryPath);
            string temporary = Path.Combine(DirectoryPath, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(this));
                if (File.Exists(FilePath)) File.Replace(temporary, FilePath, null);
                else File.Move(temporary, FilePath);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        internal static bool IsAutoStartEnabled()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey, false))
                return key != null && key.GetValue(RunEntry) != null;
        }

        internal static void SetAutoStart(bool enabled, string exe)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (enabled) key.SetValue(RunEntry, "\"" + exe + "\" --auto-start", RegistryValueKind.String);
                else key.DeleteValue(RunEntry, false);
            }
        }
    }

    internal sealed class MonitorResult
    {
        internal string Network, Hotspot, Action, Target;
    }

    internal sealed class NetworkMonitor
    {
        private readonly Settings settings;
        private readonly CampusCredentials credentials;
        private readonly string[] campusNetworks;
        private readonly Stopwatch runtime = Stopwatch.StartNew();
        private int failedChecks;
        private int temporaryFailures;
        private string loginHold;
        private TimeSpan nextLoginAttempt;
        private TimeSpan nextWifiAttempt;
        private string targetNetwork;

        internal NetworkMonitor(Settings settings, CampusCredentials credentials)
        {
            this.settings = settings;
            this.credentials = credentials;
            campusNetworks = (settings.CampusNetworks ?? "").Split(',').Select(name => name.Trim())
                .Where(name => name.Length > 0).ToArray();
        }

        internal async Task<MonitorResult> Check(CancellationToken token)
        {
            var internet = await Observe(token).ConfigureAwait(false);
            var result = await Check(internet, token, WindowsServices.ConnectedNetworks, WifiProfiles.Connect,
                (page, cancellation) => ScriptLogin.Run(credentials, cancellation),
                Observe, WindowsServices.Hotspot, true).ConfigureAwait(false);
            result.Target = internet.TargetLabel + " / " + internet.NetworkId;
            return result;
        }

        internal Task<InternetObservation> Observe(CancellationToken token)
        {
            return ScriptLogin.Observe(token);
        }

        private bool IsCampusNetwork(string[] networks)
        {
            return networks.Intersect(campusNetworks, StringComparer.OrdinalIgnoreCase).Any();
        }

        internal async Task<MonitorResult> Check(InternetObservation internet, CancellationToken token, Func<string[]> connectedNetworks,
            Func<string, string> connectWifi, Func<Uri, CancellationToken, Task<LoginResult>> login,
            Func<CancellationToken, Task<InternetObservation>> verifyInternet, Func<bool, CancellationToken, string> checkHotspot,
            bool useVerifiedScript = false)
        {
            token.ThrowIfCancellationRequested();
            if (useVerifiedScript && targetNetwork != internet.NetworkId)
            {
                targetNetwork = internet.NetworkId;
                failedChecks = temporaryFailures = 0;
                loginHold = null;
                nextLoginAttempt = nextWifiAttempt = TimeSpan.Zero;
            }
            var result = new MonitorResult { Hotspot = settings.KeepHotspot ? "等待互联网恢复" : "自动热点已关闭" };
            if (internet.State == InternetState.Online) return Online(result, token, checkHotspot, internet.ProxyUnreachable);

            failedChecks = Math.Min(failedChecks + 1, 2);
            result.Network = internet.CampusSession == CampusSessionState.SignedOut
                ? "校园网未认证，网页访问受限"
                : internet.State == InternetState.Portal ? "检测到校园网门户" : "互联网暂不可用";
            if (settings.KeepHotspot && internet.CampusSession == CampusSessionState.SignedOut)
                result.Hotspot = "等待校园网完成认证";
            if (failedChecks < 2) return result;

            bool campus = useVerifiedScript || internet.CampusSession == CampusSessionState.SignedOut || internet.PortalPage != null ||
                IsCampusNetwork(connectedNetworks());
            if (campus && ((credentials != null && credentials.Valid) || (useVerifiedScript && ScriptLogin.HasSavedCredentials)))
            {
                if (loginHold != null)
                {
                    result.Action = loginHold;
                    return result;
                }
                if (runtime.Elapsed >= nextLoginAttempt)
                {
                    token.ThrowIfCancellationRequested();
                    var response = await login(internet.PortalPage, token).ConfigureAwait(false);
                    result.Action = response.Detail;
                    if (response.State == LoginState.Accepted || response.State == LoginState.AlreadyOnline)
                    {
                        temporaryFailures = 0;
                        nextLoginAttempt = runtime.Elapsed.Add(TimeSpan.FromSeconds(60));
                        var confirmation = await verifyInternet(token).ConfigureAwait(false);
                        if (confirmation.State == InternetState.Online)
                            return Online(result, token, checkHotspot, confirmation.ProxyUnreachable);
                        if (response.State == LoginState.AlreadyOnline)
                        {
                            nextLoginAttempt = runtime.Elapsed.Add(TimeSpan.FromMinutes(5));
                            result.Action += "，但网页探测仍未通过，5 分钟内不重复提交";
                        }
                        else result.Action += "，等待网页验证";
                        return result;
                    }
                    if (response.State != LoginState.Temporary)
                    {
                        loginHold = result.Action + "。后台认证已暂停，检查设置后重新开始监控。";
                        result.Action = loginHold;
                        return result;
                    }
                    temporaryFailures = Math.Min(temporaryFailures + 1, 5);
                    int seconds = Math.Min(300, 30 << (temporaryFailures - 1));
                    nextLoginAttempt = runtime.Elapsed.Add(TimeSpan.FromSeconds(seconds));
                    result.Action += "，将在 " + seconds + " 秒后重试";
                }
                if (internet.State == InternetState.Portal) return result;
            }
            else if (campus) result.Action = "尚未配置校园网账号和密码，后台认证未启动。";
            else if (internet.State == InternetState.Portal) result.Action = "当前网页门户未匹配配置的校园网。";

            if (!useVerifiedScript && internet.State == InternetState.Offline && !String.IsNullOrWhiteSpace(settings.WifiProfile) && runtime.Elapsed >= nextWifiAttempt)
            {
                nextWifiAttempt = runtime.Elapsed.Add(TimeSpan.FromSeconds(60));
                try
                {
                    string wifi = connectWifi(settings.WifiProfile) ?? "已请求 Windows 连接已保存的 Wi-Fi。";
                    if (result.Action == null) result.Action = wifi;
                }
                catch (Win32Exception ex) { result.Action = "Wi-Fi 连接请求失败（" + ex.NativeErrorCode + "）。"; }
            }
            return result;
        }

        private MonitorResult Online(MonitorResult result, CancellationToken token, Func<bool, CancellationToken, string> checkHotspot,
            bool proxyUnreachable)
        {
            failedChecks = temporaryFailures = 0;
            nextLoginAttempt = nextWifiAttempt = TimeSpan.Zero;
            result.Network = proxyUnreachable ? "直连网页可用，系统代理访问失败" : "互联网已连接";
            if (settings.KeepHotspot)
            {
                try { result.Hotspot = checkHotspot(true, token); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { result.Hotspot = "热点检查出错（" + ex.GetType().Name + "），下轮重试"; }
            }
            return result;
        }
    }
}
