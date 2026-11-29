using System.ComponentModel;
using System.Runtime.InteropServices;
using CDPIUI.TrayIcon.Helper.Basic;
using static CDPIUI.TrayIcon.Helper.Basic.ConPTYNativeMethods;

namespace CDPIUI.TrayIcon.Helper;

/// <summary>Owns the process and private Job Object of one GoodCheck run.</summary>
internal sealed class GoodCheckProcessRun
{
    private const int JobObjectBasicAccountingInformation = 1;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x00002000;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(125);

    private IntPtr _job;
    private IntPtr _process;
    private bool _reportedInvalidWait;
    private bool _reportedAccountingError;

    private GoodCheckProcessRun(IntPtr job)
    {
        _job = job;
    }

    internal static GoodCheckProcessRun Create()
    {
        IntPtr job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot create the GoodCheck job.");

        var limits = new JobExtendedLimits();
        limits.Basic.LimitFlags = KillOnJobClose;
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits,
                (uint)Marshal.SizeOf<JobExtendedLimits>()))
        {
            var error = new Win32Exception(Marshal.GetLastWin32Error(), "Cannot configure the GoodCheck job.");
            CloseHandle(job);
            throw error;
        }
        return new GoodCheckProcessRun(job);
    }

    internal void Start(string executable, string args)
    {
        PROCESS_INFORMATION launched = StartProcessInJob(
            executable, args, Path.GetDirectoryName(executable) ?? Environment.CurrentDirectory, _job);
        _process = launched.hProcess;
        CloseHandle(launched.hThread);
    }

    internal async Task WaitForExitAsync(CancellationToken cancellationToken)
    {
        uint result;
        while ((result = ReadParentWait()) == WAIT_TIMEOUT)
            await Task.Delay(PollInterval, cancellationToken);

        if (result != WAIT_OBJECT_0)
            throw new Win32Exception($"Cannot confirm GoodCheck process exit (wait result 0x{result:X8}).");
    }

    internal void RequestStop()
    {
        if (_process == IntPtr.Zero || ReadActiveMembers() == 0)
            return;

        if (!TerminateJobObject(_job, 1))
        {
            Logger.Instance.CreateWarningLog(nameof(GoodCheckProcessRun),
                $"Cannot stop the GoodCheck job (error {Marshal.GetLastWin32Error()}).");
        }
    }

    internal async Task ConfirmAndReleaseAsync()
    {
        if (_process != IntPtr.Zero)
        {
            await ConfirmQuiescenceAsync(
                ReadParentWait, CloseParentHandle, ReadActiveMembers, () => Task.Delay(PollInterval));
        }

        CloseHandle(_job);
        _job = IntPtr.Zero;
    }

    private void CloseParentHandle()
    {
        CloseHandle(_process);
        _process = IntPtr.Zero;
    }

    internal static async Task ConfirmQuiescenceAsync(
        Func<uint> readParentWait, Action closeParent, Func<uint?> readActiveMembers, Func<Task> retryDelay)
    {
        await ConPTYProcessWatcher.ReleaseAfterConfirmedExitAsync(
            readParentWait, retryDelay, watcher: null, release: closeParent);

        // The exited process handle can hold a reference needed by job accounting.
        // A failed query returns null and must never stand for an empty job.
        while (readActiveMembers() != 0)
            await retryDelay();
    }

    private uint ReadParentWait()
    {
        uint result = WaitForSingleObject(_process, 0);
        if (!_reportedInvalidWait && result != WAIT_OBJECT_0 && result != WAIT_TIMEOUT)
        {
            _reportedInvalidWait = true;
            Logger.Instance.CreateWarningLog(nameof(GoodCheckProcessRun),
                $"GoodCheck exit remains unconfirmed (wait result 0x{result:X8}).");
        }
        return result;
    }

    private uint? ReadActiveMembers()
    {
        if (QueryInformationJobObject(_job, JobObjectBasicAccountingInformation, out JobAccounting accounting,
                (uint)Marshal.SizeOf<JobAccounting>(), out _))
            return accounting.ActiveProcesses;

        if (!_reportedAccountingError)
        {
            _reportedAccountingError = true;
            Logger.Instance.CreateWarningLog(nameof(GoodCheckProcessRun),
                $"Cannot confirm the GoodCheck job is empty (error {Marshal.GetLastWin32Error()}).");
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobAccounting
    {
        public long TotalUserTime;
        public long TotalKernelTime;
        public long ThisPeriodTotalUserTime;
        public long ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount;
        public uint TotalProcesses;
        public uint ActiveProcesses;
        public uint TotalTerminatedProcesses;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobBasicLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobIoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobExtendedLimits
    {
        public JobBasicLimits Basic;
        public JobIoCounters Io;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr jobAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JobExtendedLimits limits, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(
        IntPtr job, int infoClass, out JobAccounting accounting, uint length, out uint returnedLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(IntPtr job, uint exitCode);
}
