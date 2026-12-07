using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CampusNetwork
{
    internal static class ScriptLogin
    {
        internal static bool HasSavedCredentials
        {
            get { return File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"CampusNetworkAutoLogin\credential.xml")); }
        }

        private static string LoadScript()
        {
            using (var stream = typeof(ScriptLogin).Assembly.GetManifestResourceStream("CampusNetwork.Login"))
            using (var reader = new StreamReader(stream)) return reader.ReadToEnd();
        }

        internal static Task<LoginResult> Run(CampusCredentials credentials, CancellationToken token)
        {
            return RunScript(LoadScript(), credentials, token, 650);
        }

        internal static async Task<InternetObservation> Observe(CancellationToken token)
        {
            var result = await Execute(LoadScript(), null, "Probe", token, 40).ConfigureAwait(false);
            if (result.ExitCode != 0 || result.TimedOut)
                return new InternetObservation(InternetState.Offline, detail: "目标网卡探测失败，下轮重试。");
            return ParseObservation(result.Output);
        }

        internal static InternetObservation ParseObservation(string json)
        {
            try
            {
                var data = new JavaScriptSerializer().Deserialize<System.Collections.Generic.Dictionary<string, string>>(json);
                if (data == null) throw new InvalidDataException("Empty probe response");
                InternetState state;
                CampusSessionState session;
                if (!Enum.TryParse(data["state"], out state) || !Enum.TryParse(data["session"], out session))
                    throw new InvalidDataException("Unknown probe state");
                if (state == InternetState.Online && String.IsNullOrWhiteSpace(data["networkId"]))
                    throw new InvalidDataException("Online probe requires a selected source");
                return new InternetObservation(state, campusSession: session, networkId: data["networkId"],
                    targetLabel: data["label"], detail: data["detail"]);
            }
            catch (Exception ex)
            {
                if (!(ex is ArgumentException || ex is InvalidDataException || ex is System.Collections.Generic.KeyNotFoundException)) throw;
                return new InternetObservation(InternetState.Offline, detail: "目标网卡探测响应无效，下轮重试。");
            }
        }

        internal static async Task<LoginResult> RunScript(string script, CampusCredentials credentials,
            CancellationToken token, int timeoutSeconds)
        {
            var result = await Execute(script, credentials, "Run", token, timeoutSeconds).ConfigureAwait(false);
            if (result.TimedOut) return new LoginResult(LoginState.Temporary, "联网脚本等待超时，下轮重试。");
            string detail = result.Output;
            if (credentials != null && credentials.Valid)
                detail = detail.Replace(credentials.Password, "***").Replace(credentials.Account, "***");
            if (detail.Length > 800) detail = detail.Substring(detail.Length - 800);
            if (result.ExitCode == 0) return new LoginResult(LoginState.Accepted, "自动联网：" + detail);
            if (detail.Contains("login was rejected") || detail.Contains("login page has changed"))
                return new LoginResult(LoginState.Rejected, "自动联网：" + detail);
            return new LoginResult(LoginState.Temporary, "自动联网：" +
                (detail.Length == 0 ? "运行失败，检查 last-run.txt。" : detail));
        }

        internal sealed class ExecutionResult
        {
            internal int ExitCode;
            internal string Output;
            internal bool TimedOut;
        }

        // Credentials travel through stdin, never command-line arguments or temporary files.
        internal static async Task<ExecutionResult> Execute(string script, CampusCredentials credentials,
            string mode, CancellationToken token, int timeoutSeconds)
        {
            if (mode != "Run" && mode != "Probe") throw new ArgumentException("Unsupported script mode");
            string command = "$ErrorActionPreference='Stop'; [Console]::InputEncoding=[Text.Encoding]::UTF8; " +
                "[Console]::OutputEncoding=[Text.Encoding]::UTF8; " +
                "$data=ConvertFrom-Json ([Console]::In.ReadToEnd()); $credential=$null; " +
                "if ($data.Credentials.Count -eq 2) { $credential=[pscredential]::new([string]$data.Credentials[0]," +
                "(ConvertTo-SecureString ([string]$data.Credentials[1]) -AsPlainText -Force)) }; " +
                "$login=[scriptblock]::Create($data.Script); $mode=$data.Mode; $data=$null; " +
                "New-Item -ItemType Directory -Force -Path (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'CampusNetworkAutoLogin') | Out-Null; " +
                "& $login -Mode $mode -CredentialOverride $credential";
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -EncodedCommand " +
                Convert.ToBase64String(Encoding.Unicode.GetBytes(command))) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            // Windows PowerShell must not inherit PowerShell 7's incompatible module paths.
            start.EnvironmentVariables.Remove("PSModulePath");
            token.ThrowIfCancellationRequested();
            using (var process = Process.Start(start))
            {
                var registration = token.Register(delegate {
                    try { if (!process.HasExited) process.Kill(); }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                });
                try
                {
                    var output = process.StandardOutput.ReadToEndAsync();
                    var error = process.StandardError.ReadToEndAsync();
                    string payload = new JavaScriptSerializer().Serialize(new { Script = script, Mode = mode,
                        Credentials = credentials != null && credentials.Valid
                        ? new[] { credentials.Account, credentials.Password } : new string[0] });
                    byte[] bytes = Encoding.UTF8.GetBytes(payload);
                    try { process.StandardInput.BaseStream.Write(bytes, 0, bytes.Length); }
                    finally { Array.Clear(bytes, 0, bytes.Length); process.StandardInput.Close(); }
                    var watch = Stopwatch.StartNew();
                    while (!process.HasExited)
                    {
                        token.ThrowIfCancellationRequested();
                        if (watch.Elapsed.TotalSeconds >= timeoutSeconds)
                            return new ExecutionResult { ExitCode = 1, Output = "", TimedOut = true };
                        await Task.Delay(200, token).ConfigureAwait(false);
                    }
                    string detail = (await output.ConfigureAwait(false)).Trim();
                    await error.ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    return new ExecutionResult { ExitCode = process.ExitCode, Output = detail };
                }
                finally
                {
                    registration.Dispose();
                    try { if (!process.HasExited) { process.Kill(); process.WaitForExit(5000); } }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                }
            }
        }
    }
}
