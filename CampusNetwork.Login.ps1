param(
    [ValidateSet('Install', 'Run', 'Check', 'Probe')]
    [string]$Mode = 'Install',
    [pscredential]$CredentialOverride
)

$ErrorActionPreference = 'Stop'
$portal = 'http://172.16.253.3'
$portalApi = 'http://172.16.253.3:803/eportal/portal'
$userDirectory = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'CampusNetworkAutoLogin'
$credentialFile = Join-Path $userDirectory 'credential.xml'
$installedScript = Join-Path $userDirectory 'CampusNetwork.ps1'
$logPath = Join-Path $userDirectory 'last-run.txt'
$userAgent = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36'
$campusSsid = 'ahu.portal'

function Get-PortalJson($path, $parameters, [switch]$appendLanguage) {
    $query = ($parameters.GetEnumerator() | ForEach-Object {
        [uri]::EscapeDataString([string]$_.Key) + '=' + [uri]::EscapeDataString([string]$_.Value)
    }) -join '&'
    if ($appendLanguage) { $query += '&lang=zh' }
    $body = [CampusHttp]::Get($path + '?' + $query, $sourceIp, $userAgent)
    if ($body -notmatch '(?s)^\s*(?:drCampus|dr\d+)\s*\(\s*(\{.*\})\s*\)\s*;?\s*$') {
        throw 'Unexpected response from the campus portal.'
    }
    ConvertFrom-Json -InputObject $Matches[1]
}

function Get-PortalStatus {
    Get-PortalJson "$portal/drcom/chkstatus" ([ordered]@{
        callback = 'drCampus'
        jsVersion = '4.5.2'
        v = Get-Random -Minimum 500 -Maximum 10500
        lang = 'zh'
    })
}

function Test-UsableIPv4([string]$ip) {
    $parsedIp = $null
    return [Net.IPAddress]::TryParse($ip, [ref]$parsedIp) -and
        $parsedIp.AddressFamily -eq [Net.Sockets.AddressFamily]::InterNetwork -and
        -not $parsedIp.Equals([Net.IPAddress]::Any)
}

function Select-CampusAdapter($adapters, $wifiProfile) {
    $ethernet = $adapters | Where-Object {
        $_.Status -eq 'Up' -and $_.MediaConnectionState -eq 'Connected' -and
        $_.NdisPhysicalMedium -in @(0, 14) -and $_.NdisMedium -eq 0
    } | Select-Object -First 1
    if ($ethernet) {
        return [pscustomobject]@{ Adapter = $ethernet; Label = 'Ethernet'; Ready = $true }
    }

    $wifi = $adapters | Where-Object { $_.NdisPhysicalMedium -eq 9 -and $_.Status -notin @('Disabled', 'Not Present') }
    $profiles = @(Get-NetConnectionProfile -ErrorAction SilentlyContinue | Where-Object Name -eq $wifiProfile)
    $joined = $wifi | Where-Object { $_.Status -eq 'Up' -and $_.ifIndex -in $profiles.InterfaceIndex } | Select-Object -First 1
    if ($joined) {
        return [pscustomobject]@{ Adapter = $joined; Label = "Wi-Fi ($wifiProfile)"; Ready = $true }
    }
    $candidate = $wifi | Select-Object -First 1
    if ($candidate) {
        return [pscustomobject]@{ Adapter = $candidate; Label = "Wi-Fi ($wifiProfile)"; Ready = $false }
    }
}

function Get-CampusSourceAddress($adapter) {
    $addresses = Get-NetIPAddress -InterfaceIndex $adapter.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue |
        Where-Object { $_.AddressState -eq 'Preferred' -and -not $_.SkipAsSource -and $_.IPAddress -notlike '169.254.*' }
    foreach ($address in $addresses) {
        if (Test-UsableIPv4 $address.IPAddress) { return $address.IPAddress }
    }
}

function Enable-CampusWiFiRadio {
    Add-Type -AssemblyName System.Runtime.WindowsRuntime
    $radioType = [Windows.Devices.Radios.Radio, Windows.System.Devices, ContentType=WindowsRuntime]
    $asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
        $_.Name -eq 'AsTask' -and $_.IsGenericMethodDefinition -and
        $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
    } | Select-Object -First 1
    $radioListType = [System.Collections.Generic.IReadOnlyList[Windows.Devices.Radios.Radio]]
    $listTask = $asTask.MakeGenericMethod($radioListType).Invoke($null, @($radioType::GetRadiosAsync()))
    $radios = $listTask.GetAwaiter().GetResult()
    $offRadios = @($radios | Where-Object { $_.Kind -eq 'WiFi' -and $_.State -eq 'Off' })
    if ($offRadios.Count -eq 0) { return }

    $accessType = [Windows.Devices.Radios.RadioAccessStatus, Windows.System.Devices, ContentType=WindowsRuntime]
    $accessTaskMethod = $asTask.MakeGenericMethod($accessType)
    $access = $accessTaskMethod.Invoke($null, @($radioType::RequestAccessAsync())).GetAwaiter().GetResult()
    if ($access -ne 'Allowed') { throw 'Windows did not allow the Wi-Fi radio to be turned on.' }
    foreach ($radio in $offRadios) {
        $result = $accessTaskMethod.Invoke($null, @($radio.SetStateAsync('On'))).GetAwaiter().GetResult()
        if ($result -ne 'Allowed') { throw 'Windows did not turn on the Wi-Fi radio.' }
    }
}

function Request-CampusWiFi($adapter, [string]$ssid) {
    Enable-CampusWiFiRadio
    $netsh = Join-Path $env:SystemRoot 'System32\netsh.exe'
    $interface = 'interface=' + $adapter.Name
    if ($adapter.Status -eq 'Up') {
        $available = & $netsh wlan show networks $interface
        $ssidLine = '^\s*SSID\s+\d+\s*:\s*' + [regex]::Escape($ssid) + '\s*$'
        if ($LASTEXITCODE -ne 0 -or -not ($available -match $ssidLine)) { return }
    }
    & $netsh wlan connect "name=$ssid" "ssid=$ssid" $interface | Out-Null
}

function Test-CampusInternet([string]$ip) {
    # Verify real HTTPS traffic on the selected adapter. A Microsoft-only probe
    # can be reachable on a restricted campus session and is not proof of login.
    $curl = Join-Path $env:SystemRoot 'System32\curl.exe'
    foreach ($url in 'https://www.baidu.com/', 'https://www.sogou.com/robots.txt', 'https://www.bilibili.com/robots.txt') {
        $code = & $curl --disable --ipv4 --silent --fail --noproxy '*' --max-time 4 --interface $ip --output NUL --write-out '%{http_code}' $url
        if ($LASTEXITCODE -eq 0 -and ($code -join '') -eq '200') { return $true }
    }
    return $false
}

function Get-PortalSetting([string]$scriptText, [string]$name, [string]$valuePattern) {
    $pattern = "(?m)^\s*var\s+" + [regex]::Escape($name) + "\s*=\s*'(" + $valuePattern + ")'\s*;"
    $setting = [regex]::Match($scriptText, $pattern)
    if (-not $setting.Success) {
        throw "The campus portal did not provide a supported $name setting."
    }
    return $setting.Groups[1].Value
}

function Connect-CampusNetwork([pscredential]$credential, $status) {
    $ip = $status.v46ip
    $config = (Get-PortalJson "$portalApi/page/loadConfig" ([ordered]@{
        callback = 'drCampus'
        wlan_vlan_id = '0'
        wlan_user_ip = [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes($ip))
        wlan_user_ipv6 = ''
        program_index = ''
        page_index = ''
        jsVersion = '4.X'
        v = Get-Random -Minimum 500 -Maximum 10500
        lang = 'zh'
    })).data
    $credentialMode = [string]$config.no_filter_accandpwd
    if ($config.login_method -ne 1 -or $config.enable_r3 -ne 0 -or
        $credentialMode -notin @('0', '1') -or $config.captcha_enable -ne 0 -or
        $config.password_cut -ne 0 -or $config.account_prefix -ne 0 -or
        $config.program_index -ne 'Ybx2i91796459807' -or
        $config.page_index -ne 'G2rfQ31796459860') {
        throw 'The campus login page has changed. Open the portal to sign in.'
    }

    # The portal publishes its request encoding and key source in a41.js.
    $portalScript = [CampusHttp]::Get("$portal/a41.js", $sourceIp, $userAgent)
    [void](Get-PortalSetting $portalScript 'page_data_encrypt' '1')
    [void](Get-PortalSetting $portalScript 'apg_switch' '0')
    $keyType = Get-PortalSetting $portalScript 'encryption_type' '[01]'
    $keySource = if ($keyType -eq '1') {
        Get-PortalSetting $portalScript 'secret_key' '[\x21-\x26\x28-\x5B\x5D-\x7E]{1,256}'
    } else {
        $ip
    }
    $key = 0
    foreach ($character in $keySource.ToCharArray()) { $key = $key -bxor [int]$character }
    $mac = [string]$status.ss4
    if ($mac -notmatch '^[a-fA-F0-9]{12}$') { $mac = '000000000000' }
    $parameters = [ordered]@{
        callback = 'dr' + (Get-Random -Minimum 1000 -Maximum 10000)
        login_method = 1
        is_base64encode = $credentialMode
        user_account = $credential.UserName
        user_password = $credential.GetNetworkCredential().Password
        wlan_user_ip = $ip
        wlan_user_ipv6 = ''
        wlan_user_mac = $mac
        wlan_vlan_id = 0
        wlan_ac_ip = ''
        wlan_ac_name = ''
        authex_enable = ''
        jsVersion = '4.5.2'
        uuid = ''
        terminal_type = 1
        lang = 'zh-cn'
        user_agent = $userAgent
        enable_r3 = 0
        mac_type = 0
        rcn = ''
        operate = 'portal_login'
        business_type = 1
        program_index = $config.program_index
        page_index = $config.page_index
    }
    if ($credentialMode -eq '1') {
        foreach ($field in 'user_account', 'user_password') {
            $fieldBytes = [Text.Encoding]::UTF8.GetBytes($parameters[$field])
            $parameters[$field] = [Convert]::ToBase64String($fieldBytes)
            [Array]::Clear($fieldBytes, 0, $fieldBytes.Length)
        }
    }
    $request = [ordered]@{}
    foreach ($name in $parameters.Keys) {
        $bytes = [Text.Encoding]::UTF8.GetBytes([string]$parameters[$name])
        $request[$name] = -join ($bytes | ForEach-Object { ($_ -bxor $key).ToString('x2') })
        [Array]::Clear($bytes, 0, $bytes.Length)
    }
    $parameters.Clear()
    $request['encrypt'] = 1
    $request['v'] = Get-Random -Minimum 500 -Maximum 10500
    try {
        # The portal appends its plain UI language after the encoded login fields.
        $response = Get-PortalJson "$portalApi/login" $request -AppendLanguage
    } catch {
        throw 'The campus login request could not be confirmed. Check the portal in a browser.'
    } finally {
        $request.Clear()
    }
    if ($response.result -in @(1, 'ok')) {
        return 'The campus portal accepted the login.'
    }
    if ($response.ret_code -eq 2 -and $response.msg -match '\u5DF2\u5728\u7EBF') {
        if (Test-CampusInternet $ip) {
            return 'Internet access verified through the campus network.'
        }
        throw 'The campus portal reports that the device is already online, but the internet check failed.'
    }
    $code = [string]$response.ret_code
    if ($code -notmatch '^\d{1,5}$') { $code = 'unknown' }
    throw "Campus login was rejected (code $code). Check your account and password in the portal."
}

function Get-CampusObservation {
    $observation = [ordered]@{ state = 'Offline'; session = 'Unknown'; networkId = ''; label = ''; detail = '' }
    try {
        $network = Select-CampusAdapter (Get-NetAdapter -Physical) $campusSsid
        if (-not $network) { throw 'No Ethernet link or enabled Wi-Fi adapter detected.' }
        $observation.label = $network.Label
        $observation.networkId = [string]$network.Adapter.ifIndex
        if (-not $network.Ready) { throw "Waiting to join $campusSsid." }
        $sourceIp = Get-CampusSourceAddress $network.Adapter
        if (-not $sourceIp) { throw "Waiting for an IPv4 address on $($network.Label)." }
        $observation.networkId += ':' + $sourceIp
        if (Test-CampusInternet $sourceIp) {
            $observation.state = 'Online'
        } else {
            try {
                $status = Get-PortalStatus
                if ($status.v46ip -eq $sourceIp) {
                    if ([string]$status.result -eq '0') {
                        $observation.session = 'SignedOut'
                        $observation.state = 'Portal'
                    } elseif ([string]$status.result -eq '1') {
                        $observation.session = 'SignedIn'
                        $observation.detail = 'Portal reports online, but source-bound internet checks failed.'
                    }
                }
            } catch { $observation.detail = 'Source-bound internet checks failed; portal status unavailable.' }
        }
    } catch { $observation.detail = $_.Exception.GetBaseException().Message }
    return [pscustomobject]$observation
}

if ($Mode -eq 'Install') {
    try {
        $account = Read-Host 'Enter your own campus network account (include the operator suffix if required)'
        if ([string]::IsNullOrWhiteSpace($account)) { throw 'The campus account cannot be empty.' }
        $password = Read-Host 'Campus password' -AsSecureString
        if ($password.Length -eq 0) { throw 'The campus password cannot be empty.' }
        $credential = [pscredential]::new($account.Trim(), $password)

        New-Item -ItemType Directory -Path $userDirectory -Force | Out-Null
        Copy-Item -LiteralPath $PSCommandPath -Destination $installedScript -Force
        $newCredentialFile = "$credentialFile.new"
        try {
            $credential | Export-Clixml -LiteralPath $newCredentialFile
            Move-Item -LiteralPath $newCredentialFile -Destination $credentialFile -Force
        } finally {
            if (Test-Path -LiteralPath $newCredentialFile) {
                Remove-Item -LiteralPath $newCredentialFile -Force
            }
            $password.Dispose()
        }

        $startup = [Environment]::GetFolderPath('Startup')
        $shortcutPath = Join-Path $startup 'Campus Network Auto Login.lnk'
        $shell = New-Object -ComObject WScript.Shell
        $shortcut = $shell.CreateShortcut($shortcutPath)
        $shortcut.TargetPath = Join-Path $PSHOME 'powershell.exe'
        $shortcut.Arguments = '-NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy RemoteSigned -File "' + $installedScript + '" -Mode Run'
        $shortcut.WorkingDirectory = $userDirectory
        $shortcut.WindowStyle = 7
        $shortcut.Description = 'Sign in to the campus network after Windows sign-in.'
        $shortcut.Save()

        Write-Host 'Startup shortcut installed. Checking Ethernet and campus Wi-Fi (up to 10 minutes)...'
        & $shortcut.TargetPath -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File $installedScript -Mode Run
        exit $LASTEXITCODE
    } catch {
        Write-Host ('Setup failed. ' + $_.Exception.Message)
        exit 1
    }
}

Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Net;

public static class CampusHttp
{
    public static string Get(string url, string source, string userAgent)
    {
        var address = IPAddress.Parse(source);
        var request = (HttpWebRequest)WebRequest.Create(url);
        request.Proxy = null;
        request.AllowAutoRedirect = false;
        request.KeepAlive = false;
        request.Timeout = 4000;
        request.ReadWriteTimeout = 4000;
        request.UserAgent = userAgent;
        request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
        request.ServicePoint.BindIPEndPointDelegate = (point, remote, retry) =>
        {
            if (retry != 0) throw new IOException("Unable to bind the campus request to the selected network.");
            return new IPEndPoint(address, 0);
        };
        using (var response = (HttpWebResponse)request.GetResponse())
        {
            if (response.StatusCode != HttpStatusCode.OK)
                throw new IOException("Unexpected HTTP status from the campus portal.");
            using (var reader = new StreamReader(response.GetResponseStream()))
                return reader.ReadToEnd();
        }
    }
}
'@
if ($Mode -eq 'Probe') {
    Get-CampusObservation | ConvertTo-Json -Compress
    exit 0
}
$exitCode = 0
try {
    if ($Mode -eq 'Run') {
        "$(Get-Date -Format s) Checking Ethernet and campus Wi-Fi (up to 10 minutes)." |
            Set-Content -Encoding UTF8 -LiteralPath $logPath
    }
    $status = $null
    $wait = [Diagnostics.Stopwatch]::StartNew()
    $nextWifiRequest = [timespan]::Zero
    $portalError = 'The portal did not return a usable session.'
    do {
        try {
            $network = Select-CampusAdapter (Get-NetAdapter -Physical) $campusSsid
            if (-not $network) { throw 'No Ethernet link or enabled Wi-Fi adapter detected.' }
            if (-not $network.Ready) {
                if ($Mode -eq 'Run' -and $wait.Elapsed -ge $nextWifiRequest) {
                    $nextWifiRequest = $wait.Elapsed.Add([timespan]::FromSeconds(30))
                    Request-CampusWiFi $network.Adapter $campusSsid
                }
                throw "Waiting to join $campusSsid."
            }
            $sourceIp = Get-CampusSourceAddress $network.Adapter
            if (-not $sourceIp) { throw "Waiting for an IPv4 address on $($network.Label)." }
            $status = Get-PortalStatus
            if (([string]$status.result -in @('0', '1')) -and $status.v46ip -eq $sourceIp) { break }
            $portalError = "The campus portal did not confirm the address on $($network.Label)."
            $status = $null
        } catch {
            $portalError = $_.Exception.GetBaseException().Message
            $status = $null
        }
        if ($Mode -eq 'Check' -or $wait.Elapsed.TotalMinutes -ge 10) { break }
        Start-Sleep -Seconds 5
    } while ($wait.Elapsed.TotalMinutes -lt 10)
    if ($null -eq $status) {
        throw "Campus portal unavailable. $portalError"
    }
    if (Test-CampusInternet $status.v46ip) {
        $message = 'Internet access verified through the campus network.'
    } elseif ($status.result -eq 1) {
        throw 'The campus portal reports that the device is already online, but the internet check failed.'
    } elseif ($Mode -eq 'Check') {
        $message = 'The campus portal is reachable and is waiting for authentication.'
    } else {
        $credential = if ($CredentialOverride) { $CredentialOverride } else { Import-Clixml -LiteralPath $credentialFile }
        $message = Connect-CampusNetwork $credential $status
        if ($message -eq 'The campus portal accepted the login.') {
            for ($attempt = 1; $attempt -le 3; $attempt++) {
                if (Test-CampusInternet $status.v46ip) {
                    $message += ' Internet access verified.'
                    break
                }
                if ($attempt -eq 3) {
                    $exitCode = 1
                    $message += ' Internet access could not be verified.'
                } else {
                    Start-Sleep -Seconds 3
                }
            }
        }
    }
    $message = "$($network.Label) - $message"
} catch {
    $exitCode = 1
    $message = $_.Exception.Message
}
if ($Mode -eq 'Run') {
    "$(Get-Date -Format s) $message" | Set-Content -Encoding UTF8 -LiteralPath $logPath
}
Write-Output $message
exit $exitCode
