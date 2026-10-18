using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Kahya.Core
{
    /// <summary>Bir dosyayı ya da klasörü tutan çalışan program.</summary>
    public sealed class LockingProcess
    {
        public int Pid { get; set; }
        public string Name { get; set; }
        public string ExePath { get; set; }
        public bool IsService { get; set; }
        public bool IsCritical { get; set; }
    }

    /// <summary>Restart Manager ile dosyayı hangi programların kullandığını bulur.</summary>
    public static class FileLocks
    {
        const int MaxFiles = 5000;
        const int Batch = 500;
        const int ErrorMoreData = 234;
        const int RmService = 3, RmCritical = 1000;

        [StructLayout(LayoutKind.Sequential)]
        struct RM_UNIQUE_PROCESS
        {
            public int dwProcessId;
            public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct RM_PROCESS_INFO
        {
            public RM_UNIQUE_PROCESS Process;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strAppName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string strServiceShortName;
            public int ApplicationType;
            public uint AppStatus;
            public uint TSSessionId;
            [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
        }

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, StringBuilder strSessionKey);

        [DllImport("rstrtmgr.dll")]
        static extern int RmEndSession(uint pSessionHandle);

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFilenames,
            uint nApplications, RM_UNIQUE_PROCESS[] rgApplications, uint nServices, string[] rgsServiceNames);

        [DllImport("rstrtmgr.dll")]
        static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo,
            [In, Out] RM_PROCESS_INFO[] rgAffectedApps, ref uint lpdwRebootReasons);

        static readonly HashSet<string> CriticalNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "explorer", "csrss", "winlogon", "wininit", "services", "lsass", "smss", "system", "svchost", "dwm"
        };

        /// <summary>Verilen dosyayı (klasörse içindeki dosyaları) açık tutan programlar.</summary>
        public static List<LockingProcess> Find(string path)
        {
            var result = new Dictionary<int, LockingProcess>();
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return new List<LockingProcess>();
                var files = new List<string>();
                if (Directory.Exists(path)) Collect(path, files);
                else if (File.Exists(path)) files.Add(path);
                if (files.Count == 0) return new List<LockingProcess>();

                for (int i = 0; i < files.Count; i += Batch)
                {
                    int n = Math.Min(Batch, files.Count - i);
                    var chunk = new string[n];
                    files.CopyTo(i, chunk, 0, n);
                    try { QueryBatch(chunk, result); } catch { }
                }
            }
            catch { }
            return new List<LockingProcess>(result.Values);
        }

        static void Collect(string dir, List<string> files)
        {
            var stack = new Stack<string>();
            stack.Push(dir);
            while (stack.Count > 0 && files.Count < MaxFiles)
            {
                string d = stack.Pop();
                try
                {
                    foreach (var f in Directory.GetFiles(d))
                    {
                        if (files.Count >= MaxFiles) break;
                        files.Add(f);
                    }
                    foreach (var sub in Directory.GetDirectories(d)) stack.Push(sub);
                }
                catch { }
            }
        }

        static void QueryBatch(string[] chunk, Dictionary<int, LockingProcess> result)
        {
            uint handle;
            var key = new StringBuilder(33);
            if (RmStartSession(out handle, 0, key) != 0) return;
            try
            {
                if (RmRegisterResources(handle, (uint)chunk.Length, chunk, 0, null, 0, null) != 0) return;

                uint needed = 0, count = 0, reasons = 0;
                int rc = RmGetList(handle, out needed, ref count, null, ref reasons);
                int tries = 0;
                while (rc == ErrorMoreData && tries++ < 5)
                {
                    count = needed + 4;
                    var infos = new RM_PROCESS_INFO[count];
                    rc = RmGetList(handle, out needed, ref count, infos, ref reasons);
                    if (rc == 0)
                    {
                        for (int i = 0; i < count; i++) Add(infos[i], result);
                        return;
                    }
                }
            }
            finally { RmEndSession(handle); }
        }

        static void Add(RM_PROCESS_INFO info, Dictionary<int, LockingProcess> result)
        {
            int pid = info.Process.dwProcessId;
            if (pid <= 0 || result.ContainsKey(pid)) return;
            string procName = null, exe = null;
            try
            {
                using (var p = Process.GetProcessById(pid))
                {
                    procName = p.ProcessName;
                    try { exe = p.MainModule.FileName; } catch { }
                }
            }
            catch { }
            string name = !string.IsNullOrWhiteSpace(info.strAppName) ? info.strAppName : (procName ?? ("PID " + pid));
            result[pid] = new LockingProcess
            {
                Pid = pid,
                Name = name,
                ExePath = exe,
                IsService = info.ApplicationType == RmService,
                IsCritical = info.ApplicationType == RmCritical
                    || (procName != null && CriticalNames.Contains(procName))
            };
        }

        /// <summary>Programları kapatır: önce nazikçe (3 sn), olmazsa zorla. Kapanan sayısını döndürür.</summary>
        public static int Close(IEnumerable<LockingProcess> processes)
        {
            int closed = 0;
            if (processes == null) return 0;
            foreach (var lp in processes)
            {
                if (lp == null || lp.IsCritical || lp.Pid == Process.GetCurrentProcess().Id) continue;
                try
                {
                    using (var p = Process.GetProcessById(lp.Pid))
                    {
                        try { p.CloseMainWindow(); } catch { }
                        if (!p.WaitForExit(3000))
                        {
                            try { p.Kill(); } catch { }
                            p.WaitForExit(3000);
                        }
                        if (p.HasExited) closed++;
                    }
                }
                catch (ArgumentException) { closed++; } // zaten kapanmış
                catch { }
            }
            return closed;
        }
    }
}
