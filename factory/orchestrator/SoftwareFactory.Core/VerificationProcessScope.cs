using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SoftwareFactory.Core;

/// <summary>Best-effort owned-process cleanup for finite verification, NOT an OS/security sandbox.</summary>
internal sealed class VerificationProcessScope : IDisposable
{
    private SafeFileHandle? _job;
    private int _group;

    public static ProcessStartInfo StartInfo(string executable, IEnumerable<string> args, string directory)
    {
        // setsid executes the command in a new session/group, without a shell or argument interpolation.
        if (OperatingSystem.IsLinux())
            return ProcessTools.StartInfo(ProcessTools.FindExecutable("setsid"), new[] { "--", executable }.Concat(args), directory);
        return ProcessTools.StartInfo(executable, args, directory);
    }

    public VerificationProcessScope()
    {
        if (!OperatingSystem.IsWindows()) return;
        _job = CreateJobObject(IntPtr.Zero, null);
        if (_job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot create verification job.");
        var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = 0x2000 } }; // KILL_ON_JOB_CLOSE
        var buffer = Marshal.AllocHGlobal(Marshal.SizeOf<ExtendedLimits>());
        try
        {
            Marshal.StructureToPtr(limits, buffer, false);
            if (!SetInformationJobObject(_job, 9, buffer, (uint)Marshal.SizeOf<ExtendedLimits>()))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot configure verification job.");
        }
        catch { _job.Dispose(); throw; }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public void Attach(Process process)
    {
        if (OperatingSystem.IsWindows() && _job is not null && !AssignProcessToJobObject(_job, process.SafeHandle))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot own verification process tree; refusing uncontained verification.");
        if (OperatingSystem.IsLinux()) _group = process.Id;
    }

    public bool HasDescendants
    {
        get
        {
            if (OperatingSystem.IsWindows() && _job is not null)
            {
                if (!QueryInformationJobObject(_job, 1, out var info, (uint)Marshal.SizeOf<Accounting>(), IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot inspect verification job.");
                return info.ActiveProcesses > 0;
            }
            return OperatingSystem.IsLinux() && _group > 0 && Kill(-_group, 0) == 0;
        }
    }

    public void Dispose()
    {
        _job?.Dispose(); // closes only our unique job: all descendants are terminated
        _job = null;
        if (OperatingSystem.IsLinux() && _group > 0) { _ = Kill(-_group, 9); _group = 0; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public UIntPtr MinWorkingSet, MaxWorkingSet;
        public uint ActiveLimit;
        public UIntPtr Affinity;
        public uint Priority, Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters { public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Accounting
    {
        public long UserTime, KernelTime, PeriodUserTime, PeriodKernelTime;
        public uint PageFaults, Processes, ActiveProcesses, TerminatedProcesses;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int type, IntPtr info, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int type, out Accounting info, uint length, IntPtr returnedLength);
    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int pid, int signal);
}
