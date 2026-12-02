using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal static partial class LiveHub
{
    [StructLayout(LayoutKind.Sequential)]
    private struct CaptureJobBasicLimits
    {
        public long ProcessUserTime, JobUserTime;
        public uint Flags;
        public UIntPtr MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CaptureJobLimits
    {
        public CaptureJobBasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true)]
    private static extern SafeFileHandle CreateCaptureJob(IntPtr attributes, IntPtr name);

    [DllImport("kernel32.dll", EntryPoint = "SetInformationJobObject", SetLastError = true)]
    private static extern bool SetCaptureJobLimits(SafeFileHandle job, int kind, ref CaptureJobLimits limits, int length);

    [DllImport("kernel32.dll", EntryPoint = "AssignProcessToJobObject", SetLastError = true)]
    private static extern bool AssignCaptureJob(SafeFileHandle job, IntPtr process);

    private static SafeFileHandle OwnCaptureProcessTree(Process process)
    {
        const int extendedLimits = 9;
        const uint killOnClose = 0x2000;
        SafeFileHandle job = CreateCaptureJob(IntPtr.Zero, IntPtr.Zero);
        try
        {
            var limits = new CaptureJobLimits { Basic = new CaptureJobBasicLimits { Flags = killOnClose } };
            if (!job.IsInvalid && SetCaptureJobLimits(job, extendedLimits, ref limits, Marshal.SizeOf(typeof(CaptureJobLimits)))
                && !process.HasExited && AssignCaptureJob(job, process.Handle)) return job;
        }
        catch (InvalidOperationException ex) { Diagnostics.Report("解析进程已退出", ex); }
        catch (System.ComponentModel.Win32Exception ex) { Diagnostics.Report("初始化解析进程组", ex); }
        job.Dispose();
        return null;
    }
}
