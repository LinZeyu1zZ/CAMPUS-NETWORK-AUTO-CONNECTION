param(
    [ValidateSet('Status', 'Ensure')]
    [string]$Mode = 'Status',

    [string]$ProfileName
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

function Write-HotspotResult {
    param(
        [string]$Status,
        [string]$Detail
    )

    [Console]::WriteLine((@{
        status = $Status
        detail = $Detail
    } | ConvertTo-Json -Compress))
}

$stage = 'winrt_init'
try {
    $networkInformation = [Windows.Networking.Connectivity.NetworkInformation,Windows.Networking.Connectivity,ContentType=WindowsRuntime]
    $managerType = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager,Windows.Networking.NetworkOperators,ContentType=WindowsRuntime]

    $stage = 'profile_lookup'
    $profile = $networkInformation::GetInternetConnectionProfile()
    if ($ProfileName -and -not [StringComparer]::OrdinalIgnoreCase.Equals($profile.ProfileName, $ProfileName)) {
        $matchingProfiles = @($networkInformation::GetConnectionProfiles() | Where-Object {
            [StringComparer]::OrdinalIgnoreCase.Equals($_.ProfileName, $ProfileName) -and
                $_.GetNetworkConnectivityLevel() -ne 'None'
        })
        if ($matchingProfiles.Count -gt 1) {
            Write-HotspotResult 'unavailable' 'profile_ambiguous'
            return
        }
        $profile = $matchingProfiles | Select-Object -First 1
    }

    if ($null -eq $profile) {
        Write-HotspotResult 'unavailable' 'no_connection_profile'
        return
    }

    $stage = 'capability_check'
    $capability = $managerType::GetTetheringCapabilityFromConnectionProfile($profile)
    if ($capability -ne 'Enabled') {
        Write-HotspotResult 'unavailable' "capability_$capability"
        return
    }

    $stage = 'state_check'
    $manager = $managerType::CreateFromConnectionProfile($profile)
    $state = $manager.TetheringOperationalState
    if ($state -eq 'On') {
        Write-HotspotResult 'on' 'already_on'
        return
    }
    if ($state -ne 'Off') {
        Write-HotspotResult 'unavailable' "state_$state"
        return
    }
    if ($Mode -eq 'Status') {
        Write-HotspotResult 'off' 'off'
        return
    }

    $stage = 'async_init'
    Add-Type -AssemblyName System.Runtime.WindowsRuntime
    $resultType = [Windows.Networking.NetworkOperators.NetworkOperatorTetheringOperationResult,Windows.Networking.NetworkOperators,ContentType=WindowsRuntime]
    $asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
        $_.Name -eq 'AsTask' -and $_.IsGenericMethodDefinition -and
            $_.GetGenericArguments().Count -eq 1 -and $_.GetParameters().Count -eq 1 -and
            $_.GetParameters()[0].ParameterType.Name.StartsWith('IAsyncOperation')
    } | Select-Object -First 1
    if ($null -eq $asTask) {
        Write-HotspotResult 'error' 'async_helper_unavailable'
        return
    }

    $stage = 'start'
    $operation = $manager.StartTetheringAsync()
    $task = $asTask.MakeGenericMethod($resultType).Invoke($null, (, $operation))
    if (-not $task.Wait(15000)) {
        Write-HotspotResult 'error' 'start_timeout'
        return
    }

    $operationStatus = $task.Result.Status
    $state = $manager.TetheringOperationalState
    if ($state -eq 'On') {
        if ($operationStatus -eq 'Success') {
            Write-HotspotResult 'started' 'started'
        }
        else {
            Write-HotspotResult 'on' 'already_on'
        }
    }
    elseif ($operationStatus -eq 'Success' -or $operationStatus -eq 'OperationInProgress') {
        Write-HotspotResult 'unavailable' "state_$state"
    }
    else {
        Write-HotspotResult 'error' "start_$operationStatus"
    }
}
catch {
    $failureCode = $_.Exception.GetBaseException().HResult.ToString('X8')
    Write-HotspotResult 'error' "$($stage)_0x$failureCode"
}
