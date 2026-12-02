using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

internal sealed class TabletDisplayHostService : ServiceBase
{
    private const string Name = "TabletDisplayHostService";
    private readonly ManualResetEvent stop = new ManualResetEvent(false);
    private Thread supervisor;

    private TabletDisplayHostService()
    {
        ServiceName = Name;
        CanShutdown = true;
        AutoLog = false;
    }

    private static void Main()
    {
        Run(new TabletDisplayHostService());
    }

    protected override void OnStart(string[] args)
    {
        supervisor = new Thread(Supervise) { IsBackground = true, Name = "Sunshine console session" };
        supervisor.Start();
    }

    protected override void OnShutdown() { OnStop(); }

    protected override void OnStop()
    {
        stop.Set();
        if (supervisor != null) supervisor.Join(8000);
    }

    private void Supervise()
    {
        string directory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "live-audio-host");
        string executable = Path.Combine(directory, "sunshine.exe");
        while (!stop.WaitOne(0))
        {
            uint session = WTSGetActiveConsoleSessionId();
            if (session != uint.MaxValue && session != 0)
            {
                try
                {
                    using (var child = new SessionChild(executable, directory, session))
                    {
                        while (!stop.WaitOne(1000) && WTSGetActiveConsoleSessionId() == session && child.Running) { }
                        child.Stop(directory, session);
                    }
                }
                catch (Win32Exception error) { WriteFailure(directory, error.NativeErrorCode); }
                catch (IOException) { WriteFailure(directory, 0); }
            }
            if (stop.WaitOne(3000)) break;
        }
    }

    private static void WriteFailure(string directory, int code)
    {
        try
        {
            string path = Path.Combine(directory, "config", "service.log");
            if (File.Exists(path) && new FileInfo(path).Length > 65536) File.Delete(path);
            File.AppendAllText(path, DateTime.UtcNow.ToString("o") + " Error: host startup " + code +
                Environment.NewLine, new UTF8Encoding(false));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class SessionChild : IDisposable
    {
        private readonly SafeFileHandle job;
        private readonly SafeFileHandle process;
        private readonly uint pid;

        internal SessionChild(string executable, string directory, uint session)
        {
            job = CreateJobObject(IntPtr.Zero, null);
            try
            {
                if (job.IsInvalid) throw new Win32Exception();
                var limits = new JobLimits();
                limits.Basic.Flags = 0x2000 | 0x0800; // KILL_ON_JOB_CLOSE | BREAKAWAY_OK
                if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf(typeof(JobLimits))))
                    throw new Win32Exception();
                var info = Launch(executable, "\""+executable+"\" \"config\\sunshine.conf\"", directory, session, 0x00000004 | 0x00000010);
                process = new SafeFileHandle(info.Process, true);
                pid = info.Pid;
                using (var thread = new SafeFileHandle(info.Thread, true))
                {
                    if (!AssignProcessToJobObject(job, process) || ResumeThread(thread) == uint.MaxValue)
                    {
                        int error = Marshal.GetLastWin32Error();
                        TerminateProcess(process, 1);
                        throw new Win32Exception(error);
                    }
                }
            }
            catch
            {
                job.Dispose();
                if (process != null) process.Dispose();
                throw;
            }
        }

        internal bool Running { get { return WaitForSingleObject(process, 0) == 258; } }

        internal void Stop(string directory, uint session)
        {
            if (!Running) return;
            // Reuse the packaged upstream helper solely to send Ctrl-C to our own PID.
            string helper = Path.Combine(directory, "tools", "sunshinesvc.exe");
            var info = Launch(helper, "\"" + helper + "\" --terminate " + pid, directory, session, 0x00000008);
            using (var threading = new SafeFileHandle(info.Thread, true))
            using (var termination = new SafeFileHandle(info.Process, true))
            {
                WaitForSingleObject(termination, 1500);
                WaitForSingleObject(process, 4000);
            }
        }

        public void Dispose()
        {
            job.Dispose();
            process.Dispose();
        }
    }

    private static ProcessInfo Launch(string executable, string command, string directory, uint session, uint flags)
    {
        SafeFileHandle source, token;
        using (var current = Process.GetCurrentProcess())
            if (!OpenProcessToken(current.Handle, 0x2, out source)) throw new Win32Exception();
        using (source)
            if (!DuplicateTokenEx(source, 0x02000000, IntPtr.Zero, 2, 1, out token)) throw new Win32Exception();
        using (token)
        {
            if (!SetTokenInformation(token, 12, ref session, 4)) throw new Win32Exception();
            var info = new Startup { Size = Marshal.SizeOf(typeof(Startup)), Desktop = @"winsta0\default", Flags = 1, Show = 0 };
            ProcessInfo result;
            if (!CreateProcessAsUser(token, executable, new StringBuilder(command), IntPtr.Zero, IntPtr.Zero,
                false, flags, IntPtr.Zero, directory, ref info, out result)) throw new Win32Exception();
            return result;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Startup
    {
        public int Size;
        public string Reserved, Desktop, Title;
        public int X, Y, W, H, XCount, YCount, Fill, Flags;
        public short Show, ReservedLength;
        public IntPtr ReservedData, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo { public IntPtr Process, Thread; public uint Pid, Tid; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessTime, PerJobTime;
        public uint Flags;
        public UIntPtr MinWorkingSet, MaxWorkingSet;
        public uint Processes;
        public UIntPtr Affinity;
        public uint Priority, Class;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public BasicLimits Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int info, ref JobLimits value, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeFileHandle process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(SafeFileHandle thread);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(SafeFileHandle handle, uint timeout);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(SafeFileHandle handle, int code);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeFileHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(SafeFileHandle source, uint access, IntPtr attributes, int impersonation, int type, out SafeFileHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(SafeFileHandle token, int type, ref uint session, int size);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUser(SafeFileHandle token, string application, StringBuilder command, IntPtr processAttributes,
        IntPtr threadAttributes, bool inherit, uint flags, IntPtr environment, string directory, ref Startup startup, out ProcessInfo info);
}
