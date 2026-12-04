$script:ProductServiceName = 'TabletDisplayHostService'
$script:PrimaryBases = @(48989,50989,52989)
$script:SecondaryOffset = 100

function Get-StreamPorts([int]$Base, [string]$Protocol) {
    $offsets = if ($Protocol -eq 'TCP') { -5,0,1,21 } else { 9,10,11,13,21 }
    @($offsets | ForEach-Object { $Base + $_ })
}

function Get-ProductPortNumbers([int]$Primary) {
    # Companion (Primary + 7) is shared by TDC1-TDC9 control and TDM1 TLS microphone return (no extra port).
    [pscustomobject]@{ Primary=$Primary; Secondary=($Primary + $script:SecondaryOffset)
        Companion=($Primary + 7); Camera=($Primary + 8); Panel=($Primary + 9) }
}

function Select-ProductPorts($Listeners, [string]$HostExe, [string]$PanelExe, $InstalledProfile) {
    $primary = @($script:PrimaryBases)
    if ($InstalledProfile.primaryPort -in $primary) { $primary = @([int]$InstalledProfile.primaryPort) + $primary }
    foreach ($candidate in $primary) {
        $plan = Get-ProductPortNumbers $candidate
        $tcp = (Get-StreamPorts $plan.Primary TCP) + (Get-StreamPorts $plan.Secondary TCP)
        $udp = (Get-StreamPorts $plan.Primary UDP) + (Get-StreamPorts $plan.Secondary UDP)
        $conflict = $Listeners | Where-Object {
            if ($_.Protocol -eq 'TCP' -and $_.Port -in $plan.Companion,$plan.Camera,$plan.Panel) {
                (!$PanelExe -or $_.Path -ne $PanelExe) -and
                    !($_.Port -eq $plan.Panel -and $_.ProcessId -eq 4 -and [int]$InstalledProfile.primaryPort -eq $plan.Primary)
            } elseif (($_.Protocol -eq 'TCP' -and $_.Port -in $tcp) -or ($_.Protocol -eq 'UDP' -and $_.Port -in $udp)) {
                !$HostExe -or $_.Path -ne $HostExe
            }
        } | Select-Object -First 1
        if (!$conflict) { return $plan }
    }
    return $null
}
