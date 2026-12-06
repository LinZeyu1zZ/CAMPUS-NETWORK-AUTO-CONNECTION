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

        internal static async Task<LoginResult> Run(CampusCredentials credentials, CancellationToken token)
        {
            string script;
            using (var stream = typeof(ScriptLogin).Assembly.GetManifestResourceStream("CampusNetwork.Login"))
            using (var reader = new StreamReader(stream)) script = reader.ReadToEnd();
            return await RunScript(script, credentials, token, 650).ConfigureAwait(false);
        }

        // Credentials travel through stdin, never command-line arguments or temporary files.
        internal static async Task<LoginResult> RunScript(string script, CampusCredentials credentials,
            CancellationToken token, int timeoutSeconds)
        {
            string command = "$ErrorActionPreference='Stop'; [Console]::InputEncoding=[Text.Encoding]::UTF8; " +
                "[Console]::OutputEncoding=[Text.Encoding]::UTF8; " +
                "$data=ConvertFrom-Json ([Console]::In.ReadToEnd()); $credential=$null; " +
                "if ($data.Credentials.Count -eq 2) { $credential=[pscredential]::new([string]$data.Credentials[0]," +
                "(ConvertTo-SecureString ([string]$data.Credentials[1]) -AsPlainText -Force)) }; " +
                "$login=[scriptblock]::Create($data.Script); $data=$null; " +
                "New-Item -ItemType Directory -Force -Path (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'CampusNetworkAutoLogin') | Out-Null; " +
                "& $login -Mode Run -CredentialOverride $credential";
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
                    string payload = new JavaScriptSerializer().Serialize(new { Script = script,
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
                            return new LoginResult(LoginState.Temporary, "联网脚本等待超时，下轮重试。");
                        await Task.Delay(200, token).ConfigureAwait(false);
                    }
                    string detail = (await output.ConfigureAwait(false)).Trim();
                    await error.ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    // Only expose the script's final status, with credential redaction.
                    if (credentials != null && credentials.Valid)
                    {
                        detail = detail.Replace(credentials.Password, "***").Replace(credentials.Account, "***");
                    }
                    if (detail.Length > 800) detail = detail.Substring(detail.Length - 800);
                    if (process.ExitCode == 0) return new LoginResult(LoginState.Accepted, "自动联网：" + detail);
                    if (detail.Contains("login was rejected") || detail.Contains("login page has changed"))
                        return new LoginResult(LoginState.Rejected, "自动联网：" + detail);
                    return new LoginResult(LoginState.Temporary, "自动联网：" +
                        (detail.Length == 0 ? "运行失败，检查 last-run.txt。" : detail));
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
