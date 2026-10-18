using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using static Kahya.Core.Lang;

namespace Kahya.Core
{
    /// <summary>Gezgin'in sağ tık menüsündeki bir satır: klasik komut (shell) ya da kabuk eklentisi (shellex).</summary>
    public sealed class ContextEntry : INotifyPropertyChanged
    {
        /// <summary>verb | handler</summary>
        public string Kind { get; set; }
        public string Name { get; set; }
        public string Program { get; set; }
        /// <summary>Dosyalarda, klasörlerde… (okunur metin).</summary>
        public string Where { get; set; }
        public bool Orphan { get; set; }
        public bool ShiftOnly { get; set; }
        public string Tooltip { get; set; }

        internal List<string> Keys = new List<string>();   // verb: HKCR altındaki yollar (ör. "*\shell\tailscale")
        internal string Clsid;                              // handler

        bool _enabled;
        public bool IsEnabled
        {
            get => _enabled;
            set { if (_enabled != value) { _enabled = value; Notify(nameof(IsEnabled)); } }
        }

        public string Details => string.Join(" · ", new[]
        {
            Where,
            ShiftOnly ? T("Shift ile görünür") : null,
            Orphan ? "⚠ " + T("programı kaldırılmış, artık işe yaramıyor") : null,
        }.Where(x => !string.IsNullOrEmpty(x)));
        public string Group => Program ?? T("Diğer");

        public event PropertyChangedEventHandler PropertyChanged;
        void Notify(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    /// <summary>
    /// Sağ tık menüsü yöneticisi. Klasik komutlar "LegacyDisable" değeriyle, kabuk eklentileri "Shell Extensions\Blocked"
    /// listesiyle kapatılır: hiçbir şey silinmez, açınca aynen geri gelir (ShellExView ve benzerleri de böyle yapar).
    /// Windows'un kendi öğeleri (System32'deki eklentiler, cmd/PowerShell gibi komutlar) listelenmez.
    /// </summary>
    public static class ContextMenu
    {
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        static extern int SHLoadIndirectString(string source, StringBuilder buffer, int size, IntPtr reserved);

        const string BlockedKey = @"Software\Microsoft\Windows\CurrentVersion\Shell Extensions\Blocked";

        static readonly (string key, string where)[] Places =
        {
            ("*", "dosyalarda"), ("AllFilesystemObjects", "dosya ve klasörlerde"), ("Directory", "klasörlerde"),
            ("Folder", "klasörlerde"), ("Directory\\Background", "klasör boşluğunda ve masaüstünde"),
            ("Drive", "sürücülerde"), ("DesktopBackground", "masaüstünde"),
        };

        static readonly HashSet<string> BuiltInVerbs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "open", "opennewwindow", "opennewprocess", "opennewtab", "explore", "find", "cmd", "powershell", "runas", "print",
            "printto", "edit", "pintohome", "pintohomefile", "removeproperties", "updateencryptionsettings",
            "updateencryptionsettingswork", "pintostartscreen", "properties", "change-passphrase", "encrypt-bde", "encrypt-bde-elev",
            "manage-bde", "resume-bde", "resume-bde-elev", "unlock-bde", "format", "eject", "share", "anycode", "wsl", "display",
            "personalize", "ms-settings", "dokey", "burn",
        };

        public static List<ContextEntry> Load()
        {
            var blocked = BlockedSet();
            var verbs = new Dictionary<string, ContextEntry>(StringComparer.OrdinalIgnoreCase);
            var handlers = new Dictionary<string, ContextEntry>(StringComparer.OrdinalIgnoreCase);

            foreach (var (place, where) in Places)
            {
                // Klasik komutlar
                try
                {
                    using (var shell = Registry.ClassesRoot.OpenSubKey(place + @"\shell"))
                        foreach (var verb in shell?.GetSubKeyNames() ?? new string[0])
                        {
                            if (BuiltInVerbs.Contains(verb) || verb == "Kahya" || verb.StartsWith(".") || verb.Equals("EditStickers", StringComparison.OrdinalIgnoreCase)) continue;
                            using (var k = shell.OpenSubKey(verb))
                            {
                                if (k == null || k.GetValue("ProgrammaticAccessOnly") != null) continue;
                                var command = (k.OpenSubKey("command")?.GetValue("") as string) ?? "";
                                var exe = ExeOf(command);
                                // Komutu olmayanlar (ExplorerCommandHandler) programlarını simgeden ya da eklenti DLL'inden ele verir.
                                if (string.IsNullOrEmpty(exe)) exe = ExeOf(k.GetValue("Icon") as string);
                                if (string.IsNullOrEmpty(exe) && k.GetValue("ExplorerCommandHandler") is string ech) exe = DllOf(ech.Trim());
                                if (IsWindowsFile(exe)) continue; // Windows'un kendi komutları
                                var name = Clean(Resolve(k.GetValue("MUIVerb") as string) ?? Resolve(k.GetValue("") as string) ?? verb);
                                var id = verb + "|" + name;
                                if (!verbs.TryGetValue(id, out var e))
                                {
                                    verbs[id] = e = new ContextEntry
                                    {
                                        Kind = "verb", Name = name, Program = ProgramOf(exe),
                                        Orphan = exe != null && Path.IsPathRooted(exe) && !File.Exists(exe),
                                        ShiftOnly = k.GetValue("Extended") != null,
                                        IsEnabled = k.GetValue("LegacyDisable") == null,
                                        Tooltip = command,
                                    };
                                }
                                e.Keys.Add(place + @"\shell\" + verb);
                                AddWhere(e, T(where));
                            }
                        }
                }
                catch { }

                // Kabuk eklentileri
                try
                {
                    using (var ext = Registry.ClassesRoot.OpenSubKey(place + @"\shellex\ContextMenuHandlers"))
                        foreach (var hname in ext?.GetSubKeyNames() ?? new string[0])
                        {
                            using (var k = ext.OpenSubKey(hname))
                            {
                                var clsid = (k?.GetValue("") as string)?.Trim();
                                if (string.IsNullOrEmpty(clsid) || !clsid.StartsWith("{")) clsid = hname.StartsWith("{") ? hname : null;
                                if (clsid == null) continue;
                                var dll = DllOf(clsid);
                                if (IsWindowsFile(dll)) continue; // Windows'un kendi eklentileri
                                if (!handlers.TryGetValue(clsid, out var e))
                                {
                                    var clsName = (Registry.ClassesRoot.OpenSubKey(@"CLSID\" + clsid)?.GetValue("") as string)?.Trim();
                                    var program = ProgramOf(dll);
                                    if (clsid.Equals("{09A47860-11B0-4DA5-AFA5-26D86198A780}", StringComparison.OrdinalIgnoreCase))
                                    { clsName = T("Microsoft Defender ile tara"); program = "Microsoft Defender"; }
                                    if (string.IsNullOrEmpty(clsName) || clsName.StartsWith("{")) clsName = (program ?? hname) + " " + T("eklentisi");
                                    handlers[clsid] = e = new ContextEntry
                                    {
                                        Kind = "handler", Clsid = clsid,
                                        Name = Clean(!string.IsNullOrEmpty(clsName) ? clsName : hname),
                                        Program = program ?? Clean(hname),
                                        Orphan = dll == null || !File.Exists(dll),
                                        IsEnabled = !blocked.Contains(clsid),
                                        Tooltip = dll ?? clsid,
                                    };
                                }
                                AddWhere(e, T(where));
                            }
                        }
                }
                catch { }
            }

            return verbs.Values.Concat(handlers.Values)
                .OrderBy(e => e.Group, StringComparer.CurrentCultureIgnoreCase).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        static void AddWhere(ContextEntry e, string where)
        {
            var parts = (e.Where ?? "").Split(new[] { ", " }, StringSplitOptions.RemoveEmptyEntries).ToList();
            if (!parts.Contains(where)) parts.Add(where);
            e.Where = string.Join(", ", parts);
        }

        /// <summary>Satırı açar ya da kapatır. Hiçbir şey silinmez.</summary>
        public static void SetEnabled(ContextEntry e, bool enabled)
        {
            if (e.Kind == "verb")
            {
                foreach (var path in e.Keys)
                    using (var k = OpenWritable(path))
                    {
                        if (k == null) continue;
                        if (enabled) k.DeleteValue("LegacyDisable", false);
                        else k.SetValue("LegacyDisable", "", RegistryValueKind.String);
                    }
            }
            else
            {
                foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
                {
                    try
                    {
                        using (var k = root.CreateSubKey(BlockedKey))
                        {
                            if (enabled) k.DeleteValue(e.Clsid, false);
                            else k.SetValue(e.Clsid, e.Name ?? "", RegistryValueKind.String);
                        }
                        if (!enabled) break; // kapatmak için biri yeter; açarken ikisinden de sil
                    }
                    catch (UnauthorizedAccessException) when (root == Registry.LocalMachine) { } // yönetici değil: HKCU'ya yaz
                }
            }
            e.IsEnabled = enabled;
        }

        /// <summary>Geri alma jetonundan: klasik komut yolları ya da eklenti CLSID'i.</summary>
        public static void SetEnabled(string kind, string target, string name, bool enabled)
        {
            var e = new ContextEntry { Kind = kind, Name = name, Clsid = kind == "handler" ? target : null };
            if (kind == "verb") e.Keys.AddRange(target.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries));
            SetEnabled(e, enabled);
        }

        public static string Target(ContextEntry e) => e.Kind == "verb" ? string.Join(";", e.Keys) : e.Clsid;

        /// <summary>Komutun asıl yazıldığı yer: bu kullanıcının sınıfları varsa orası, yoksa bilgisayarınki.</summary>
        static RegistryKey OpenWritable(string path)
        {
            var user = Registry.CurrentUser.OpenSubKey(@"Software\Classes\" + path, true);
            if (user != null) return user;
            try { return Registry.LocalMachine.OpenSubKey(@"Software\Classes\" + path, true); }
            catch (UnauthorizedAccessException) { throw new UnauthorizedAccessException(Elevation.LockedTip); }
        }

        static HashSet<string> BlockedSet()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
                try
                {
                    using (var k = root.OpenSubKey(BlockedKey))
                        foreach (var v in k?.GetValueNames() ?? new string[0]) set.Add(v);
                }
                catch { }
            return set;
        }

        static string DllOf(string clsid)
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                try
                {
                    using (var root = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, view))
                    using (var k = root.OpenSubKey(@"CLSID\" + clsid + @"\InprocServer32"))
                    {
                        var path = k?.GetValue("") as string;
                        if (!string.IsNullOrEmpty(path)) return Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
                    }
                }
                catch { }
            return null;
        }

        static string ExeOf(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return null;
            try { return Environment.ExpandEnvironmentVariables(InstalledApps.SplitCommand(command).exe); } catch { return null; }
        }

        static bool IsWindowsFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            return path.StartsWith(win + @"\System32", StringComparison.OrdinalIgnoreCase) ||
                   path.StartsWith(win + @"\SysWOW64", StringComparison.OrdinalIgnoreCase) ||
                   path.StartsWith(win + @"\explorer.exe", StringComparison.OrdinalIgnoreCase) ||
                   !Path.IsPathRooted(path) && (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || path.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase));
        }

        static string ProgramOf(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                var info = FileVersionInfo.GetVersionInfo(path);
                var name = info.ProductName?.Trim();
                if (string.IsNullOrEmpty(name) || name.Length > 50) name = info.FileDescription?.Trim();
                return string.IsNullOrEmpty(name) ? Path.GetFileNameWithoutExtension(path) : name;
            }
            catch { return null; }
        }

        /// <summary>"@shell32.dll,-8506" gibi dolaylı metinleri çözer.</summary>
        static string Resolve(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            if (!s.StartsWith("@")) return s;
            var sb = new StringBuilder(512);
            return SHLoadIndirectString(s, sb, sb.Capacity, IntPtr.Zero) == 0 ? sb.ToString() : null;
        }

        /// <summary>Menüdeki kısayol işaretini (&amp;) ve gereksiz boşlukları temizler.</summary>
        static string Clean(string s) => (s ?? "").Replace("&&", "\u0001").Replace("&", "").Replace("\u0001", "&").Trim();
    }
}
