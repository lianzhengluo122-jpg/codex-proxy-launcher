using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace CodexProxy
{
    // Query ownership, never terminate a process just because it uses the port.
    internal static class PortTable
    {
        [DllImport("iphlpapi.dll")]
        static extern uint GetExtendedTcpTable(IntPtr buffer, ref int length, bool ordered, int family, int type, uint reserved);
        [DllImport("iphlpapi.dll")]
        static extern uint GetExtendedUdpTable(IntPtr buffer, ref int length, bool ordered, int family, int type, uint reserved);

        // MIB_TCPROW_OWNER_PID (LISTENER) and MIB_UDPROW_OWNER_PID, AF_INET.
        internal static int Owner(bool tcp, bool exactLoopback)
        {
            int size = 16384;
            for (int i = 0; i < 5; i++)
            {
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    uint e = tcp ? GetExtendedTcpTable(buf, ref size, false, 2, 3, 0)
                                 : GetExtendedUdpTable(buf, ref size, false, 2, 1, 0);
                    if (e == 122) continue;
                    if (e != 0) throw new Win32Exception((int)e);
                    int rows = Marshal.ReadInt32(buf);
                    for (int r = 0; r < rows; r++)
                    {
                        int p = 4 + r * (tcp ? 24 : 12) + (tcp ? 4 : 0);
                        int ip = Marshal.ReadInt32(buf, p);
                        if (ip != 0x0100007f && (exactLoopback || ip != 0)) continue;
                        int port = 256 * Marshal.ReadByte(buf, p + 4) + Marshal.ReadByte(buf, p + 5);
                        if (port == Engine.Port)
                            return Marshal.ReadInt32(buf, p + (tcp ? 16 : 8));
                    }
                    return -1;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            throw new InvalidOperationException("端口表正在变化，请重试。");
        }

        internal static void RequireFree()
        {
            foreach (bool tcp in new bool[] { true, false })
            {
                int pid = Owner(tcp, false);
                if (pid == -1) continue;
                string name = "其他进程";
                try { using (Process p = Process.GetProcessById(pid)) name = p.ProcessName; } catch {}
                throw new InvalidOperationException(String.Format(
                    "{0} 端口 17897 已被 {1}（PID {2}）占用。请自行检查该程序后重试。启动器未关闭它。", tcp ? "TCP" : "UDP", name, pid));
            }
        }

        // Only count active local TCP connections whose remote endpoint is the proxy.
        // No web addresses, request data or process arguments are logged.
        internal static int CountLocalClients() { return InspectClients(0); }
        internal static string ClientPath(int localPort)
        {
            int pid = InspectClients(localPort);
            if (pid<=0) return "";
            try { using (Process p=Process.GetProcessById(pid)) return p.MainModule.FileName; }
            catch { return ""; }
        }
        static int InspectClients(int localPort)
        {
            int size = 65536;
            for (int attempt=0; attempt<4; attempt++)
            {
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    uint e = GetExtendedTcpTable(buf,ref size,false,2,4,0);
                    if (e==122) continue;
                    if (e!=0) return -1;
                    int count=0, n=Marshal.ReadInt32(buf);
                    for(int i=0;i<n;i++)
                    {
                        int p=4+i*24;
                        if (Marshal.ReadInt32(buf,p)!=5 || Marshal.ReadInt32(buf,p+12)!=0x0100007f) continue;
                        if (Marshal.ReadByte(buf,p+16)*256 + Marshal.ReadByte(buf,p+17)!=Engine.Port) continue;
                        if (localPort>0 && Marshal.ReadByte(buf,p+8)*256 + Marshal.ReadByte(buf,p+9)==localPort)
                            return Marshal.ReadInt32(buf,p+20);
                        count++;
                    }
                    return localPort==0 ? count : -1;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            return -1;
        }
    }

    // Start only our own core in a suspended state, then bind it to a private
    // job before the first instruction runs. The OS closes it on launcher crash.
    internal sealed class CoreJob : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Limits
        {
            public long PerProcess, PerJob;
            public uint Flags;
            public UIntPtr Min, Max;
            public uint Active;
            public UIntPtr Affinity;
            public uint Priority, Scheduling;
            public ulong R1, R2, R3, R4, R5, R6;
            public UIntPtr PMem, JMem, PeakP, PeakJ;
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct StartInfo
        {
            public int Size;
            public IntPtr Reserved, Desktop, Title;
            public uint X,Y,XS,YS,XC,YC,Fill,Flags;
            public ushort Show, ReservedSize;
            public IntPtr Reserved2, Input, Output, Error;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct ProcessInfo { public IntPtr Process, Thread; public int Pid, Tid; }
        [StructLayout(LayoutKind.Sequential)]
        struct Security { public int Size; public IntPtr Descriptor; public int Inherit; }
        [DllImport("kernel32.dll",SetLastError=true)]
        static extern bool CreatePipe(out IntPtr read,out IntPtr write,ref Security sa,uint size);
        [DllImport("kernel32.dll",SetLastError=true)]
        static extern bool SetHandleInformation(IntPtr h,uint mask,uint flags);
        [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode)]
        static extern IntPtr CreateFile(string name,uint access,uint share,ref Security sa,uint disposition,uint flags,IntPtr template);

        [DllImport("kernel32.dll", SetLastError=true, CharSet=CharSet.Unicode)]
        static extern IntPtr CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll", SetLastError=true)]
        static extern bool SetInformationJobObject(IntPtr job, int info, ref Limits limits, int length);
        [DllImport("kernel32.dll", SetLastError=true)]
        static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll", SetLastError=true, CharSet=CharSet.Unicode)]
        static extern bool CreateProcess(string app, StringBuilder cmd, IntPtr ps, IntPtr ts, bool inherit,
            uint flags, IntPtr env, string cwd, ref StartInfo si, out ProcessInfo pi);
        [DllImport("kernel32.dll", SetLastError=true)]
        static extern uint ResumeThread(IntPtr thread);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr h, uint code);
        [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, uint timeout);
        IntPtr job, process;
        Task pump;
        internal readonly int Pid;
        internal bool Alive { get { return process != IntPtr.Zero && WaitForSingleObject(process, 0) == 258; } }

        internal CoreJob(string exe, string args, string dir, Action<string> onLine)
        {
            job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) throw new Win32Exception();
            try
            {
                Limits limits = new Limits { Flags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                if (!SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf(typeof(Limits)))) throw new Win32Exception();
                ProcessInfo pi;
                var line = new StringBuilder("\"" + exe + "\" " + args);
                Security sa = new Security { Size = Marshal.SizeOf(typeof(Security)), Inherit = 1 };
                IntPtr read,write;
                if (!CreatePipe(out read, out write, ref sa, 65536)) throw new Win32Exception();
                SafeFileHandle reader = new SafeFileHandle(read,true);
                using (var writer = new SafeFileHandle(write,true))
                using (var input = new SafeFileHandle(CreateFile("NUL",0x80000000,3,ref sa,3,0,IntPtr.Zero),true))
                {
                    try
                    {
                        if (input.IsInvalid || !SetHandleInformation(read,1,0)) throw new Win32Exception();
                        StartInfo si = new StartInfo { Size = Marshal.SizeOf(typeof(StartInfo)), Flags=0x100,
                            Input=input.DangerousGetHandle(), Output=write, Error=write };
                        if (!CreateProcess(exe, line, IntPtr.Zero, IntPtr.Zero, true,
                                0x08000004, IntPtr.Zero, dir, ref si, out pi)) throw new Win32Exception();
                    }
                    catch { reader.Dispose(); throw; }
                }
                process = pi.Process;
                Pid = pi.Pid;
                try
                {
                    if (!AssignProcessToJobObject(job, process)) throw new Win32Exception();
                    pump = Task.Factory.StartNew(delegate {
                        try
                        {
                            using (var fs = new FileStream(reader,FileAccess.Read,8192,false))
                            using (var sr = new StreamReader(fs,Encoding.UTF8))
                            {
                                string msg;
                                while ((msg=sr.ReadLine()) != null) onLine(msg);
                            }
                        }
                        catch (IOException) { Engine.Log("内核日志管道已关闭。"); }
                    },TaskCreationOptions.LongRunning);
                    if (ResumeThread(pi.Thread) == 0xffffffff) throw new Win32Exception();
                }
                catch { if (pump==null) reader.Dispose(); TerminateProcess(process, 1); throw; }
                finally { CloseHandle(pi.Thread); }
            }
            catch { Dispose(); throw; }
        }
        public void Dispose()
        {
            if (job != IntPtr.Zero) { CloseHandle(job); job = IntPtr.Zero; }
            if (process != IntPtr.Zero)
            {
                WaitForSingleObject(process, 2500);
                CloseHandle(process);
                process = IntPtr.Zero;
            }
            if (pump != null) { try { pump.Wait(750); } catch {} pump=null; }
        }
    }
}
