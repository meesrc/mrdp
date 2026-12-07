using System;
using System.Runtime.InteropServices;

namespace Mrdp.Session
{
    // A Windows Job Object set to KILL all member processes when its handle closes
    // (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE). The pre-connect command's process is placed in it so the
    // whole command process tree dies when this session process exits — either normally (Dispose on
    // window close) OR on a crash (Windows tears the job down with its last handle). `cmd /C <cmd>`
    // spawns the real command as a child, so killing only cmd.exe's PID would orphan that child; a job
    // kills the entire tree, which is the only reliable mechanism here.
    internal sealed class JobObject : IDisposable
    {
        private IntPtr _handle;

        public JobObject()
        {
            _handle = CreateJobObject(IntPtr.Zero, null);
            if (_handle == IntPtr.Zero) return;
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            int len = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
            IntPtr p = Marshal.AllocHGlobal(len);
            bool limited = false;
            try
            {
                Marshal.StructureToPtr(info, p, false);
                limited = SetInformationJobObject(_handle, JobObjectExtendedLimitInformation, p, (uint)len);
            }
            finally { Marshal.FreeHGlobal(p); }
            // Without KILL_ON_JOB_CLOSE the job would silently track but never kill the tree — treat it as
            // no job at all, so Assign() returns false and the session log honestly shows "UNBOUND".
            if (!limited) { CloseHandle(_handle); _handle = IntPtr.Zero; }
        }

        // Bind a process (and, via job inheritance, everything it later spawns) to this job. Best assigned
        // right after the process starts so children created afterwards are caught too.
        public bool Assign(IntPtr processHandle)
        {
            return _handle != IntPtr.Zero && AssignProcessToJobObject(_handle, processHandle);
        }

        public void Dispose()
        {
            if (_handle != IntPtr.Zero) { CloseHandle(_handle); _handle = IntPtr.Zero; }  // last handle closing kills the tree
        }

        // ── P/Invoke (kernel32) ───────────────────────────────────────────────────
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string lpName);
        [DllImport("kernel32.dll")]
        private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);
        [DllImport("kernel32.dll")]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr hObject);

        private const int JobObjectExtendedLimitInformation = 9;
        private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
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
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
            public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }
    }
}
