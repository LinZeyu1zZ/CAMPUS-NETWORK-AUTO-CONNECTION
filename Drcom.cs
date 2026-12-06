using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.Script.Serialization;

namespace CampusNetwork
{
    internal sealed class CampusCredentials
    {
        internal readonly string Account, Password;
        internal bool Valid { get { return !String.IsNullOrWhiteSpace(Account) && !String.IsNullOrEmpty(Password); } }

        internal CampusCredentials(string account, string password)
        {
            Account = (account ?? "").Trim();
            Password = password ?? "";
        }

        internal string Protect()
        {
            if (!Valid) return null;
            byte[] data = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(new[] { Account, Password }));
            try { return Convert.ToBase64String(ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser)); }
            finally { Array.Clear(data, 0, data.Length); }
        }

        internal static CampusCredentials Unprotect(string saved)
        {
            if (String.IsNullOrEmpty(saved)) return null;
            byte[] data = ProtectedData.Unprotect(Convert.FromBase64String(saved), null, DataProtectionScope.CurrentUser);
            try
            {
                var fields = new JavaScriptSerializer().Deserialize<string[]>(Encoding.UTF8.GetString(data));
                return fields != null && fields.Length == 2 ? new CampusCredentials(fields[0], fields[1]) : null;
            }
            finally { Array.Clear(data, 0, data.Length); }
        }

        internal static CampusCredentials ImportLegacy(string path)
        {
            if (!File.Exists(path)) return null;
            string account = null, password = null;
            bool matchesPortal = false;
            foreach (string line in File.ReadLines(path))
            {
                int separator = line.IndexOf('=');
                if (separator < 1) continue;
                string value = line.Substring(separator + 1);
                switch (line.Substring(0, separator).Trim())
                {
                    case "zLineEdit": account = PlainQtValue(value); break;
                    case "mLineEdit": password = PlainQtValue(value); break;
                    case "curlEdit":
                        string normalized = value.Replace("^&", "&").Replace("\\&", "&");
                        matchesPortal = normalized.IndexOf(Drcom.Endpoint + "?c=Portal&a=login", StringComparison.OrdinalIgnoreCase) >= 0;
                        break;
                }
            }
            var result = new CampusCredentials(account, password);
            return matchesPortal && result.Valid ? result : null;
        }

        private static string PlainQtValue(string value)
        {
            if (value.StartsWith("@") || value.IndexOfAny(new[] { '\\', '"' }) >= 0) return null;
            return value;
        }
    }

    internal enum LoginState { Accepted, AlreadyOnline, Temporary, Rejected, Manual }

    internal sealed class LoginResult
    {
        internal readonly LoginState State;
        internal readonly string Detail;

        internal LoginResult(LoginState state, string detail) { State = state; Detail = detail; }
    }

    internal sealed class PortalContext
    {
        internal string Ip, Ipv6, Mac, AcIp, AcName, JsVersion;
    }

    internal static class Drcom
    {
        internal const string Endpoint = "http://172.16.253.3:801/eportal/";
        private const string Homepage = "http://172.16.253.3/";
        private const string Callback = "dr1003";
        private const string StatusCallback = "dr1001";
        private static readonly Regex LoginInputs = new Regex(@"<input\b[^>]*>", RegexOptions.IgnoreCase);
        private static readonly Regex CaptchaName = new Regex(@"\bname\s*=\s*['""\\]*(?:captcha|verifycode|checkcode)\b", RegexOptions.IgnoreCase);
        private static readonly HttpClient Client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        }) { Timeout = TimeSpan.FromSeconds(6), MaxResponseContentBufferSize = 384 * 1024 };

        internal static bool IsPortalPage(Uri uri)
        {
            return uri != null && uri.IsAbsoluteUri && uri.Scheme == "http" && uri.Host == "172.16.253.3" &&
                uri.Port == 80 && uri.UserInfo.Length == 0 &&
                (uri.AbsolutePath == "/" || Regex.IsMatch(uri.AbsolutePath, @"^/(?:a\d{0,2}|0)\.htm$", RegexOptions.IgnoreCase));
        }

        internal static async Task<CampusSessionState> CheckSession(bool portalWifi, CancellationToken token)
        {
            string url = Homepage + "drcom/chkstatus?callback=" + StatusCallback + "&v=" + CacheBuster();
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var request = new HttpRequestMessage(HttpMethod.Get, url))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(3));
                request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true, NoStore = true };
                try
                {
                    using (var response = await Client.SendAsync(request, deadline.Token).ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode) return CampusSessionState.Unknown;
                        string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        return InterpretSession(body, portalWifi, address =>
                        {
                            var adapter = FindLocalAdapter(address);
                            return adapter == null ? (NetworkInterfaceType?)null : adapter.NetworkInterfaceType;
                        });
                    }
                }
                catch (OperationCanceledException) { token.ThrowIfCancellationRequested(); }
                catch (HttpRequestException) { }
            }
            return CampusSessionState.Unknown;
        }

        internal static CampusSessionState InterpretSession(string body, bool portalWifi, Func<string, NetworkInterfaceType?> adapterType)
        {
            var reply = ParseReply(body, StatusCallback);
            if (reply == null) return CampusSessionState.Unknown;
            string result = ReplyField(reply, "result");
            if (result != "0" && result != "1") return CampusSessionState.Unknown;
            string ip = First(ReplyField(reply, "v46ip"), ReplyField(reply, "ss5"), ReplyField(reply, "v4ip"));
            uint value;
            if (!ToIpv4(ip, out value) || value == 0) return CampusSessionState.Unknown;
            var adapter = adapterType(ip);
            bool ethernet = adapter == NetworkInterfaceType.Ethernet || adapter == NetworkInterfaceType.GigabitEthernet ||
                adapter == NetworkInterfaceType.FastEthernetFx || adapter == NetworkInterfaceType.FastEthernetT;
            if (!ethernet && !(portalWifi && adapter == NetworkInterfaceType.Wireless80211))
                return CampusSessionState.Unknown;
            return result == "0" ? CampusSessionState.SignedOut : CampusSessionState.SignedIn;
        }

        internal static async Task<LoginResult> Login(CampusCredentials credentials, Uri redirect, CancellationToken token)
        {
            try
            {
                var context = await ReadContext(redirect, token).ConfigureAwait(false);
                using (var request = new HttpRequestMessage(HttpMethod.Get, BuildRequest(context, credentials)))
                {
                    request.Headers.Referrer = new Uri(Homepage);
                    request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true, NoStore = true };
                    using (var response = await Client.SendAsync(request, token).ConfigureAwait(false))
                    {
                        int status = (int)response.StatusCode;
                        if (!response.IsSuccessStatusCode)
                        {
                            var state = status >= 500 ? LoginState.Temporary : LoginState.Rejected;
                            return new LoginResult(state, "认证接口返回 HTTP " + status.ToString(CultureInfo.InvariantCulture));
                        }
                        return Interpret(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                    }
                }
            }
            catch (InvalidDataException ex) { return new LoginResult(LoginState.Manual, ex.Message); }
            catch (OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
                return new LoginResult(LoginState.Temporary, "校园网认证请求超时");
            }
            catch (HttpRequestException) { return new LoginResult(LoginState.Temporary, "暂时无法访问校园网认证服务器"); }
        }

        internal static async Task<PortalContext> ReadContext(Uri redirect, CancellationToken token)
        {
            Uri page = IsPortalPage(redirect) ? redirect : new Uri(Homepage);
            string html = await ReadPortalText(page, token).ConfigureAwait(false);
            if (html.IndexOf("Dr.COMWebLoginID_0.htm", StringComparison.OrdinalIgnoreCase) < 0)
                throw new InvalidDataException("网关未返回标准 Dr.COM 登录页");

            var query = HttpUtility.ParseQueryString(page.Query);
            string ip = First(query["wlanuserip"], query["wlan_user_ip"], query["ip"], query["userip"], query["uip"],
                Variable(html, "v46ip"), Variable(html, "ss5"));
            uint address;
            NetworkInterface adapter = FindLocalAdapter(ip);
            if (!ToIpv4(ip, out address) || address == 0 || adapter == null)
                throw new InvalidDataException("门户返回的 IPv4 与本机活动网卡不匹配");

            string mac = PortalMac(First(query["wlanusermac"], query["wlan_user_mac"], query["mac"], query["usermac"], Variable(html, "ss4")));

            string version = Variable(html, "fileVersion");
            if (!Regex.IsMatch(version, @"^\d{6,24}$")) throw new InvalidDataException("校园网门户页面格式已变化");
            string bootstrap = await ReadPortalText(new Uri(Homepage + "a41.js?version=" + version), token).ConfigureAwait(false);
            var package = Regex.Match(bootstrap, @"\bname\s*:\s*['""](\d{4,12})['""]");
            string jsVersion = Variable(bootstrap, "jsVersion");
            if (!package.Success || !Regex.IsMatch(jsVersion, @"^\d+\.\d+\.\d+$"))
                throw new InvalidDataException("校园网脚本配置已变化");

            string basePath = Endpoint + "extern/" + package.Groups[1].Value + "/";
            string config = await ReadPortalText(new Uri(basePath + "config.js?version=" + version), token).ConfigureAwait(false);
            int templateIndex = PickTemplate(config, address);
            string template = await ReadPortalText(new Uri(basePath + "ip/" + templateIndex + "/pc.js?v=_" + version), token).ConfigureAwait(false);
            VerifyPasswordForm(template + "\n" + config + "\n" + bootstrap);

            return new PortalContext {
                Ip = ip, Mac = mac,
                Ipv6 = First(query["wlan_user_ipv6"], query["wlanuseripv6"], query["ipv6"], Variable(html, "myv6ip")),
                AcIp = First(query["wlanacip"], query["wlan_ac_ip"], query["acip"], query["switchip"], query["nasip"], query["nas-ip"]),
                AcName = First(query["wlanacname"], query["wlan_ac_name"], query["sysname"], query["nasname"], query["nas-name"]),
                JsVersion = jsVersion
            };
        }

        private static async Task<string> ReadPortalText(Uri uri, CancellationToken token)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
            {
                request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
                using (var response = await Client.SendAsync(request, token).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        int status = (int)response.StatusCode;
                        if (status >= 500) throw new HttpRequestException("Portal unavailable");
                        throw new InvalidDataException("无法读取校园网登录配置（HTTP " + status + "）");
                    }
                    var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    return Encoding.GetEncoding(936).GetString(bytes);
                }
            }
        }

        private static string First(params string[] values)
        {
            return (values.FirstOrDefault(value => !String.IsNullOrWhiteSpace(value)) ?? "").Trim();
        }

        private static string Variable(string text, string name)
        {
            var m = Regex.Match(text, @"(?:^|[;\s])" + name + @"\s*=\s*(['""])(.*?)\1", RegexOptions.Multiline);
            return m.Success ? m.Groups[2].Value.Trim() : "";
        }

        private static bool ToIpv4(string text, out uint value)
        {
            value = 0;
            IPAddress ip;
            if (!IPAddress.TryParse(text, out ip) || ip.AddressFamily != AddressFamily.InterNetwork) return false;
            foreach (byte octet in ip.GetAddressBytes()) value = (value << 8) | octet;
            return true;
        }

        private static NetworkInterface FindLocalAdapter(string ip)
        {
            var adapters = NetworkInterface.GetAllNetworkInterfaces().Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                adapter.GetIPProperties().UnicastAddresses.Any(address => address.Address.ToString() == ip)).ToArray();
            return adapters.Length == 1 ? adapters[0] : null;
        }

        internal static int PickTemplate(string config, uint address)
        {
            if (!Regex.IsMatch(config, @"\bpageSetting\s*=\s*2\s*;"))
                throw new InvalidDataException("校园网门户已切换登录配置类型");

            int selectedIndex = -1;
            string[] selected = null;
            foreach (Match m in Regex.Matches(config, @"\bipPageAry\[(\d{1,4})\]\s*=\s*""([^""\r\n]+)"""))
            {
                int index = Int32.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                string[] fields = m.Groups[2].Value.Split('|');
                if (fields.Length < 8) continue;
                if (index == 0 || (fields[5] == "1" && InRanges(address, fields[1], fields[2])))
                {
                    selectedIndex = index;
                    selected = fields;
                    if (index != 0) break;
                }
            }
            if (selected == null || selected[selected.Length - 2] != "1")
                throw new InvalidDataException("当前网段未使用已验证的 Dr.COM 账号密码认证");
            return selectedIndex;
        }

        private static bool InRanges(uint address, string starts, string ends)
        {
            string[] low = starts.Split(';'), high = ends.Split(';');
            if (low.Length != high.Length) return false;
            for (int i = 0; i < low.Length; i++)
            {
                uint left, right;
                if (ToIpv4(low[i], out left) && ToIpv4(high[i], out right) && address >= left && address <= right) return true;
            }
            return false;
        }

        internal static void VerifyPasswordForm(string script)
        {
            if (script.IndexOf("DDDDD", StringComparison.OrdinalIgnoreCase) < 0 ||
                script.IndexOf("upass", StringComparison.OrdinalIgnoreCase) < 0)
                throw new InvalidDataException("当前门户页面没有标准账号密码表单");
            foreach (Match input in LoginInputs.Matches(script))
            {
                if (CaptchaName.IsMatch(input.Value) && !Regex.IsMatch(input.Value, @"display\s*:\s*none\b", RegexOptions.IgnoreCase))
                    throw new InvalidDataException("校园网门户要求验证码，后台认证已暂停");
            }
            if (Regex.IsMatch(script, @"\b(?:enMd5|enPerceive|customPerceive|password_cut)\s*=\s*['""]?[1-9]", RegexOptions.IgnoreCase))
                throw new InvalidDataException("校园网门户当前的密码处理方式与标准登录不同");
        }

        internal static string PortalMac(string supplied)
        {
            string mac = supplied.Replace(":", "").Replace("-", "");
            return Regex.IsMatch(mac, "^[0-9A-Fa-f]{12}$") ? mac : "000000000000";
        }

        internal static Uri BuildRequest(PortalContext context, CampusCredentials credentials)
        {
            var data = new[] {
                Field("c", "Portal"), Field("a", "login"), Field("callback", Callback), Field("login_method", "1"),
                Field("user_account", credentials.Account), Field("user_password", credentials.Password),
                Field("wlan_user_ip", context.Ip), Field("wlan_user_ipv6", context.Ipv6), Field("wlan_user_mac", context.Mac),
                Field("wlan_ac_ip", context.AcIp), Field("wlan_ac_name", context.AcName), Field("jsVersion", context.JsVersion),
                Field("v", CacheBuster())
            };
            return new Uri(Endpoint + "?" + String.Join("&", data));
        }

        private static string Field(string name, string value)
        {
            return name + "=" + Uri.EscapeDataString(value ?? "");
        }

        private static string CacheBuster()
        {
            return (500 + (Environment.TickCount & Int32.MaxValue) % 10000).ToString(CultureInfo.InvariantCulture);
        }

        internal static LoginResult Interpret(string body)
        {
            var reply = ParseReply(body, Callback);
            if (reply != null)
            {
                string result = ReplyField(reply, "result");
                string code = ReplyField(reply, "ret_code");
                if (result == "1" || result == "ok") return new LoginResult(LoginState.Accepted, "网关已接受认证");
                if (code == "2") return new LoginResult(LoginState.AlreadyOnline, "网关报告当前设备已在线");
                if (code == "3" || code == "6" || code == "8") return new LoginResult(LoginState.Temporary, "校园网认证暂不可用（" + code + "）");
                if (code == "1" || code == "4")
                    return new LoginResult(LoginState.Rejected, DescribeRejection(reply, code));
                if (result.Length > 0 || code.Length > 0)
                    return new LoginResult(LoginState.Rejected, "校园网网关拒绝认证" + (Regex.IsMatch(code, @"^-?\d{1,5}$") ? "（" + code + "）" : ""));
            }
            return new LoginResult(LoginState.Manual, "校园网返回了无法识别的认证响应");
        }

        private static Dictionary<string, object> ParseReply(string body, string callback)
        {
            string json = body.Trim();
            Match wrapper = Regex.Match(json, @"^" + callback + @"\s*\((.*)\)\s*;?\s*$", RegexOptions.Singleline);
            if (wrapper.Success) json = wrapper.Groups[1].Value;
            try { return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json); }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            return null;
        }

        private static string DescribeRejection(Dictionary<string, object> reply, string code)
        {
            string detail = ReplyField(reply, "errcode");
            if (String.IsNullOrWhiteSpace(detail))
            {
                string message = ReplyField(reply, "msg");
                if (message.Length > 0 && message.Length <= 4096)
                {
                    try { detail = Encoding.GetEncoding(936).GetString(Convert.FromBase64String(message)); }
                    catch (FormatException) { }
                }
            }

            string classification = ClassifyRejection(detail ?? "");
            return "网关拒绝认证（Dr.COM " + code + "）：" + classification;
        }

        private static string ClassifyRejection(string detail)
        {
            var userId = Regex.Match(detail, @"\buserid\s+error([123])\b", RegexOptions.IgnoreCase);
            if (userId.Success) return userId.Groups[1].Value == "1" ? "账号不存在" : "密码错误";

            var radius = Regex.Match(detail, @"\bErrCode\s*=\s*(\d{1,3})\b", RegexOptions.IgnoreCase);
            if (radius.Success)
            {
                switch (radius.Groups[1].Value)
                {
                    case "04":
                    case "09": return "账号配额不足";
                    case "05": return "账号停用";
                    case "81": return "账号或密码不匹配";
                    case "86": return "IP 或网卡绑定不匹配";
                    case "88": return "终端 IP 冲突";
                    case "94": return "在线设备数量已达上限";
                }
            }

            if (Regex.IsMatch(detail, @"\b(?:ldap auth error|auth error(?:99|198|199))\b", RegexOptions.IgnoreCase))
                return "账号或密码不匹配";
            if (Regex.IsMatch(detail, @"\b(?:UserName_Err|Passwd_Err|Status_Err)\b", RegexOptions.IgnoreCase))
                return "运营商账号绑定或状态异常";
            if (Regex.IsMatch(detail, @"\b(?:Limit Users Err|User's maxsession limit reached)\b", RegexOptions.IgnoreCase))
                return "运营商会话数量已达上限";
            if (Regex.IsMatch(detail, @"\bauth error258\b", RegexOptions.IgnoreCase)) return "账号受登录区域限制";
            if (detail.IndexOf("Mac, IP, NASip, PORT err(6)!", StringComparison.OrdinalIgnoreCase) >= 0)
                return "网关提示首次登录需要修改密码";
            return "网关未提供可识别的详细原因";
        }

        private static string ReplyField(Dictionary<string, object> reply, string key)
        {
            object value;
            return reply.TryGetValue(key, out value) ? Convert.ToString(value, CultureInfo.InvariantCulture) : "";
        }
    }
}
