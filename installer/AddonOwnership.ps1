# Keep the inventory independent of the receipt. Stand-ins never touch the machine hive.
function Get-AddonEntries([string]$Directory) {
    if (![TabletDisplayCleanupPath]::Check($Directory,$true,$false)) { return }
    foreach ($item in Get-ChildItem -LiteralPath $Directory -Force) {
        if ($item.PSIsContainer) { Get-AddonEntries $item.FullName }
        else { $null = [TabletDisplayCleanupPath]::Check($item.FullName,$false,$false) }
        $item
    }
}

function Get-AddonSnapshot($Target,$Name) {
    if (!('TabletDisplayCleanupPath' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'CleanupPath.cs') }
    $receipt = Join-Path $Target "$Name-addon.json"
    $paths = @(Get-AddonEntries (Join-Path $Target $Name))
    if ([TabletDisplayCleanupPath]::Check($receipt,$false,$false)) { $paths += Get-Item -LiteralPath $receipt -Force }
    foreach ($entry in $paths) {
        [pscustomobject]@{ path=$entry.FullName; directory=$entry.PSIsContainer
            hash=$(if (!$entry.PSIsContainer) { (Get-FileHash -LiteralPath $entry.FullName).Hash }) }
    }
}

function Sync-AddonInventory($Target,$Name,[string]$Value) {
    if ($isolatedBase) {
        $state = Read-StandinState
        if (!$state) { $state = [pscustomobject]@{} }
        if ($Value) {
            $state | Add-Member $Name $Value -Force
            Write-StandinState $state
        } else { $state.$Name }
        return
    }
    if ($Target -ne (Join-Path $env:ProgramFiles 'TabletDisplay')) {
        # Direct module unit tests use only a process-local record.
        if (!$script:addonTestRecords) { $script:addonTestRecords = @{} }
        if ($Value) { $script:addonTestRecords["$Target\$Name"] = $Value }
        else { $script:addonTestRecords["$Target\$Name"] }
        return
    }
    $key = 'HKLM:\Software\TabletDisplayAddonInventory'
    if (!(Test-Path $key)) {
        if (!$Value) { return }
        $null = New-Item $key
    }
    Assert-CleanupWriterAcl $key
    if ($Value -eq 'removed') { Remove-ItemProperty $key $Name }
    elseif ($Value) { Set-ItemProperty $key $Name $Value }
    else { (Get-ItemProperty $key).$Name }
}

function Save-AddonInventory($Target,$Name) {
    $items = @(Get-AddonSnapshot $Target $Name)
    Sync-AddonInventory $Target $Name (ConvertTo-Json -InputObject $items -Compress)
}

function Confirm-AddonInventory($Target,$Name) {
    $items = @(Get-AddonSnapshot $Target $Name)
    if (!$items.Count -and !(Test-Path -LiteralPath (Join-Path $Target $Name))) { return }
    $expected = Sync-AddonInventory $Target $Name
    if (!$expected -or $expected -cne (ConvertTo-Json -InputObject $items -Compress)) {
        throw "TD_RETAINED:$Name 插件记录缺失、存在额外文件或内容已变化，保留整个插件。"
    }
    $items
}

function Remove-AddonInventory($Target,$Name,$Items) {
    foreach ($entry in $Items) {
        $ok = if ($entry.directory) { [TabletDisplayCleanupPath]::Check($entry.path,$true,$true) }
              else { [TabletDisplayCleanupPath]::Check($entry.path,$false,$true,$entry.hash) }
        if (!$ok) {
            throw "TD_RETAINED:$Name 文件已变化，停止删除。"
        }
    }
    $null = [TabletDisplayCleanupPath]::Check((Join-Path $Target $Name),$true,$true)
    Sync-AddonInventory $Target $Name removed
}

function Assert-CleanupWriterAcl([string]$Path) {
    if ($isolatedBase) { return }
    $isRegistry = $Path.StartsWith('HKLM:', [StringComparison]::OrdinalIgnoreCase) -or
                  $Path.StartsWith('HKCU:', [StringComparison]::OrdinalIgnoreCase) -or
                  $Path.StartsWith('Registry::', [StringComparison]::OrdinalIgnoreCase)
    if ($isRegistry) {
        $key = Get-Item -LiteralPath $Path -ErrorAction Stop
        try {
            $acl = $key.GetAccessControl([Security.AccessControl.AccessControlSections]::Owner -bor [Security.AccessControl.AccessControlSections]::Access)
        } finally {
            $key.Close()
        }
    } else {
        $acl = Get-Acl -LiteralPath $Path
    }
    $trusted = @('S-1-5-18','S-1-5-32-544','S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
    if ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $trusted) {
        throw 'TD_CLEANUP_ACL（无法验证安装目录或注册表的管理员归属）。'
    }
    $mask = if ($isRegistry) { 0xD0026 } else { 0xD0156 }
    foreach ($entry in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
        $rights = if ($entry -is [Security.AccessControl.RegistryAccessRule]) { $entry.RegistryRights } else { $entry.FileSystemRights }
        if ($entry.AccessControlType -eq 'Allow' -and !($entry.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) -and
            ([int]$rights -band $mask) -and $entry.IdentityReference.Value -notin $trusted) {
            throw 'TD_CLEANUP_ACL（安装归属记录或目录允许非管理员写入，已停止清理）。'
        }
    }
}
