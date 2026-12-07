$ErrorActionPreference = 'Stop'
function Assert($condition, [string]$message) { if (-not $condition) { throw $message } }
$scriptPath = Join-Path $PSScriptRoot 'CampusNetwork.Login.ps1'
$tokens = $null
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($scriptPath, [ref]$tokens, [ref]$errors)
Assert (-not $errors) 'Embedded script has syntax errors.'
# Load only function declarations: never execute the login/install entry points.
foreach ($node in $ast.EndBlock.Statements) {
    if ($node -is [Management.Automation.Language.FunctionDefinitionAst]) {
        . ([scriptblock]::Create($node.Extent.Text))
    }
}
Add-Type -AssemblyName System.Web
Add-Type -TypeDefinition @'
public static class CampusHttp {
    public static string Config, Script, LoginUrl;
    public static string Get(string url, string source, string agent) {
        if (url.Contains("/a41.js")) return Script;
        if (url.Contains("/page/loadConfig")) return Config;
        LoginUrl = url;
        return "dr1234({\"result\":1})";
    }
}
'@
$portal = 'http://192.0.2.1'
$portalApi = "$portal`:803/eportal/portal"
$sourceIp = '192.0.2.7'
$userAgent = 'synthetic-test-agent'
$status = [pscustomobject]@{ v46ip = $sourceIp; ss4 = '001122334455' }
$credential = [pscredential]::new('synthetic@CMCC', (ConvertTo-SecureString 'synthetic&+password' -AsPlainText -Force))
function Decode-Field([string]$value, [int]$key) {
    $bytes = [byte[]]::new($value.Length / 2)
    for ($i = 0; $i -lt $bytes.Length; $i++) { $bytes[$i] = [Convert]::ToByte($value.Substring($i * 2, 2), 16) -bxor $key }
    [Text.Encoding]::UTF8.GetString($bytes)
}
foreach ($credentialMode in '0', '1') {
    foreach ($keyType in '0', '1') {
        [CampusHttp]::Config = 'dr1234(' + (@{ data = @{
            login_method = 1; enable_r3 = 0; no_filter_accandpwd = $credentialMode; captcha_enable = 0
            password_cut = 0; account_prefix = 0; program_index = 'Ybx2i91796459807'; page_index = 'G2rfQ31796459860'
        }} | ConvertTo-Json -Depth 5 -Compress) + ')'
        [CampusHttp]::Script = "var page_data_encrypt = '1';`nvar apg_switch = '0';`nvar encryption_type = '$keyType';`nvar secret_key = 'synthetic-key';"
        $reply = Connect-CampusNetwork $credential $status
        Assert ($reply -eq 'The campus portal accepted the login.') 'Synthetic login did not complete.'
        $query = [Web.HttpUtility]::ParseQueryString(([uri][CampusHttp]::LoginUrl).Query)
        $keySource = if ($keyType -eq '1') { 'synthetic-key' } else { $sourceIp }
        $key = 0; foreach ($char in $keySource.ToCharArray()) { $key = $key -bxor [int]$char }
        foreach ($field in 'user_account', 'user_password') {
            $expected = if ($field -eq 'user_account') { $credential.UserName } else { $credential.GetNetworkCredential().Password }
            if ($credentialMode -eq '1') { $expected = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($expected)) }
            Assert ((Decode-Field $query[$field] $key) -ceq $expected) 'Dynamic XOR key or base64 credential encoding is incorrect.'
        }
        Assert ((Decode-Field $query['is_base64encode'] $key) -eq $credentialMode) 'Wrong credential mode.'
        Assert ((Decode-Field $query.GetValues('lang')[0] $key) -eq 'zh-cn') 'Wrong encoded language.'
        Assert ($query.GetValues('lang')[1] -eq 'zh') 'Missing plain UI language suffix.'
    }
}
try { Get-PortalSetting '' 'secret_key' '.+'; throw 'Missing key was accepted.' }
catch { Assert ($_.Exception.Message -like '*did not provide*') 'Unexpected portal setting failure.' }

# Regression: a working Wi-Fi must never mask an unauthenticated wired target.
$wired = [pscustomobject]@{ Status = 'Up'; MediaConnectionState = 'Connected'; NdisPhysicalMedium = 14; NdisMedium = 0; ifIndex = 7 }
$wifi = [pscustomobject]@{ Status = 'Up'; MediaConnectionState = 'Connected'; NdisPhysicalMedium = 9; NdisMedium = 16; ifIndex = 8 }
$script:adapters = @($wifi, $wired)
$script:wiredOnline = $false
$script:probedIp = ''
$campusSsid = 'ahu.portal'
function Get-NetAdapter { param([switch]$Physical) $script:adapters }
function Get-NetConnectionProfile { [pscustomobject]@{ Name = 'ahu.portal'; InterfaceIndex = 8 } }
function Get-CampusSourceAddress($adapter) { if ($adapter.ifIndex -eq 7) { '192.0.2.7' } else { '192.0.2.8' } }
function Test-CampusInternet([string]$ip) { $script:probedIp = $ip; return ($ip -eq '192.0.2.8' -or $script:wiredOnline) }
function Get-PortalStatus { [pscustomobject]@{ result = 0; v46ip = '192.0.2.7' } }
$result = Get-CampusObservation
Assert ($result.state -eq 'Portal' -and $result.session -eq 'SignedOut') 'Working Wi-Fi hid the wired authentication requirement.'
Assert ($script:probedIp -eq '192.0.2.7' -and $result.networkId -eq '7:192.0.2.7') 'Probe used the wrong network source.'
$script:wiredOnline = $true
Assert ((Get-CampusObservation).state -eq 'Online') 'Working wired connection was not recognized.'
$script:adapters = @($wifi)
$result = Get-CampusObservation
Assert ($result.state -eq 'Online' -and $result.networkId -eq '8:192.0.2.8') 'Wi-Fi fallback failed after removing the wired link.'
function Get-CampusSourceAddress($adapter) { return $null }
Assert ((Get-CampusObservation).state -eq 'Offline') 'A target without an IPv4 address was marked online.'
'Passed: wired-first target selection, Wi-Fi isolation, source IP, target switch, dynamic portal keys and both credential modes. No network requests or login submissions.'
