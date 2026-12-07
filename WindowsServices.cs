using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CampusNetwork
{
    internal enum InternetState { Online, Portal, Offline }
    internal enum CampusSessionState { Unknown, SignedOut, SignedIn }

    internal sealed class InternetObservation
    {
        internal readonly InternetState State;
        internal readonly Uri PortalPage;
        internal readonly CampusSessionState CampusSession;
        internal readonly bool ProxyUnreachable;
        internal readonly string NetworkId, TargetLabel, Detail;

        internal InternetObservation(InternetState state, Uri portalPage = null,
            CampusSessionState campusSession = CampusSessionState.Unknown, bool proxyUnreachable = false,
            string networkId = null, string targetLabel = null, string detail = null)
        {
            State = state;
            PortalPage = portalPage;
            CampusSession = campusSession;
            ProxyUnreachable = proxyUnreachable;
            NetworkId = networkId;
            TargetLabel = targetLabel;
            Detail = detail;
        }
    }

    internal static class InternetProbe
    {
        private static readonly HttpClient Client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false
        }) { Timeout = TimeSpan.FromSeconds(6), MaxResponseContentBufferSize = 8192 };
        private static readonly Uri[] PublicPages = {
            new Uri("https://www.baidu.com/"),
            new Uri("https://www.sogou.com/robots.txt"),
            new Uri("https://www.bilibili.com/robots.txt")
        };

        internal static async Task<InternetObservation> Check(CancellationToken token)
        {
            var marker = ProbePortal(token);
            bool direct = await AnyWebPage(Client, PublicPages, token).ConfigureAwait(false);
            var windows = await marker.ConfigureAwait(false);
            bool proxyUnreachable = direct && await SystemProxyUnreachable(token).ConfigureAwait(false);
            return Classify(direct, windows, CampusSessionState.Unknown, proxyUnreachable);
        }

        internal static InternetObservation Classify(bool directWeb, InternetObservation marker, CampusSessionState session,
            bool proxyUnreachable = false)
        {
            // An explicit captive redirect is stronger evidence than a single reachable
            // site. A kernel status of zero alone is not: ePortal can report an online IP.
            var state = marker.PortalPage != null ? InternetState.Portal :
                directWeb ? InternetState.Online :
                marker.State == InternetState.Portal || session == CampusSessionState.SignedOut ? InternetState.Portal : InternetState.Offline;
            return new InternetObservation(state, marker.PortalPage, session, proxyUnreachable);
        }

        private static async Task<bool> SystemProxyUnreachable(CancellationToken token)
        {
            try
            {
                var proxy = WebRequest.GetSystemWebProxy();
                var proxied = PublicPages.Where(url => !proxy.IsBypassed(url)).ToArray();
                if (proxied.Length == 0) return false;
                using (var client = new HttpClient(new HttpClientHandler {
                    AllowAutoRedirect = false, UseCookies = false, UseProxy = true, Proxy = proxy
                }) { Timeout = TimeSpan.FromSeconds(4) })
                    return !await AnyWebPage(client, proxied, token).ConfigureAwait(false);
            }
            catch (WebException) { return false; }
        }

        private static async Task<bool> AnyWebPage(HttpClient client, Uri[] targets, CancellationToken token)
        {
            var results = await Task.WhenAll(targets.Select(url => ProbeWebPage(client, url, token))).ConfigureAwait(false);
            return results.Any(success => success);
        }

        private static async Task<bool> ProbeWebPage(HttpClient client, Uri url, CancellationToken token)
        {
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
                    using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
                    {
                        var type = response.Content.Headers.ContentType;
                        return response.StatusCode == HttpStatusCode.OK && type != null &&
                            (type.MediaType == "text/plain" || type.MediaType == "text/html") &&
                            response.Content.Headers.ContentLength != 0;
                    }
                }
            }
            catch (OperationCanceledException) { token.ThrowIfCancellationRequested(); }
            catch (HttpRequestException) { }
            catch (IOException) { }
            return false;
        }

        private static async Task<InternetObservation> ProbePortal(CancellationToken token)
        {
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, "http://www.msftconnecttest.com/connecttest.txt"))
                {
                    request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
                    using (var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
                    {
                        int status = (int)response.StatusCode;
                        if ((status >= 300 && status < 400 && status != 304) || status == 511)
                        {
                            Uri location = response.Headers.Location;
                            return new InternetObservation(InternetState.Portal, Drcom.IsPortalPage(location) ? location : null);
                        }
                        if (status != 200) return new InternetObservation(InternetState.Offline);
                        const string expected = "Microsoft Connect Test";
                        var buffer = new byte[64];
                        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
                        {
                            deadline.CancelAfter(TimeSpan.FromSeconds(3));
                            using (deadline.Token.Register(response.Dispose))
                            using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                            {
                                int size = 0;
                                while (size < buffer.Length)
                                {
                                    int read = await stream.ReadAsync(buffer, size, buffer.Length - size, deadline.Token).ConfigureAwait(false);
                                    if (read == 0) break;
                                    size += read;
                                }
                                string content = Encoding.UTF8.GetString(buffer, 0, size).Trim();
                                return new InternetObservation(content == expected ? InternetState.Online : InternetState.Portal);
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) { token.ThrowIfCancellationRequested(); }
            catch (HttpRequestException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { token.ThrowIfCancellationRequested(); }
            return new InternetObservation(InternetState.Offline);
        }
    }

    internal static class WindowsServices
    {
        private static readonly Guid NetworkListManager = new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B");
        private static readonly Lazy<string> HotspotScript = new Lazy<string>(LoadHotspotScript);

        internal static string[] ConnectedNetworks()
        {
            dynamic manager = Activator.CreateInstance(Type.GetTypeFromCLSID(NetworkListManager));
            object collection = null;
            try
            {
                collection = manager.GetNetworks(1); // NLM_ENUM_NETWORK_CONNECTED
                var names = new List<string>();
                foreach (dynamic network in (System.Collections.IEnumerable)collection)
                {
                    try { names.Add((string)network.GetName()); }
                    finally { Marshal.ReleaseComObject(network); }
                }
                return names.ToArray();
            }
            finally
            {
                if (collection != null) Marshal.ReleaseComObject(collection);
                Marshal.ReleaseComObject(manager);
            }
        }

        private static string LoadHotspotScript()
        {
            using (var resource = typeof(WindowsServices).Assembly.GetManifestResourceStream("CampusNetwork.Hotspot"))
            using (var reader = new StreamReader(resource)) return reader.ReadToEnd();
        }

        internal static string Hotspot(bool ensure, CancellationToken token)
        {
            string powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            string script = "& {\n" + HotspotScript.Value + "\n} -Mode " + (ensure ? "Ensure" : "Status");
            string argument = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            var settings = new ProcessStartInfo(powershell, "-NoLogo -NoProfile -NonInteractive -EncodedCommand " + argument)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
            };
            token.ThrowIfCancellationRequested();
            using (var process = Process.Start(settings))
            {
                try
                {
                    var output = process.StandardOutput.ReadToEndAsync();
                    var watch = Stopwatch.StartNew();
                    while (!process.WaitForExit(200))
                    {
                        token.ThrowIfCancellationRequested();
                        if (watch.Elapsed.TotalSeconds >= 25) return "热点查询超时，下轮重试";
                    }
                    if (!output.Wait(1000) || process.ExitCode != 0) return "热点接口未返回状态，下轮重试";
                    var result = new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(output.Result);
                    if (result["status"] == "on") return "移动热点已开启";
                    if (result["status"] == "started") return "移动热点已自动开启";
                    if (result["status"] == "off") return "移动热点已关闭";
                    return "移动热点暂不可用（" + result["detail"] + "），下轮重试";
                }
                finally
                {
                    try { if (!process.HasExited) process.Kill(); }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                }
            }
        }
    }
}
