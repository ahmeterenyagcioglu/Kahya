using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Kahya.Core
{
    /// <summary>
    /// Bir klasörün altındakiler, başka yere giden bağlantıların (junction, sembolik bağlantı) içine girmeden.
    /// .NET Framework'ün SearchOption.AllDirectories'i bağlantıları izler: klasörün dışındaki dosyalar da listeye girer,
    /// Belgeler'deki "Müziğim" gibi erişime kapalı eski bağlantılar ise bütün listelemeyi hatayla bitirir.
    /// </summary>
    public sealed class FileTree
    {
        /// <summary>Dosyaların yolları ("\\?\" önekli).</summary>
        public readonly List<string> Files = new List<string>();
        /// <summary>Alt klasörler (bağlantılar hariç), üsttekiler önce.</summary>
        public readonly List<string> Folders = new List<string>();
        /// <summary>İçine girilmeyen bağlantı klasörleri.</summary>
        public readonly List<string> Links = new List<string>();
        /// <summary>Okunamayan klasörler.</summary>
        public readonly List<string> Denied = new List<string>();

        /// <summary>Klasörün kendisi okunamıyorsa hata fırlatır; okunamayan alt klasörler <see cref="Denied"/>'a yazılır.</summary>
        public static FileTree Scan(string folder)
        {
            var tree = new FileTree();
            var root = LongPath.Of(folder);
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                string[] files, subs;
                try
                {
                    files = Directory.GetFiles(dir);
                    subs = Directory.GetDirectories(dir);
                }
                catch (Exception ex) when (dir != root && (ex is IOException || ex is UnauthorizedAccessException))
                {
                    tree.Denied.Add(dir);
                    continue;
                }
                if (dir != root) tree.Folders.Add(dir);
                tree.Files.AddRange(files);
                foreach (var sub in subs.Reverse())
                {
                    if (IsLink(sub)) tree.Links.Add(sub);
                    else stack.Push(sub);
                }
            }
            return tree;
        }

        /// <summary>
        /// Klasör başka bir yere giden bir bağlantı mı. OneDrive'ın "yalnızca çevrimiçi" klasörleri de ReparsePoint işaretlidir
        /// ama bağlantı değildir; ayıran, etiketteki "ad yerine geçer" bitidir. Etiket okunamazsa bağlantı sayılır.
        /// </summary>
        public static bool IsLink(string folder)
        {
            try
            {
                if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0) return false;
            }
            catch { return false; } // okunamıyorsa listelerken zaten "okunamadı" olur
            var handle = FindFirstFileW(LongPath.Of(folder).TrimEnd('\\'), out var data);
            if (handle == new IntPtr(-1)) return true;
            FindClose(handle);
            return (data.dwReserved0 & NameSurrogate) != 0;
        }

        /// <summary>Yol, <paramref name="root"/>'un altındaki bir bağlantı klasörünün içinden mi geçiyor (kökün kendisine bakılmaz).</summary>
        public static bool ThroughLink(string root, string path)
        {
            root = root.TrimEnd('\\');
            for (var dir = Path.GetDirectoryName(path); dir != null && dir.Length > root.Length; dir = Path.GetDirectoryName(dir))
                if (Directory.Exists(LongPath.Of(dir)) && IsLink(LongPath.Of(dir))) return true;
            return false;
        }

        /// <summary>
        /// Dosyayı ya da klasörü kalıcı olarak siler (salt okunur ve gizli olanlar dahil). Bağlantıların yalnız kendisi kaldırılır,
        /// gösterdikleri yere dokunulmaz. Silinemeyen olursa geri kalanı yine silinir, sonunda ilk hata fırlatılır.
        /// </summary>
        public static void Delete(string path)
        {
            Exception first = null;
            Delete(LongPath.Of(path), ref first);
            if (first != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }

        static void Delete(string path, ref Exception first)
        {
            try
            {
                if (!Directory.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                    return;
                }
                if (!IsLink(path))
                    foreach (var child in Directory.GetFileSystemEntries(path))
                        Delete(child, ref first);
                if (first != null && !IsLink(path) && Directory.EnumerateFileSystemEntries(path).Any()) return; // içinde silinemeyen kaldı
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
                Directory.Delete(path, false);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { first = first ?? ex; }
        }

        const uint NameSurrogate = 0x20000000;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct WIN32_FIND_DATAW
        {
            public uint dwFileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime, ftLastAccessTime, ftLastWriteTime;
            public uint nFileSizeHigh, nFileSizeLow, dwReserved0, dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternateFileName;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr FindFirstFileW(string lpFileName, out WIN32_FIND_DATAW lpFindFileData);

        [DllImport("kernel32.dll")]
        static extern bool FindClose(IntPtr hFindFile);
    }
}
