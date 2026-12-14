#Requires -Version 5.1
param([switch]$Stop, [switch]$IfIdle, [string]$FirstTargetBase64, [string]$AudioEndpoint, [switch]$ReusePrimaryIdentity,
      [switch]$PreparePrimaryIdentity, [switch]$DiscardPrimaryIdentity, [string]$IdentityToken,
      [int]$IdentityOwnerPid, [long]$IdentityOwnerStarted, [string]$IdentityCancelEvent,
      [switch]$RecoverPrimaryIdentity, [switch]$StopCaptureOnExit, [switch]$StopCapture, [switch]$ValidateSecondaryTransition, [switch]$KeepDisplay,
      [string]$BorrowedPrimaryTargetBase64, [switch]$ValidateBorrowedPrimaryTarget, [switch]$RetainDisplay)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'TextFiles.ps1')
$identityOwner = $null
$identityCancellation = $null
function Test-SecondStreamProfile($Saved, [bool]$Owned, [string]$Display, [string]$Endpoint, [bool]$PrimaryIdentity) {
    return ($Owned -and $Saved.display -eq $Display -and
        [string]$Saved.audioEndpoint -eq $Endpoint -and [bool]$Saved.primaryIdentity -eq $PrimaryIdentity)
}
function Test-BorrowedPrimaryTarget($Requested, $Primary, $Resolved, $ResolvedTarget, [string[]]$ExtendedDisplays) {
    return ($Requested -and $Primary -and $Requested -eq $Primary -and
        $Resolved -and $ResolvedTarget -eq $Requested -and $ExtendedDisplays -contains $Resolved)
}
function Test-BorrowedCaptureRecord($Saved, $Target, $Token) {
    return ($Saved -and $Saved.borrowedPrimaryTarget -eq $true -and $Saved.primaryIdentity -eq $true -and
        $Saved.audioEndpoint -and $Target -and $Saved.target -eq $Target -and
        $Token -cmatch '^[0-9a-f]{32}$' -and $Saved.identityToken -ceq $Token)
}
$borrowedTarget = if ($BorrowedPrimaryTargetBase64) {
    [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($BorrowedPrimaryTargetBase64))
}
if ($ValidateBorrowedPrimaryTarget -and !$borrowedTarget) {
    throw 'Borrowed target is required（须指定借用的主路显示目标）'
}
if ($BorrowedPrimaryTargetBase64 -and (!$borrowedTarget -or
    $PreparePrimaryIdentity -or $DiscardPrimaryIdentity -or $RecoverPrimaryIdentity -or
    $StopCaptureOnExit -or $ValidateSecondaryTransition -or
    ($ValidateBorrowedPrimaryTarget -and ($Stop -or $StopCapture)) -or
    $(if ($Stop -or $StopCapture) { !$IdentityToken -or !$IfIdle } else { !$ReusePrimaryIdentity }))) {
    throw 'Invalid borrowed target operation（显示目标借用参数无效）'
}
if (($ReusePrimaryIdentity -or $PreparePrimaryIdentity) -and !$AudioEndpoint) {
    throw 'Primary identity requires the capture host（主串流身份仅供专用音频通道复用）'
}
if (($IdentityToken -or $ReusePrimaryIdentity -or $PreparePrimaryIdentity -or $DiscardPrimaryIdentity) -and
    $IdentityToken -cnotmatch '^[0-9a-f]{32}$') {
    throw 'Invalid credential staging token（无效的串流身份准备编号）'
}
$root = $PSScriptRoot
$profilePath = Join-Path $root 'managed.json'
$managed = Test-Path -LiteralPath $profilePath
if (!$managed) { $profilePath = Join-Path $root 'existing-sunshine.json' }
$profile = if (Test-Path -LiteralPath $profilePath -PathType Leaf) { Get-TabletText $profilePath | ConvertFrom-Json }
$normalSunshine = if ($profile.sunshineConfig -and !$profile.serviceName) {
    $candidate = Join-Path (Split-Path (Split-Path $profile.sunshineConfig)) 'sunshine.exe'
    if (Test-Path -LiteralPath $candidate) { $candidate } else { Join-Path $root 'live-audio-host\sunshine.exe' }
} else { Join-Path $root 'live-audio-host\sunshine.exe' }
$sunshine = $normalSunshine
$liveHost = Join-Path $root 'live-audio-host\sunshine.exe'
$legacyCaptureHost = Join-Path $root 'audio-capture-host\sunshine.exe'
$captureHost = if (Test-Path -LiteralPath $liveHost -PathType Leaf) { $liveHost } else { $legacyCaptureHost }
$liveHostHash = '3C36DF6214CB5A7C055A2BCC7AC954762DF4849DB8041357A026BF22B5BBA814'
$legacyHostHash = 'A5A2B4458A3073D8CBE25962B29E85DCEE538B53A67CE887EC3B48B59797F9EF'
if ($AudioEndpoint) {
    $actualCaptureHash = if (Test-Path -LiteralPath $captureHost -PathType Leaf) {
        (Get-FileHash -LiteralPath $captureHost -Algorithm SHA256).Hash
    } else { '' }
    $expectedCaptureHash = if ($captureHost -eq $liveHost) { $liveHostHash } else { $legacyHostHash }
    if ($Stop -or $AudioEndpoint -notmatch '^\{0\.0\.0\.00000000\}\.\{[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}\}$' -or
        $actualCaptureHash -ne $expectedCaptureHash) {
        throw 'Capture-only host unavailable（仅捕获串流组件或端点参数不可用）'
    }
    $sunshine = $captureHost
}
$basePort = if ([int]$profile.secondaryPort -in 49089,51089,53089) { [int]$profile.secondaryPort } else { 49989 }
$tcpStreamPorts = @(($basePort - 5), $basePort, ($basePort + 21))
$sharedData = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'TabletDisplay\second-display'
$captureData = Join-Path $sharedData 'audio-capture'
$data = if ($AudioEndpoint) { $captureData } else { $sharedData }
$identity = if ($IdentityToken) { Join-Path $captureData "primary-identity-$IdentityToken" } else { $sharedData }
$certificate = Join-Path $identity 'certificate.pem'
$certificateKey = Join-Path $identity 'certificate-key.pem'
$stateFile = Join-Path $identity 'state.json'
$configFile = Join-Path $data 'sunshine.conf'
$secretFile = Join-Path $identity 'pairing-secret'
$streamLog = Join-Path $data 'sunshine.log'
$apps = Join-Path $data 'apps.json'
$process = $null
$activated = $null
$runtime = Join-Path $sharedData 'runtime.json'
$captureCache = Join-Path $sharedData 'capture-target.json'
$mutex = [Threading.Mutex]::new($false, 'Local\TabletDisplaySecondDisplay')
$locked = $false

function Read-Server([int]$Port = $basePort) {
    $request = [Net.HttpWebRequest]::Create("http://127.0.0.1:$Port/serverinfo")
    $request.Proxy = $null
    $request.Timeout = 600
    $request.ReadWriteTimeout = 600
    try {
        $reply = $request.GetResponse()
        try {
            $reader = [IO.StreamReader]::new($reply.GetResponseStream())
            try { return [xml]$reader.ReadToEnd() }
            finally { $reader.Dispose() }
        } finally { $reply.Dispose() }
    } catch [Net.WebException] {
        if ($_.Exception.Response) { $_.Exception.Response.Dispose() }
    }
}

function Read-CaptureId($log, $display) {
    if (!(Test-Path -LiteralPath $log)) { return }
    $contents = Get-TabletText $log
    if (!$contents) { return }
    $escapedDisplay = [regex]::Escape((ConvertTo-Json -InputObject $display -Compress))
    $pattern = '"device_id"\s*:\s*"(?<id>\{[0-9a-fA-F-]{36}\})"\s*,\s*"display_name"\s*:\s*' + $escapedDisplay
    $matches = [regex]::Matches($contents, $pattern)
    if ($matches.Count) { return ([guid]$matches[$matches.Count - 1].Groups['id'].Value).ToString('B') }
}

function Assert-PlainIdentityPath {
    param([string]$Path)
    if ([IO.File]::GetAttributes($Path) -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Unexpected credential path（串流身份路径含重解析点）'
    }
}

function Open-RestrictedIdentityPath {
    param([string]$Path, [switch]$Directory)
    # Hold each directory and file without write or delete sharing. Open the
    # reparse point itself so a replaced pathname cannot redirect the read.
    $native = [object].Assembly.GetType('Microsoft.Win32.Win32Native')
    $open = $native.GetMethod('SafeCreateFile', [Reflection.BindingFlags]'Static,NonPublic')
    $flags = if ($Directory) { [int]0x02200000 } else { [int]0x00200000 }
    $handle = $open.Invoke($null, [object[]]@($Path, [int]-2147483648,
        [IO.FileShare]::Read, $null, [IO.FileMode]::Open, $flags, [IntPtr]::Zero))
    if ($handle.IsInvalid) {
        $handle.Dispose()
        throw 'Protected identity path could not be opened（无法安全打开主串流身份路径）'
    }
    try { Assert-PlainIdentityPath $Path }
    catch { $handle.Dispose(); throw }
    return $handle
}

function Read-IdentityFile {
    param([string]$Path, [int]$Limit, [switch]$Restricted)
    $handle = $null
    $file = $null
    try {
        $file = if ($Restricted) {
            $handle = Open-RestrictedIdentityPath $Path
            [IO.FileStream]::new($handle, 'Read')
        } else { [IO.File]::Open($Path, 'Open', 'Read', 'Read') }
        if ($file.Length -le 0 -or $file.Length -gt $Limit) {
            throw 'Invalid identity file size（串流身份文件大小无效）'
        }
        $reader = [IO.BinaryReader]::new($file)
        return ,$reader.ReadBytes([int]$file.Length)
    } finally {
        if ($file) { $file.Dispose() }
        if ($handle) { $handle.Dispose() }
    }
}

function Read-PrimaryAssets {
    param([string]$PrimaryConfig, [switch]$Restricted, [scriptblock]$AssertActive)
    $primaryDir = Split-Path -LiteralPath $PrimaryConfig
    $locks = @()
    try {
        if ($Restricted) {
            $parents = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
            for ($entry = [IO.DirectoryInfo]::new($primaryDir); $entry; $entry = $entry.Parent) {
                $parents.Push($entry)
            }
            foreach ($directory in $parents) { $locks += Open-RestrictedIdentityPath $directory.FullName -Directory }
            $locks += Open-RestrictedIdentityPath (Join-Path $primaryDir 'credentials') -Directory
        }
        Read-PrimaryAssetsFromConfig $PrimaryConfig -Restricted:$Restricted -AssertActive $AssertActive
    } finally {
        foreach ($lock in $locks) { $lock.Dispose() }
    }
}

function Read-PrimaryAssetsFromConfig {
    param([string]$PrimaryConfig, [switch]$Restricted, [scriptblock]$AssertActive)
    $primaryDir = Split-Path -LiteralPath $PrimaryConfig
    $options = @{}
    if ($AssertActive) { & $AssertActive }
    $configuration = Read-IdentityFile $PrimaryConfig 1MB -Restricted:$Restricted
    foreach ($line in [Text.Encoding]::UTF8.GetString($configuration).TrimStart([char]0xfeff).Split([char]10)) {
        if ($line -match '^\s*(cert|pkey|file_state|port)\s*=\s*(.+?)\s*$') {
            $options[$Matches[1]] = $Matches[2].Trim('"')
        }
    }
    $port = 47989
    if ($options.port) {
        if ($options.port -notmatch '^([0-9]{1,5})\s*(?:#.*)?$') {
            throw 'Invalid primary streaming port（主串流端口配置无效）'
        }
        $port = [int]$Matches[1]
    }
    if ($port -lt 1 -or $port -gt 65535) { throw 'Invalid primary streaming port（主串流端口配置无效）' }
    $defaults = @{ cert = 'credentials\cacert.pem'; pkey = 'credentials\cakey.pem'; file_state = 'sunshine_state.json' }
    $data = @()
    foreach ($name in 'cert','pkey','file_state') {
        $sourcePath = if ($options[$name]) { $options[$name] } else { $defaults[$name] }
        if (![IO.Path]::IsPathRooted($sourcePath)) { $sourcePath = Join-Path $primaryDir $sourcePath }
        $sourcePath = [IO.Path]::GetFullPath($sourcePath)
        if ($Restricted) {
            if ($sourcePath -ne (Join-Path $primaryDir $defaults[$name])) {
                throw 'Protected custom credential path（无法自动读取受保护的自定义串流身份）'
            }
        }
        $limit = if ($name -eq 'file_state') { 8MB } else { 64KB }
        if ($AssertActive) { & $AssertActive }
        $data += ,(Read-IdentityFile $sourcePath $limit -Restricted:$Restricted)
    }
    return @{ Port = $port; Files = $data }
}

function Get-InstalledIdentityConfig {
    param([bool]$Managed)
    if (!$Managed) { throw '只能提权读取产品受管串流身份。' }
    $programFiles = [Environment]::GetFolderPath('ProgramFiles')
    $product = Join-Path $programFiles 'TabletDisplay'
    $metadata = Join-Path $product 'managed.json'
    Assert-PlainIdentityPath $metadata
    $managedProfile = [IO.File]::ReadAllText($metadata,[Text.Encoding]::UTF8) | ConvertFrom-Json
    $expected = if ($managedProfile.serviceName -eq 'TabletDisplayHostService') {
        Join-Path $product 'live-audio-host\config\sunshine.conf'
    } else { Join-Path $programFiles 'TabletDisplaySunshine\config\sunshine.conf' }
    if ($managedProfile.sunshineConfig -ne $expected) { throw '无法核验受管串流配置位置。' }
    return $expected
}

function Initialize-IdentityPipeClient {
    if ('TabletDisplay.IdentityPipeClient' -as [type]) { return }
    Add-Type -TypeDefinition @"
using System;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TabletDisplay {
    public static class IdentityPipeClient {
        [DllImport("kernel32.dll")]
        private static extern SafeWaitHandle OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll")]
        private static extern bool GetProcessTimes(SafeWaitHandle process, out long creation,
            out long exit, out long kernel, out long user);

        [DllImport("kernel32.dll")]
        private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);

        [DllImport("kernel32.dll")]
        private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

        [DllImport("kernel32.dll")]
        private static extern bool PeekNamedPipe(SafePipeHandle pipe, IntPtr buffer, uint size,
            IntPtr read, IntPtr available, IntPtr remaining);

        public static SafeWaitHandle OpenRequester(int pid, long started) {
            const uint synchronizeAndQuery = 0x00101000;
            var process = OpenProcess(synchronizeAndQuery, false, pid);
            long creation, exit, kernel, user;
            if (!process.IsInvalid &&
                GetProcessTimes(process, out creation, out exit, out kernel, out user) &&
                creation == started && WaitForSingleObject(process, 0) == 258) return process;
            process.Dispose();
            return null;
        }

        public static bool IsActiveServer(NamedPipeClientStream pipe, SafeWaitHandle requester, int expectedPid) {
            uint pid;
            return GetNamedPipeServerProcessId(pipe.SafePipeHandle, out pid) &&
                pid == (uint)expectedPid && WaitForSingleObject(requester, 0) == 258 &&
                PeekNamedPipe(pipe.SafePipeHandle, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        }
    }
}
"@
}

function Send-PrimaryAssets {
    param([string]$PipeName, [string]$ExpectedSid, [bool]$Managed, [int]$RequesterPid, [long]$RequesterStarted)
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    if ($sid -ne $ExpectedSid -or
        $PipeName -cnotmatch '^TabletDisplay-AudioIdentity-[0-9a-f]{32}$') { exit 4 }
    Initialize-IdentityPipeClient
    $requester = [TabletDisplay.IdentityPipeClient]::OpenRequester($RequesterPid, $RequesterStarted)
    if (!$requester) { exit 6 }
    $connection = $null
    try {
        $connection = [IO.Pipes.NamedPipeClientStream]::new('.', $PipeName, 'InOut', 'Asynchronous', 'Identification')
        $connection.Connect(4000)
        if (![TabletDisplay.IdentityPipeClient]::IsActiveServer($connection, $requester, $RequesterPid)) { exit 6 }
        $approval = [byte[]]::new(1)
        $pending = $connection.BeginRead($approval, 0, 1, $null, $null)
        try {
            if (!$pending.AsyncWaitHandle.WaitOne(12000) -or $connection.EndRead($pending) -ne 1 -or $approval[0] -ne 1) { exit 6 }
        } finally {
            if ($pending.IsCompleted) { $pending.AsyncWaitHandle.Dispose() }
        }
        $assertActive = {
            if (![TabletDisplay.IdentityPipeClient]::IsActiveServer($connection, $requester, $RequesterPid)) {
                throw 'Credential request ended（主串流身份请求已结束）'
            }
        }
        & $assertActive
        $output = [IO.BinaryWriter]::new($connection)
        try { $assets = Read-PrimaryAssets (Get-InstalledIdentityConfig $Managed) -Restricted -AssertActive $assertActive }
        catch {
            & $assertActive
            $output.Write([int]0)
            exit 5
        }
        & $assertActive
        $output.Write([int]$assets.Port)
        foreach ($bytes in $assets.Files) {
            $output.Write([int]$bytes.Length)
            $output.Write([byte[]]$bytes)
        }
    } finally {
        if ($connection) { $connection.Dispose() }
        $requester.Dispose()
    }
}

function Initialize-IdentityPipe {
    if ('TabletDisplay.IdentityPipe' -as [type]) { return }
    Add-Type -TypeDefinition @"
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TabletDisplay {
    public static class IdentityPipe {
        [StructLayout(LayoutKind.Sequential)]
        private struct SecurityAttributes {
            public int Length;
            public IntPtr Descriptor;
            public int InheritHandle;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafePipeHandle CreateNamedPipe(string name, uint access, uint mode,
            uint instances, uint output, uint input, uint timeout, ref SecurityAttributes security);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DisconnectNamedPipe(SafePipeHandle pipe);

        public static void ResetDisconnectedPeer(NamedPipeServerStream pipe) {
            if (DisconnectNamedPipe(pipe.SafePipeHandle)) return;
            int error = Marshal.GetLastWin32Error();
            const int pipeNotConnected = 233;
            if (error != pipeNotConnected) throw new Win32Exception(error);
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        public static string TryGetProcessImage(int pid) {
            const uint queryLimitedInformation = 0x1000;
            var handle = OpenProcess(queryLimitedInformation, false, pid);
            if (handle == IntPtr.Zero) return null;
            try {
                var image = new StringBuilder(32768);
                int length = image.Capacity;
                return QueryFullProcessImageName(handle, 0, image, ref length) ? image.ToString() : null;
            }
            finally { CloseHandle(handle); }
        }

        public static NamedPipeServerStream Listen(string name, PipeSecurity acl) {
            var descriptor = GCHandle.Alloc(acl.GetSecurityDescriptorBinaryForm(), GCHandleType.Pinned);
            try {
                var security = new SecurityAttributes {
                    Length = Marshal.SizeOf(typeof(SecurityAttributes)),
                    Descriptor = descriptor.AddrOfPinnedObject()
                };
                const uint duplex = 3, overlapped = 0x40000000, firstInstance = 0x00080000;
                const uint rejectRemote = 8;
                var handle = CreateNamedPipe(@"\\.\pipe\" + name, duplex | overlapped | firstInstance,
                    rejectRemote, 1, 4096, 4096, 0, ref security);
                if (handle.IsInvalid) {
                    int error = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    throw new Win32Exception(error);
                }
                try { return new NamedPipeServerStream(PipeDirection.InOut, true, false, handle); }
                catch { handle.Dispose(); throw; }
            }
            finally { descriptor.Free(); }
        }

        public static bool IsExpectedPeer(NamedPipeServerStream pipe, Process expected) {
            uint pid;
            return GetNamedPipeClientProcessId(pipe.SafePipeHandle, out pid) &&
                pid == (uint)expected.Id && !expected.HasExited;
        }

        public static Task<Process> RequestConsent(ProcessStartInfo start) {
            return Task.Factory.StartNew(() => Process.Start(start), TaskCreationOptions.LongRunning);
        }

        public static void ReleaseLateProcess(Task<Process> launch) {
            launch.ContinueWith(task => {
                if (task.Status == TaskStatus.RanToCompletion && task.Result != null) task.Result.Dispose();
                else if (task.IsFaulted) GC.KeepAlive(task.Exception);
            }, TaskScheduler.Default);
        }
    }
}
"@
}

function Assert-IdentityRequestActive {
    if (($identityCancellation -and $identityCancellation.WaitOne(0)) -or
        ($identityOwner -and $identityOwner.HasExited)) {
        throw 'Credential request cancelled（主串流身份请求已取消）'
    }
}

function Wait-IdentityOperation($Pending, [Diagnostics.Stopwatch]$Clock, [int]$Limit, [string]$Timeout, $Peer) {
    do {
        Assert-IdentityRequestActive
        $remaining = $Limit - $Clock.ElapsedMilliseconds
        if ($remaining -le 0) { throw $Timeout }
        if ($Pending.IsCompleted) { return }
        if ($Peer -and $Peer.HasExited) {
            throw 'Credential reader exited before connecting（身份读取进程未能连接）'
        }
        $null = $Pending.AsyncWaitHandle.WaitOne([int][Math]::Min(50, $remaining))
    } while ($true)
}

function Receive-IdentityBytes($Pipe, [int]$Length, [Diagnostics.Stopwatch]$Clock, [int]$Limit) {
    $bytes = [byte[]]::new($Length)
    for ($offset = 0; $offset -lt $Length; $offset += $count) {
        $pending = $Pipe.BeginRead($bytes, $offset, $Length - $offset, $null, $null)
        try {
            Wait-IdentityOperation $pending $Clock $Limit 'Credential read timed out（读取串流身份超时）'
            $count = $Pipe.EndRead($pending)
        } finally {
            if ($pending.IsCompleted) { $pending.AsyncWaitHandle.Dispose() }
        }
        if (!$count) { throw 'Incomplete identity transfer（串流身份传输中断）' }
    }
    return ,$bytes
}

function Receive-PrimaryAssets($Pipe, [Diagnostics.Process]$Client, [int]$ConnectLimit = 10000, [int]$ReadLimit = 8000) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $timeout = 'Credential connection timed out（身份读取进程连接超时）'
    do {
        Assert-IdentityRequestActive
        if ($clock.ElapsedMilliseconds -ge $ConnectLimit) { throw $timeout }
        $pending = $null
        try {
            $pending = $Pipe.BeginWaitForConnection($null, $null)
            Wait-IdentityOperation $pending $clock $ConnectLimit $timeout $Client
            $Pipe.EndWaitForConnection($pending)
        } catch [IO.IOException] {
            # A peer that closed early can leave the native instance connected
            # while the managed stream is still waiting. Reset the same handle.
            $code = $_.Exception.HResult -band 0xffff
            if ($code -notin 109,232,233) { throw }
            [TabletDisplay.IdentityPipe]::ResetDisconnectedPeer($Pipe)
            continue
        } finally {
            if ($pending -and $pending.IsCompleted) { $pending.AsyncWaitHandle.Dispose() }
        }
        if ([TabletDisplay.IdentityPipe]::IsExpectedPeer($Pipe, $Client)) { break }
        $Pipe.Disconnect()
    } while ($true)
    Assert-IdentityRequestActive
    if ($clock.ElapsedMilliseconds -ge $ConnectLimit) { throw $timeout }
    $clock.Restart()
    $approval = [byte[]](1)
    $pending = $Pipe.BeginWrite($approval, 0, 1, $null, $null)
    try {
        Wait-IdentityOperation $pending $clock $ReadLimit 'Credential read timed out（读取串流身份超时）'
        $Pipe.EndWrite($pending)
    } finally {
        if ($pending.IsCompleted) { $pending.AsyncWaitHandle.Dispose() }
    }
    $port = [BitConverter]::ToInt32((Receive-IdentityBytes $Pipe 4 $clock $ReadLimit), 0)
    if ($port -lt 1 -or $port -gt 65535) {
        throw 'Protected identity unreadable（无法读取受保护的主串流证书、私钥或配对状态）'
    }
    $data = @()
    foreach ($limit in 64KB,64KB,8MB) {
        $length = [BitConverter]::ToInt32((Receive-IdentityBytes $Pipe 4 $clock $ReadLimit), 0)
        if ($length -le 0 -or $length -gt $limit) { throw 'Invalid identity transfer（串流身份传输无效）' }
        $data += ,(Receive-IdentityBytes $Pipe $length $clock $ReadLimit)
    }
    return @{ Port = $port; Files = $data }
}

function Read-PrimaryAssetsElevated([string]$PrimaryConfig) {
    if ([IO.Path]::GetFullPath($PrimaryConfig) -ne (Get-InstalledIdentityConfig $managed)) {
        throw 'Protected custom configuration（无法自动读取受保护的自定义串流配置）'
    }
    Assert-IdentityRequestActive
    Initialize-IdentityPipe
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $name = 'TabletDisplay-AudioIdentity-' + [guid]::NewGuid().ToString('N')
    $acl = [IO.Pipes.PipeSecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $acl.AddAccessRule([IO.Pipes.PipeAccessRule]::new($sid, 'FullControl', 'Allow'))
    $pipe = [TabletDisplay.IdentityPipe]::Listen($name, $acl)
    $client = $null
    $launch = $null
    try {
        $powershell = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
        # Snapshot only the read-only helper's code before UAC. The elevated process
        # never interprets a script from disk or takes a user-specified file path.
        $command = @('$ErrorActionPreference = "Stop"')
        foreach ($function in 'Assert-PlainIdentityPath','Open-RestrictedIdentityPath','Read-IdentityFile',
            'Read-PrimaryAssets','Read-PrimaryAssetsFromConfig','Get-InstalledIdentityConfig',
            'Initialize-IdentityPipeClient','Send-PrimaryAssets') {
            $definition = (Get-Command -Name $function -CommandType Function).Definition
            $command += "function $function { $definition }"
        }
        $mode = if ($managed) { '$true' } else { '$false' }
        $requester = [Diagnostics.Process]::GetCurrentProcess()
        try { $started = $requester.StartTime.ToFileTimeUtc() }
        finally { $requester.Dispose() }
        $command += "Send-PrimaryAssets '$name' '$($sid.Value)' $mode $PID $started"
        $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes(($command -join [Environment]::NewLine)))
        $arguments = "-NoProfile -NonInteractive -EncodedCommand $encoded"
        $start = [Diagnostics.ProcessStartInfo]::new($powershell, $arguments)
        $start.UseShellExecute = $true
        $start.Verb = 'runas'
        $start.WindowStyle = 'Hidden'
        $start.WorkingDirectory = [Environment]::SystemDirectory
        $launch = Start-IdentityConsent $start
        Wait-IdentityOperation ([IAsyncResult]$launch) ([Diagnostics.Stopwatch]::StartNew()) 90000 `
            'Credential consent timed out（等待 Windows 身份读取授权超时）'
        try {
            $client = $launch.GetAwaiter().GetResult()
            if (!$client) { throw 'Missing credential reader process' }
            # Keep the original OS process handle until the pipe is closed.
            $null = $client.Handle
        } catch {
            throw 'Credential authorization unavailable（未能获得同一 Windows 账户的身份读取授权）'
        }
        Receive-PrimaryAssets $pipe $client
    } finally {
        $pipe.Dispose()
        if ($client) { $client.Dispose() }
        elseif ($launch) { [TabletDisplay.IdentityPipe]::ReleaseLateProcess($launch) }
    }
}

function Start-IdentityConsent($Start) {
    return [TabletDisplay.IdentityPipe]::RequestConsent($Start)
}

function Read-PreparedIdentityId([string]$Directory) {
    $primaryState = (Get-TabletText (Join-Path $Directory 'state.json')) | ConvertFrom-Json
    $expectedId = [guid]::Empty
    if (![guid]::TryParse([string]$primaryState.root.uniqueid, [ref]$expectedId) -or $expectedId -eq [guid]::Empty) {
        throw 'Primary identity unavailable（无法读取已配对的主串流身份）'
    }
    return $expectedId
}

function Remove-PreparedIdentity([string]$Directory) {
    if (!(Test-Path -LiteralPath $Directory -PathType Container)) { return }
    if ([IO.File]::GetAttributes($Directory) -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Invalid identity staging path（串流身份暂存路径异常）'
    }
    foreach ($name in 'certificate.pem','certificate-key.pem','state.json','state.json.tmp','owner.txt') {
        [IO.File]::Delete((Join-Path $Directory $name))
    }
    [IO.Directory]::Delete($Directory)
}

function Get-IdentityOwner([int]$OwnerId, [long]$Started) {
    $candidate = Get-Process -Id $OwnerId -ErrorAction SilentlyContinue
    if (!$candidate) { return }
    try {
        $null = $candidate.Handle
        if (!$candidate.HasExited -and $candidate.StartTime.ToUniversalTime().Ticks -eq $Started) {
            $ownerProcess = $candidate
            $candidate = $null
            return $ownerProcess
        }
    } catch [InvalidOperationException] {
        if (!$candidate.HasExited) { throw }
    } finally {
        if ($candidate) { $candidate.Dispose() }
    }
}

function Test-OwnedStreamer($Saved, $Running, [long]$Started, [string]$Image,
                            [string]$ExpectedHost, [string]$ExpectedConfig) {
    if (!$Saved -or !$Running -or !$Image -or $Image -ne $ExpectedHost) { return $false }
    if ($Saved.started) {
        if (!$Started -or $Started -ne [long]$Saved.started) { return $false }
    } elseif ($Saved.audioEndpoint) { return $false }
    $arguments = [string]$Running.CommandLine
    if (!$arguments) {
        # The dedicated image and recorded start time identify this process.
        # Ordinary Sunshine can also serve the first display.
        return [bool]$Saved.audioEndpoint
    }
    $config = [regex]::Escape($ExpectedConfig)
    $configArgument = if ($ExpectedConfig -match '\s') { '"' + $config + '"' }
        else { '(?:"' + $config + '"|' + $config + ')' }
    return [regex]::IsMatch($arguments.TrimEnd(), '(?i)\s' + $configArgument + '$')
}

function Test-CaptureMayUseIdentity {
    # The second-display mutex prevents concurrent launches. Check the host itself
    # as well as runtime.json: a crash can occur before the runtime record is written.
    $captureConfig = Join-Path $captureData 'sunshine.conf'
    $hosts = Get-CimInstance Win32_Process -Filter "Name='sunshine.exe'" -OperationTimeoutSec 4
    foreach ($hostProcess in $hosts) {
        if ($hostProcess.CommandLine -and $hostProcess.CommandLine.IndexOf($captureConfig,
            [StringComparison]::OrdinalIgnoreCase) -ge 0) { return $true }
        $image = $hostProcess.ExecutablePath
        if (!$image) {
            Initialize-IdentityPipe
            $image = [TabletDisplay.IdentityPipe]::TryGetProcessImage($hostProcess.ProcessId)
        }
        if (!$image -or $image -eq $captureHost) { return $true }
    }
    return $false
}

function Remove-OrphanedPrimaryIdentities([string]$DiscardToken, [switch]$IncludeStoppingOwner) {
    if (!(Test-Path -LiteralPath $captureData -PathType Container)) { return }
    Assert-PlainIdentityPath $sharedData
    Assert-PlainIdentityPath $captureData
    $folders = @(Get-ChildItem -LiteralPath $captureData -Directory -Force | Where-Object {
        $_.Name -cmatch '^primary-identity(-[0-9a-f]{32})?$' -and
            !($_.Attributes -band [IO.FileAttributes]::ReparsePoint)
    })
    if (!$folders -or (Test-CaptureMayUseIdentity)) { return }
    foreach ($folder in $folders) {
        if ($DiscardToken -and $folder.Name -cne "primary-identity-$DiscardToken") { continue }
        $marker = Join-Path $folder.FullName 'owner.txt'
        if (!$DiscardToken -and (Test-Path -LiteralPath $marker -PathType Leaf)) {
            Assert-PlainIdentityPath $marker
            $ownerStamp = (Get-TabletText $marker)
            $stopping = $IncludeStoppingOwner -and $IdentityOwnerPid -and
                $ownerStamp -eq "${IdentityOwnerPid}:$IdentityOwnerStarted"
            if (!$stopping -and $ownerStamp -match '^([1-9][0-9]{0,9}):([0-9]{1,18})$') {
                $controller = Get-IdentityOwner ([int]$Matches[1]) ([long]$Matches[2])
                if ($controller) { $controller.Dispose(); continue }
            }
        }
        try { Remove-PreparedIdentity $folder.FullName }
        catch [IO.IOException] { Write-Warning 'Credential files could not be removed（未能清理串流身份暂存文件）' }
        catch [UnauthorizedAccessException] { Write-Warning 'Credential cleanup denied（串流身份暂存清理被拒绝）' }
    }
}

function Copy-PrimaryAudioIdentity([string]$PrimaryConfig, [string]$IdentityDirectory) {
    try { $assets = Read-PrimaryAssets $PrimaryConfig }
    catch [UnauthorizedAccessException] { $assets = Read-PrimaryAssetsElevated $PrimaryConfig }
    Assert-IdentityRequestActive
    $certificateText = [Text.Encoding]::ASCII.GetString($assets.Files[0])
    $keyText = [Text.Encoding]::ASCII.GetString($assets.Files[1])
    if ($certificateText -notmatch '-----BEGIN CERTIFICATE-----' -or $keyText -notmatch '-----BEGIN (RSA |EC )?PRIVATE KEY-----') {
        throw 'Invalid primary credentials（主串流证书或私钥格式无效）'
    }
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    if (Test-Path -LiteralPath $IdentityDirectory) { throw 'Identity staging already exists（串流身份暂存目录已存在）' }
    $null = [IO.Directory]::CreateDirectory($IdentityDirectory, $acl)
    try {
        if ($identityOwner) {
            [IO.File]::WriteAllText((Join-Path $IdentityDirectory 'owner.txt'), "${IdentityOwnerPid}:$IdentityOwnerStarted")
        }
        $names = @('certificate.pem','certificate-key.pem','state.json')
        for ($index = 0; $index -lt $names.Count; $index++) {
            $file = [IO.File]::Open((Join-Path $IdentityDirectory $names[$index]), 'CreateNew', 'Write', 'None')
            try { $file.Write($assets.Files[$index], 0, $assets.Files[$index].Length) }
            finally { $file.Dispose() }
        }
        $expectedId = Read-PreparedIdentityId $IdentityDirectory
        $server = Read-Server $assets.Port
        if (!$server -or [string]$server.root.uniqueid -ne $expectedId.ToString('D')) {
            throw 'Primary host identity mismatch（暂存配对身份与当前主串流不一致）'
        }
    } catch {
        Remove-PreparedIdentity $IdentityDirectory
        throw
    }
}

function Write-Profile([string]$binding, [string]$displayId) {
    $configuration = @(
        "port = $basePort"
        'sunshine_name = TabletDisplay-2'
        "bind_address = $binding"
        'upnp = disabled'
        'system_tray = disabled'
        'gamepad_driver = none'
        'locale = zh'
        'origin_web_ui_allowed = pc'
        "log_path = $streamLog"
        "file_state = $stateFile"

        "cert = $certificate"
        "pkey = $certificateKey"
        "file_apps = $apps"
    )
    if ($displayId) { $configuration += "output_name = $displayId" }
    if ($AudioEndpoint) {
        $configuration += "audio_sink = $AudioEndpoint", 'external_audio = enabled', 'install_steam_audio_drivers = disabled'
    }
    $original = if (Test-Path -LiteralPath $configFile -PathType Leaf) { Read-TabletText $configFile }
    Write-TabletConfig $configFile $configuration $original
}

function Start-Streamer([string]$Arguments = ('"' + $configFile + '"')) {
    if (!('TabletDisplay.StreamerProcess' -as [type])) {
        Add-Type -TypeDefinition @"
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace TabletDisplay
{
    public static class StreamerProcess
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfo
        {
            public int Size;
            public IntPtr Reserved, Desktop, Title;
            public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
            public short ShowWindow, ReservedSize;
            public IntPtr ReservedData, Input, Output, Error;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInfo
        {
            public IntPtr Process, Thread;
            public int ProcessId, ThreadId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcess(string application, StringBuilder commandLine,
            IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles,
            uint flags, IntPtr environment, string directory, ref StartupInfo startup, out ProcessInfo info);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        public static Process Start(string executable, string arguments)
        {
            const uint CreateNoWindow = 0x08000000;
            var startup = new StartupInfo { Size = Marshal.SizeOf(typeof(StartupInfo)) };
            var commandLine = new StringBuilder("\"" + executable + "\" " + arguments);
            ProcessInfo info;
            // Sunshine logs to its configured file. Inheriting the script's pipes delays EOF
            // in the control panel for as long as the capture stays alive.
            if (!CreateProcess(executable, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                CreateNoWindow, IntPtr.Zero, Path.GetDirectoryName(executable), ref startup, out info))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            CloseHandle(info.Thread);
            Process process = null;
            try
            {
                process = Process.GetProcessById(info.ProcessId);
                // Cache a managed handle before closing the original, even for a fast-exiting child.
                if (process.Handle == IntPtr.Zero) throw new InvalidOperationException("Streamer process handle unavailable");
                return process;
            }
            catch
            {
                if (process != null) process.Dispose();
                throw;
            }
            finally { CloseHandle(info.Process); }
        }
    }
}
"@
    }
    return [TabletDisplay.StreamerProcess]::Start($sunshine, $Arguments)
}

function Save-CaptureTarget([string]$Target, [string]$DisplayId) {
    if (!$Target -or !$DisplayId) { return }
    try {
        @{ target = $Target; displayId = $DisplayId } | ConvertTo-Json -Compress |
            Write-TabletText $captureCache
    } catch [IO.IOException] { }
    catch [UnauthorizedAccessException] { }
}

function Set-SecondAdapter([bool]$Enable) {
    $verb = if ($Enable) { 'Enable' } else { 'Disable' }
    $task = Get-ScheduledTask -TaskName "TabletDisplay-SecondDisplay-$verb" -ErrorAction SilentlyContinue
    if (!$task) { return $false }
    if ([TabletDisplay.DisplayPaths].GetMethod('InvalidateAvailableCache')) { [TabletDisplay.DisplayPaths]::InvalidateAvailableCache() }
    if (([TabletDisplay.DisplayPaths]::AvailableMttCount() -gt 0) -eq $Enable) { return $true }
    $baseline = (Get-ScheduledTaskInfo -InputObject $task).LastRunTime
    Start-ScheduledTask -InputObject $task
    $sawRunning = $false
    $failedResult = $null
    for ($attempt=0; $attempt -lt 28; $attempt++) {
        if ([TabletDisplay.DisplayPaths].GetMethod('InvalidateAvailableCache')) { [TabletDisplay.DisplayPaths]::InvalidateAvailableCache() }
        if (([TabletDisplay.DisplayPaths]::AvailableMttCount() -gt 0) -eq $Enable) { return $true }
        $current = Get-ScheduledTask -TaskName $task.TaskName -TaskPath $task.TaskPath
        $info = Get-ScheduledTaskInfo -InputObject $current
        if ($current.State -eq 'Running') { $sawRunning = $true }
        if ($current.State -notin 'Running','Queued' -and ($sawRunning -or $info.LastRunTime -gt $baseline) -and
            $info.LastTaskResult -notin 0,267009,267045) {
            if ($failedResult -eq $info.LastTaskResult) { break }
            $failedResult = $info.LastTaskResult
        } else {
            $failedResult = $null
        }
        Start-Sleep -Milliseconds 250
    }
    if ([TabletDisplay.DisplayPaths].GetMethod('InvalidateAvailableCache')) { [TabletDisplay.DisplayPaths]::InvalidateAvailableCache() }
    if (([TabletDisplay.DisplayPaths]::AvailableMttCount() -gt 0) -eq $Enable) { return $true }
    $result = (Get-ScheduledTaskInfo -InputObject $task).LastTaskResult
    if ($Enable -and $result -eq 1167) {
        throw 'Second virtual adapter disconnected (1167)（第二路虚拟显卡未连接，请恢复虚拟显示驱动后重试）'
    }
    throw "Second virtual adapter did not $($verb.ToLowerInvariant()) ($result)（第二路虚拟显卡切换失败，请检查虚拟显示驱动）"
}

$enabledAdapter = $false
try {
    $lockTimeout = if ($DiscardPrimaryIdentity -or $RecoverPrimaryIdentity -or $StopCaptureOnExit -or $PreparePrimaryIdentity) { 4000 } else { 0 }
    try { $locked = $mutex.WaitOne($lockTimeout) }
    catch [Threading.AbandonedMutexException] { $locked = $true }
    if (!$locked) { throw 'Second display startup is in progress（第二副屏正在启动）' }
    if ($DiscardPrimaryIdentity -or $RecoverPrimaryIdentity) {
        Remove-OrphanedPrimaryIdentities $IdentityToken
        exit 0
    }
    if ($StopCaptureOnExit -or $StopCapture) {
        $record = if (Test-Path -LiteralPath $runtime) { Get-TabletText $runtime | ConvertFrom-Json }
        if (!$record.audioEndpoint) {
            if ($borrowedTarget -and $record) {
                throw 'Capture target ownership mismatch（串流记录与借用目标归属不符）'
            }
            if ($StopCaptureOnExit) { Remove-OrphanedPrimaryIdentities -IncludeStoppingOwner }
            exit 0
        }
        $Stop = $true
    }
    if ($PreparePrimaryIdentity) {
        if ($IdentityOwnerPid) {
            $identityOwner = Get-IdentityOwner $IdentityOwnerPid $IdentityOwnerStarted
            if (!$identityOwner) { throw 'Credential request owner exited（身份请求所属控制台已退出）' }
        }
        if ($IdentityCancelEvent) {
            $identityCancellation = [Threading.EventWaitHandle]::OpenExisting($IdentityCancelEvent)
        }
        Assert-IdentityRequestActive
        $primaryConfig = if ($managed) {
            (Get-TabletText $profilePath | ConvertFrom-Json).sunshineConfig
        } else { $profile.sunshineConfig }
        $null = New-Item -ItemType Directory -Path $captureData -Force
        Copy-PrimaryAudioIdentity $primaryConfig $identity
        try { Assert-IdentityRequestActive }
        catch { Remove-PreparedIdentity $identity; throw }
        exit 0
    }
    if (!$Stop -and !(Test-Path -LiteralPath $sunshine -PathType Leaf)) { throw 'Streaming component unavailable（找不到串流组件）' }
    Add-Type -AssemblyName System.Windows.Forms,System.Security
    $displaySources = 'MonitorProbe.cs','DisplayPaths.cs','ScreenArrangement.cs' | ForEach-Object { Join-Path $root $_ }
    Add-Type -Path $displaySources -ReferencedAssemblies 'System.Drawing','System.Windows.Forms','System.Core'
    $previousLayout = [TabletDisplay.DisplayPaths]::ReadDesktopLayout()
    $saved = if (Test-Path -LiteralPath $runtime) { Get-TabletText $runtime | ConvertFrom-Json }
    $running = if ($saved) { Get-CimInstance Win32_Process -Filter "ProcessId=$([int]$saved.processId)" }
    $expectedHost = if ($saved.audioEndpoint) { $captureHost } else { $normalSunshine }
    $expectedConfig = if ($saved.audioEndpoint) { Join-Path $captureData 'sunshine.conf' } else { Join-Path $sharedData 'sunshine.conf' }
    if ($Stop -and $saved.audioEndpoint) { $streamLog = Join-Path $captureData 'sunshine.log' }
    $started = 0
    $image = $null
    if ($running) {
        $image = $running.ExecutablePath
        if (!$image) {
            Initialize-IdentityPipe
            $image = [TabletDisplay.IdentityPipe]::TryGetProcessImage($running.ProcessId)
        }
        try {
            $started = Get-Process -Id $running.ProcessId -ErrorAction Stop |
                ForEach-Object { $_.StartTime.ToUniversalTime().Ticks }
        } catch { }
    }
    $ours = Test-OwnedStreamer $saved $running $started $image $expectedHost $expectedConfig
    $displays = @([TabletDisplay.MonitorProbe]::ExtendedVirtualDisplays('MttVDD'))
    $firstTarget = if ($FirstTargetBase64) { [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($FirstTargetBase64)) }
    $first = if ($managed) {
        $profile = Get-TabletText $profilePath | ConvertFrom-Json
        if (!$firstTarget) { $firstTarget = $profile.primaryTarget }
        $mainLog = Join-Path (Split-Path -LiteralPath $profile.sunshineConfig) 'sunshine.log'
        if ($firstTarget) { [TabletDisplay.DisplayPaths]::ActiveVirtualDisplay($firstTarget) }
        else {
            $displays | Where-Object { $profile.primaryDisplayId -and (Read-CaptureId $mainLog $_) -eq $profile.primaryDisplayId } |
                Select-Object -First 1
        }
    } else {
        [TabletDisplay.MonitorProbe]::FindExtendedParsec()
    }
    if ($first -and $managed -and !$firstTarget) {
        $firstTarget = [TabletDisplay.DisplayPaths]::VirtualTarget($first, $true)
    }
    if ($borrowedTarget -and !$Stop) {
        $borrowedDisplay = [TabletDisplay.DisplayPaths]::ActiveVirtualDisplay($borrowedTarget)
        $resolvedTarget = if ($borrowedDisplay) { [TabletDisplay.DisplayPaths]::VirtualTarget($borrowedDisplay, $true) }
        if (!$managed -or !(Test-BorrowedPrimaryTarget $borrowedTarget $profile.primaryTarget $borrowedDisplay $resolvedTarget $displays)) {
            throw 'Active primary virtual target mismatch（无法确认活动的主路虚拟屏目标）'
        }
        $borrowedRefresh = 0
        $borrowedBounds = [ScreenArrangement]::Read($borrowedDisplay, [ref]$borrowedRefresh)
        $mainBounds = [ScreenArrangement]::Read([Windows.Forms.Screen]::PrimaryScreen.DeviceName)
        if ($borrowedBounds.IsEmpty -or !$borrowedRefresh -or $mainBounds.IsEmpty -or $borrowedBounds.IntersectsWith($mainBounds)) {
            throw 'Borrowed target is not an independent extended display（借用目标须为独立扩展屏）'
        }
        if ($ValidateBorrowedPrimaryTarget) {
            $null = Read-PreparedIdentityId $identity
            if ($saved -or (Read-Server) -or
                ([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() |
                    Where-Object Port -in $tcpStreamPorts)) {
                throw 'Second streaming slot is not free（第二串流槽位尚未释放）'
            }
            exit 0
        }
        if ($saved -and !(Test-BorrowedCaptureRecord $saved $borrowedTarget $IdentityToken)) {
            throw 'Capture target ownership mismatch（串流记录与借用目标归属不符）'
        }
    }
    if ($ValidateSecondaryTransition) {
        $active = if ($ours -and $saved.target -and $saved.borrowedPrimaryTarget -ne $true) { [TabletDisplay.DisplayPaths]::ActiveVirtualDisplay($saved.target) }
        if (!$active -or $active -eq $first -or
            $displays -notcontains $active -or !(Read-Server)) {
            throw 'Secondary capture prerequisites unavailable（第二副屏捕获条件未就绪，请检查虚拟显示驱动）'
        }
        exit 0
    }
    if ($Stop) {
        if ($borrowedTarget) {
            if (!$saved) { exit 0 }
            if (!(Test-BorrowedCaptureRecord $saved $borrowedTarget $IdentityToken)) {
                throw 'Capture target ownership mismatch（串流记录与借用目标归属不符）'
            }
        }
        if ($IfIdle) {
            $listeners = [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveUdpListeners()
            if ($listeners | Where-Object { $_.Port -in (($basePort + 9)..($basePort + 11)) }) { exit 0 }
        }
        if (!$saved) {
            if (!$KeepDisplay) {
                if (!$managed) { $null = Set-SecondAdapter $false }
                $null = [ScreenArrangement]::PreservePositions($previousLayout, $null)
            }
            exit 0
        }
        if ($saved.borrowedPrimaryTarget -ne $true) { Save-CaptureTarget $saved.target $saved.displayId }
        $owned = if ($ours -and $started) { Get-IdentityOwner ([int]$saved.processId) $started }
        if ($owned) {
            try {
                try { $owned.Kill() }
                catch [InvalidOperationException] { if (!$owned.HasExited) { throw } }
                if (!$owned.WaitForExit(5000)) { throw 'Capture shutdown timed out（捕获进程停止超时）' }
            } finally { $owned.Dispose() }
        }
        $streamPorts = [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners()
        if ($streamPorts | Where-Object Port -in $tcpStreamPorts) {
            throw 'Second streaming port still in use（第二路串流端口仍在使用，已保留运行记录及身份副本）'
        }
        if ($running -and !$ours -and (!$started -or !$saved.started -or $started -eq [long]$saved.started)) {
            throw 'Second streaming process ownership uncertain（无法核验第二路进程归属，已保留运行记录及身份副本）'
        }
        try {
            if ($saved.primaryIdentity) {
                if ($saved.identityToken -cmatch '^[0-9a-f]{32}$') {
                    Remove-OrphanedPrimaryIdentities $saved.identityToken
                } else {
                    Remove-OrphanedPrimaryIdentities
                }
            }
            if ($StopCaptureOnExit) { Remove-OrphanedPrimaryIdentities -IncludeStoppingOwner }
        } catch {
            Write-Warning 'Credential cleanup deferred（身份暂存待下次安全清理）'
        }
        if ($KeepDisplay -or $saved.borrowedPrimaryTarget -eq $true) {
            Remove-Item -LiteralPath $runtime -Force
            exit 0
        }
        $attached = $displays | Where-Object {
            !$saved.target -and $_ -eq $saved.display -and (Read-CaptureId $streamLog $_) -eq $saved.displayId
        } | Select-Object -First 1
        $removed = !$managed -and (Set-SecondAdapter $false)
        $detachTarget = if ($saved.target) { [TabletDisplay.DisplayPaths]::CanonicalTarget($saved.target) }
            elseif ($attached -and $attached -ne $first) { [TabletDisplay.DisplayPaths]::VirtualTarget($attached, $true) }
        if (!$removed -and $detachTarget -and [TabletDisplay.DisplayPaths]::ActiveVirtualDisplay($detachTarget)) {
            if ($firstTarget -and $detachTarget -eq [TabletDisplay.DisplayPaths]::CanonicalTarget($firstTarget)) {
                throw 'Capture target ownership mismatch（串流记录与主路目标重合）'
            }
            if (![TabletDisplay.DisplayPaths]::DisableVirtual($detachTarget, $true)) {
                throw 'Second display did not detach（第二副屏未能停用）'
            }
        }
        $null = [ScreenArrangement]::PreservePositions($previousLayout, $null)
        Remove-Item -LiteralPath $runtime -Force
        exit 0
    }
    if ($managed -and !$firstTarget) { throw 'Primary virtual target unknown（无法识别第一路虚拟屏）' }
    if ($borrowedTarget) {
        $second = $borrowedDisplay
    } else {
        if ($saved.borrowedPrimaryTarget -eq $true) {
            throw 'Borrowed capture is still registered（借用主路目标的捕获记录尚未清理）'
        }
        $second = $displays | Where-Object { $_ -ne $first } | Select-Object -First 1
        if ([TabletDisplay.DisplayPaths].GetMethod('InvalidateAvailableCache')) { [TabletDisplay.DisplayPaths]::InvalidateAvailableCache() }
        if ([TabletDisplay.DisplayPaths]::AvailableMttCount() -eq 0) {
            $enabledAdapter = Set-SecondAdapter $true
            if ($enabledAdapter) { $second = [TabletDisplay.MonitorProbe]::FindExtendedVirtualDisplay('MttVDD') }
        }
        if (!$second) {
            $second = [TabletDisplay.DisplayPaths]::EnableVirtual($true, $null, $firstTarget)
            $activated = if ($second) { [TabletDisplay.DisplayPaths]::VirtualTarget($second, $true) }
        }
        if (!$second) { throw 'Second display unavailable（无法启用第二路虚拟屏，请检查驱动）' }
        $desktopMode = [ScreenArrangement]::Read($second)
        if ($desktopMode.Width -eq 800 -and $desktopMode.Height -eq 600) {
            $null = [ScreenArrangement]::SetResolution($second, 1920, 1080, $null)
        }
        if (![ScreenArrangement]::PreservePositions($previousLayout, $second)) {
            throw 'Screen arrangement could not be preserved（无法保留原有屏幕排列）'
        }
    }
    $target = [Windows.Forms.Screen]::AllScreens | Where-Object DeviceName -EQ $second
    $primary = [Windows.Forms.Screen]::PrimaryScreen
    $firstScreen = [Windows.Forms.Screen]::AllScreens | Where-Object DeviceName -EQ $first
    if (!$target -or $target.Primary -or $target.Bounds.IntersectsWith($primary.Bounds) -or
        (!$borrowedTarget -and $firstScreen -and $target.Bounds.IntersectsWith($firstScreen.Bounds))) {
        throw 'Second display is not independent（第二副屏必须处于扩展模式）'
    }

    $null = New-Item -ItemType Directory -Path $data -Force
    if (Read-Server) {
        if ($borrowedTarget -and !(Test-BorrowedCaptureRecord $saved $borrowedTarget $IdentityToken)) {
            throw 'Capture target ownership mismatch（串流记录与借用目标归属不符）'
        }
        if (!(Test-SecondStreamProfile $saved $ours $second $AudioEndpoint ([bool]$ReusePrimaryIdentity))) {
            throw 'Second stream conflicts with another display（第二副屏正在使用其他配置，请先退出）'
        }
        if ($RetainDisplay -and $saved.target) {
            $saved | Add-Member retainDisplay $true -Force
            $saved | ConvertTo-Json -Compress | Write-TabletText $runtime
        }
        exit 0
    }

    if ($borrowedTarget -and
        ([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() |
            Where-Object Port -in $tcpStreamPorts)) {
        throw 'Second streaming slot is not free（第二串流槽位尚未释放）'
    }
    if ($ReusePrimaryIdentity) {
        $expectedId = Read-PreparedIdentityId $identity
    }

    Write-TabletText $apps '{"env":{},"apps":[{"name":"Desktop","image-path":"desktop.png"}]}'
    if (!$ReusePrimaryIdentity -and !(Test-Path -LiteralPath $secretFile)) {
        Write-Profile '127.0.0.1' ''
        $password = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
        $creds = Start-Streamer ('"{0}" --creds tabletdisplay {1}' -f $configFile,$password)
        try {
            if (!$creds.WaitForExit(15000)) {
                Stop-Process -InputObject $creds -ErrorAction SilentlyContinue
                throw 'Pairing initialization timed out（初始化第二副屏配对超时）'
            }
            if ($creds.ExitCode -ne 0 -or !(Test-Path -LiteralPath $stateFile)) { throw 'Cannot initialize second pairing' }
        } finally { $creds.Dispose() }
        $secured = [Security.Cryptography.ProtectedData]::Protect([Text.Encoding]::UTF8.GetBytes($password),$null,'CurrentUser')
        Write-TabletText $secretFile ([Convert]::ToBase64String($secured))
    }
    $targetId = [TabletDisplay.DisplayPaths]::VirtualTarget($second, $true)
    if ($targetId -and [TabletDisplay.DisplayPaths]::HasClonedVirtualOutput($true, $targetId, $null)) {
        throw 'Capture target is cloned（串流目标与其他屏幕复制）'
    }
    if ($borrowedTarget -and $targetId -ne $borrowedTarget) {
        throw 'Borrowed display target changed（借用的显示目标已变化）'
    }
    $cached = if (Test-Path -LiteralPath $captureCache) {
        try { Get-TabletText $captureCache | ConvertFrom-Json } catch { $null }
    }
    $candidate = [guid]::Empty
    $useCache = !$borrowedTarget -and $targetId -and $cached -and $cached.target -eq $targetId -and
        [guid]::TryParse([string]$cached.displayId, [ref]$candidate)
    $desktopBounds = [Windows.Forms.SystemInformation]::VirtualScreen
    $captureX = $target.Bounds.X - $desktopBounds.X
    $captureY = $target.Bounds.Y - $desktopBounds.Y
    $offset = "(?m)^\s*Offset\s*:\s*$($captureX)x$($captureY)\s*$"
    $plans = if ($useCache) { 'cached', 'probe' } else { 'probe' }
    foreach ($plan in $plans) {
        $displayId = if ($plan -eq 'cached') { $candidate.ToString('B') } else { $null }
        if (!$displayId) {
            Write-Profile '127.0.0.1' ''
            if (Test-Path -LiteralPath $streamLog) { Move-Item -LiteralPath $streamLog -Destination "$streamLog.previous" -Force }
            $process = Start-Streamer
            for ($attempt=0; $attempt -lt 40; $attempt++) {
                if ($process.HasExited) { throw 'Screen probe stopped（第二副屏探测程序提前退出）' }
                if (Test-Path -LiteralPath $streamLog) {
                    $displayId = Read-CaptureId $streamLog $second
                    if ($displayId) { break }
                }
                Start-Sleep -Milliseconds 500
            }
            if (!$displayId) { throw 'Capture ID unavailable（串流组件没有识别到第二副屏）' }
            Stop-Process -InputObject $process
            if (!$process.WaitForExit(5000)) { throw 'Capture shutdown timed out（捕获进程停止超时）' }
            $process = $null
        }
        Write-Profile '0.0.0.0' $displayId
        if (Test-Path -LiteralPath $streamLog) { Move-Item -LiteralPath $streamLog -Destination "$streamLog.previous" -Force }
        $process = Start-Streamer
        for ($attempt=0; $attempt -lt 40; $attempt++) {
            if ($process.HasExited) { break }
            $serverInfo = Read-Server
            if ($serverInfo -and $ReusePrimaryIdentity -and [string]$serverInfo.root.uniqueid -ne $expectedId.ToString('D')) {
                throw 'Streaming server identity changed（专用音频通道未复用原配对身份）'
            }
            if ($serverInfo -and (Test-Path -LiteralPath $certificate) -and (Test-Path -LiteralPath $streamLog)) {
                $observed = Read-CaptureId $streamLog $second
                if ($observed -and $observed -ne $displayId) { break }
                if ($observed -and (Select-String -LiteralPath $streamLog -Pattern $offset -Quiet)) {
                    [TabletDisplay.DisplayPaths]::Invalidate()
                    if ($targetId -and ([TabletDisplay.DisplayPaths]::ActiveVirtualDisplay($targetId) -ne $second -or
                        [TabletDisplay.DisplayPaths]::HasClonedVirtualOutput($true, $targetId, $null))) {
                        throw 'Capture source changed（串流目标已停用或合并到复制屏）'
                    }
                    if ($borrowedTarget) {
                        $refresh = 0
                        if ([TabletDisplay.DisplayPaths]::ActiveVirtualDisplay($borrowedTarget) -ne $second -or
                            [ScreenArrangement]::Read($second, [ref]$refresh) -ne $borrowedBounds -or
                            $refresh -ne $borrowedRefresh) {
                            throw 'Borrowed display mode changed（借用目标的显示模式或位置已变化）'
                        }
                    }
                    @{ processId = $process.Id; display = $second; displayId = $displayId; target = $targetId
                        started = $process.StartTime.ToUniversalTime().Ticks; audioEndpoint = $AudioEndpoint
                        primaryIdentity = [bool]$ReusePrimaryIdentity; identityToken = $IdentityToken
                        borrowedPrimaryTarget = [bool]$borrowedTarget
                        retainDisplay = [bool]($RetainDisplay -or ($saved.retainDisplay -and $saved.target -eq $targetId)) } |
                        ConvertTo-Json -Compress | Write-TabletText $runtime
                    if (!$borrowedTarget) { Save-CaptureTarget $targetId $displayId }
                    Write-Output ("TabletDisplay-Second-Child {0} {1}" -f $process.Id,$process.StartTime.ToUniversalTime().Ticks)
                    $process = $null
                    $activated = $null
                    $enabledAdapter = $false
                    exit 0
                }
            }
            Start-Sleep -Milliseconds 500
        }
        if (!$process.HasExited) { Stop-Process -InputObject $process }
        if (!$process.WaitForExit(5000)) { throw 'Capture shutdown timed out（捕获进程停止超时）' }
        $process = $null
    }
    throw 'Capture verification failed（无法核验第二副屏的捕获位置）'
} catch {
    Write-Output $_.Exception.Message
    exit 1
} finally {
    if ($process) {
        try {
            if (!$process.HasExited) {
                Stop-Process -InputObject $process -ErrorAction SilentlyContinue
                $null = $process.WaitForExit(5000)
            }
        } finally { $process.Dispose() }
    }
    if ($activated) {
        try { $null = [TabletDisplay.DisplayPaths]::DisableVirtual($activated, $true) } catch {}
    }
    if ($enabledAdapter) {
        try { $null = Set-SecondAdapter $false } catch {}
    }
    if (($activated -or $enabledAdapter) -and $previousLayout) {
        try { $null = [ScreenArrangement]::PreservePositions($previousLayout, $null) } catch {}
    }
    if ($identityCancellation) { $identityCancellation.Dispose() }
    if ($identityOwner) { $identityOwner.Dispose() }
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
