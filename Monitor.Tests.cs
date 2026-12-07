using System;
using System.IO;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace CampusNetwork
{
    internal static class MonitorTests
    {
        private static void Assert(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException(description);
        }

        private static void Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--probe-portal")
            {
                try
                {
                    var context = Drcom.ReadContext(null, CancellationToken.None).GetAwaiter().GetResult();
                    Assert(context.Ip.Length > 0 && context.Mac.Length == 12 && context.JsVersion.Length > 0, "Invalid live portal context");
                    Console.WriteLine("Portal configuration and current device binding verified. No credentials submitted.");
                }
                catch (InvalidDataException ex) { Console.WriteLine(ex.Message); Environment.ExitCode = 1; }
                return;
            }

            try
            {
                TestMonitor();
                TestPortal();
                TestScriptIntegration();
                TestTargetRecovery();
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message); Environment.ExitCode = 1; return; }
            Console.WriteLine("Passed: monitoring, hotspot recovery, script invocation, Unicode credentials over stdin, retry, timeout, cancellation, DPAPI and legacy regression checks. No real login submitted.");
        }

        private static void TestMonitor()
        {
            var credentials = new CampusCredentials("test-user", "test-password");
            var monitor = new NetworkMonitor(new Settings(), credentials);
            string[] activeNetworks = { "other" };
            int loginCount = 0, wifiCount = 0, hotspotChecks = 0;
            bool hotspotOn = true;
            var loginState = LoginState.Rejected;
            var verification = InternetState.Offline;
            var campusSession = CampusSessionState.Unknown;
            bool? realWeb = null;
            Func<InternetState, MonitorResult> check = state => monitor.Check(realWeb.HasValue
                ? InternetProbe.Classify(realWeb.Value, new InternetObservation(state), campusSession)
                : new InternetObservation(state), CancellationToken.None,
                () => activeNetworks,
                name => { Assert(name == "ahu.portal", "Wrong Wi-Fi profile"); wifiCount++; return null; },
                (page, token) => { loginCount++; return Task.FromResult(new LoginResult(loginState, "test")); },
                token => Task.FromResult(new InternetObservation(verification)),
                (ensure, token) => {
                    Assert(ensure, "Online tick must enforce the hotspot");
                    hotspotChecks++;
                    if (hotspotOn) return "on";
                    hotspotOn = true;
                    return "started";
                }).GetAwaiter().GetResult();

            check(InternetState.Offline);
            Assert(wifiCount == 0, "A single failed check must not trigger recovery");
            check(InternetState.Offline);
            check(InternetState.Offline);
            Assert(wifiCount == 1 && hotspotChecks == 0, "Offline Wi-Fi cooldown or hotspot gate failed");
            check(InternetState.Portal);
            Assert(loginCount == 0, "An unrelated network must not authenticate");

            activeNetworks = new[] { "AHU.DOT1X" };
            check(InternetState.Portal);
            check(InternetState.Portal);
            Assert(loginCount == 1, "Rejected credentials must not be retried");
            Assert(check(InternetState.Online).Hotspot == "on", "Existing hotspot was not preserved");
            hotspotOn = false;
            Assert(check(InternetState.Online).Hotspot == "started" && hotspotOn && hotspotChecks == 2,
                "A later online poll did not restore the hotspot");

            monitor = new NetworkMonitor(new Settings(), credentials);
            loginState = LoginState.Accepted;
            check(InternetState.Portal);
            check(InternetState.Portal);
            Assert(loginCount == 2 && hotspotChecks == 2, "A gateway success alone must not enable hotspot");

            monitor = new NetworkMonitor(new Settings(), credentials);
            verification = InternetState.Online;
            check(InternetState.Portal);
            Assert(check(InternetState.Portal).Network == "互联网已连接" && hotspotChecks == 3,
                "Internet confirmation should enable hotspot on the same poll");

            monitor = new NetworkMonitor(new Settings(), credentials);
            campusSession = CampusSessionState.SignedOut;
            verification = InternetState.Portal;
            realWeb = false;
            int before = loginCount;
            Assert(check(InternetState.Online).Network == "校园网未认证，网页访问受限",
                "The public probe must not mask an explicit signed-out campus session");
            check(InternetState.Online);
            Assert(loginCount == before + 1 && hotspotChecks == 3,
                "A signed-out campus session must trigger authentication even when the public probe passes");
            realWeb = true;
            Assert(check(InternetState.Online).Network == "互联网已连接" && loginCount == before + 1 && hotspotChecks == 4,
                "Reachable HTTPS websites must not be marked offline just because the kernel status disagrees");
            var proxy = InternetProbe.Classify(true, new InternetObservation(InternetState.Online), campusSession, true);
            Assert(proxy.State == InternetState.Online && proxy.ProxyUnreachable, "Proxy failure must be isolated from campus authentication");
            var redirect = new Uri("http://172.16.253.3/");
            Assert(InternetProbe.Classify(true, new InternetObservation(InternetState.Portal, redirect), CampusSessionState.Unknown).State
                == InternetState.Portal, "A verified captive redirect must be used");

            monitor = new NetworkMonitor(new Settings(), credentials);
            realWeb = false;
            loginState = LoginState.AlreadyOnline;
            check(InternetState.Online);
            Assert(check(InternetState.Online).Action.Contains("网页探测仍未通过"), "Online IP reply requires a real web check");
            check(InternetState.Online);
            Assert(loginCount == before + 2, "Conflicting gateway status caused an immediate repeat submission");
        }

        private static void TestPortal()
        {
            var context = new PortalContext { Ip = "192.0.2.2", Mac = "001122334455", JsVersion = "3.3.2" };
            var credentials = new CampusCredentials("synthetic", "a&b#c+");
            var request = Drcom.BuildRequest(context, credentials);
            var query = HttpUtility.ParseQueryString(request.Query);
            Assert(request.GetLeftPart(UriPartial.Path) == Drcom.Endpoint && query["a"] == "login", "Wrong portal endpoint");
            Assert(query["user_account"] == "synthetic" && query["user_password"] == credentials.Password, "Credential encoding failed");
            var suffixed = Drcom.BuildRequest(context, new CampusCredentials("synthetic@CMCC", credentials.Password));
            Assert(HttpUtility.ParseQueryString(suffixed.Query)["user_account"] == "synthetic@CMCC", "Explicit carrier suffix was changed");
            Assert(suffixed.Host != "172.16.254.201", "Portal credentials must not be sent to the app server");
            Assert(Drcom.PortalMac("") == "000000000000" && Drcom.PortalMac("00-11-22-33-44-55") == "001122334455",
                "Missing MAC should retain the portal's placeholder and supplied MAC should be normalized");
            const string signedOut = "dr1001({\"result\":0,\"v46ip\":\"192.0.2.2\"});";
            Assert(Drcom.InterpretSession(signedOut, false, ip => ip == context.Ip ? NetworkInterfaceType.Ethernet : (NetworkInterfaceType?)null)
                == CampusSessionState.SignedOut, "Wired campus portal status was ignored");
            Assert(Drcom.InterpretSession(signedOut, false, ip => null) == CampusSessionState.Unknown,
                "Status from a separate device should not affect this computer");
            Assert(Drcom.InterpretSession(signedOut, false, ip => NetworkInterfaceType.Wireless80211) == CampusSessionState.Unknown,
                "Dr.COM status must not override Windows-native wireless authentication");
            Assert(Drcom.InterpretSession(signedOut, true, ip => NetworkInterfaceType.Wireless80211) == CampusSessionState.SignedOut,
                "ahu.portal should use the portal session status");
            Assert(Drcom.InterpretSession("{\"result\":\"1\",\"v46ip\":\"192.0.2.2\"}", false, ip => NetworkInterfaceType.Ethernet)
                == CampusSessionState.SignedIn, "Signed-in status was not recognized");
            Assert(query["wlan_user_ip"] == context.Ip && query["wlan_user_mac"] == context.Mac, "Current terminal context missing");
            Assert(Drcom.Interpret("dr1003({\"result\":\"1\"})").State == LoginState.Accepted, "JSONP success not recognized");
            Assert(Drcom.Interpret("{\"result\":\"0\",\"ret_code\":2}").State == LoginState.AlreadyOnline, "Already-online not recognized");
            Assert(Drcom.Interpret("{\"result\":\"0\",\"ret_code\":1}").State == LoginState.Rejected, "Bad credentials not recognized");
            Assert(Drcom.Interpret("{\"result\":0,\"ret_code\":1,\"errcode\":\"ret='userid error2';\"}").Detail.Contains("密码错误"),
                "Known gateway subtype was ignored");
            var message = Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes("Authentication Fail ErrCode=86"));
            Assert(Drcom.Interpret("{\"result\":0,\"ret_code\":4,\"msg\":\"" + message + "\"}").Detail.Contains("网卡绑定"),
                "Base64 gateway subtype was ignored");
            Assert(!Drcom.Interpret("{\"result\":0,\"ret_code\":1,\"errcode\":\"opaque-sensitive-detail\"}").Detail.Contains("opaque"),
                "Unrecognized raw gateway details must stay out of the log");
            Assert(Drcom.Interpret("<html>error</html>").State == LoginState.Manual, "Unknown page was accepted");
            Assert(!Drcom.IsPortalPage(new Uri("http://172.16.253.3.example.invalid/")), "Unrelated credential destination not rejected");
            Drcom.VerifyPasswordForm("<input name=DDDDD><input name=upass><input name=captcha style='display:none'>");
            try
            {
                Drcom.VerifyPasswordForm("<input name=DDDDD><input name=upass><input name=captcha>");
                throw new InvalidOperationException("An active challenge must stop automatic login");
            }
            catch (InvalidDataException) { }
            var decrypted = CampusCredentials.Unprotect(credentials.Protect());
            Assert(decrypted.Account == credentials.Account && decrypted.Password == credentials.Password, "DPAPI round-trip failed");
        }

        private static void TestScriptIntegration()
        {
            const string fake = "param($Mode, [pscredential]$CredentialOverride)\n" +
                "if ($Mode -ne 'Run' -or $CredentialOverride.UserName -cne '测试@CMCC' -or " +
                "$CredentialOverride.GetNetworkCredential().Password -cne '密码&+\"$') { exit 9 }; 'verified'; exit 0";
            var credentials = new CampusCredentials("测试@CMCC", "密码&+\"$");
            var response = ScriptLogin.RunScript(fake, credentials, CancellationToken.None, 10).GetAwaiter().GetResult();
            Assert(response.State == LoginState.Accepted && response.Detail.Contains("verified"), "Script stdin credential bridge failed: " + response.State + " " + response.Detail);
            response = ScriptLogin.RunScript("param($Mode,$CredentialOverride) 'Campus login was rejected (code 1).'; exit 1",
                null, CancellationToken.None, 10).GetAwaiter().GetResult();
            Assert(response.State == LoginState.Rejected, "Script rejection must pause authentication");
            response = ScriptLogin.RunScript("param($Mode,$CredentialOverride) 'Portal unavailable'; exit 1",
                null, CancellationToken.None, 10).GetAwaiter().GetResult();
            Assert(response.State == LoginState.Temporary, "Transient script failure must retry");
            response = ScriptLogin.RunScript("param($Mode,$CredentialOverride) Start-Sleep 30", null,
                CancellationToken.None, 1).GetAwaiter().GetResult();
            Assert(response.State == LoginState.Temporary && response.Detail.Contains("超时"), "Script timeout failed");
            using (var cancel = new CancellationTokenSource(500))
            {
                try
                {
                    ScriptLogin.RunScript("param($Mode,$CredentialOverride) Start-Sleep 30", null, cancel.Token, 10).GetAwaiter().GetResult();
                    throw new InvalidOperationException("Script cancellation was ignored");
                }
                catch (OperationCanceledException) { }
            }

            var monitor = new NetworkMonitor(new Settings { KeepHotspot = false }, credentials);
            int logins = 0, wifiCalls = 0;
            Func<MonitorResult> check = () => monitor.Check(new InternetObservation(InternetState.Offline), CancellationToken.None,
                () => new[] { "unrecognized-wired-name" }, name => { wifiCalls++; return "unexpected"; },
                (page, token) => { logins++; return Task.FromResult(new LoginResult(LoginState.Temporary, "retry")); },
                token => Task.FromResult(new InternetObservation(InternetState.Offline)), (ensure, token) => "off", true).GetAwaiter().GetResult();
            check(); Assert(logins == 0, "Single failed probe must not run script");
            check(); check();
            Assert(logins == 1 && wifiCalls == 0, "Wired recovery, script cooldown or delegation failed");
        }

        private static void TestTargetRecovery()
        {
            var wired = ScriptLogin.ParseObservation("{\"state\":\"Portal\",\"session\":\"SignedOut\",\"networkId\":\"7:192.0.2.7\",\"label\":\"Ethernet\",\"detail\":\"\"}");
            var wifi = ScriptLogin.ParseObservation("{\"state\":\"Online\",\"session\":\"Unknown\",\"networkId\":\"8:192.0.2.8\",\"label\":\"Wi-Fi\",\"detail\":\"\"}");
            var malformed = ScriptLogin.ParseObservation("{\"state\":\"Online\",\"session\":\"Unknown\",\"networkId\":\"\",\"label\":\"\",\"detail\":\"\"}");
            Assert(malformed.State == InternetState.Offline, "An online result without a bound target must not bypass authentication");
            var monitor = new NetworkMonitor(new Settings { KeepHotspot = false }, new CampusCredentials("synthetic", "synthetic"));
            int submissions = 0;
            Func<InternetObservation, MonitorResult> check = observation => monitor.Check(observation, CancellationToken.None,
                () => new[] { "Wi-Fi-is-online" }, name => { throw new InvalidOperationException("Legacy Wi-Fi reconnect must not run"); },
                (page, token) => { submissions++; return Task.FromResult(new LoginResult(LoginState.Rejected, "synthetic rejection")); },
                token => Task.FromResult(wired), (ensure, token) => "off", true).GetAwaiter().GetResult();
            check(wired); check(wired); check(wired);
            Assert(submissions == 1, "Working Wi-Fi masked wired authentication, or rejected credentials were repeated");
            Assert(check(wifi).Network == "互联网已连接", "Wi-Fi fallback should be online only after the selected target changes");
            check(wired); check(wired);
            Assert(submissions == 2, "Switching target must clear the previous target's rejection hold");
            var probe = ScriptLogin.Execute("param($Mode,$CredentialOverride) if ($Mode -ne 'Probe' -or $null -ne $CredentialOverride) { exit 9 }; 'probe-only'",
                null, "Probe", CancellationToken.None, 10).GetAwaiter().GetResult();
            Assert(probe.ExitCode == 0 && probe.Output == "probe-only", "Read-only probe mode or credential isolation failed");
        }
    }
}
