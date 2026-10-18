using System;
using System.Diagnostics;
using Microsoft.Win32;
using static Kahya.Core.Lang;

namespace Kahya.Core
{
    /// <summary>
    /// Kahya'nın kendi sağ tık menüsü: Gezgin'de dosya/klasörlere "Kahya ›" alt menüsü. Yalnızca bu kullanıcı için (HKCU),
    /// isteyen açar. Windows 11'de "Daha fazla seçenek göster" altında görünür.
    /// </summary>
    public static class ShellEntries
    {
        const string Classes = @"Software\Classes\";
        const string Root = "Kahya";

        static (string type, (string id, string text, string arg)[] items)[] Menus => new[]
        {
            ("Directory", new[]
            {
                ("1size", T("Boyutunu göster"), "--shell-size"),
                ("2dups", T("Kopyaları bul"), "--dups"),
                ("3backup", T("Bu klasörü yedekle"), "--shell-backup"),
                ("4lock", T("Hangi program kullanıyor?"), "--shell-lock"),
                ("5delete", T("Kalıcı sil"), "--shell-delete"),
            }),
            ("*", new[]
            {
                ("4lock", T("Hangi program kullanıyor?"), "--shell-lock"),
                ("5delete", T("Kalıcı sil"), "--shell-delete"),
            }),
            (@"SystemFileAssociations\.dmp", new[]
            {
                ("0dmp", T("Döküm dosyasını oku"), "--dmp"),
            }),
        };

        public static bool Installed
        {
            get
            {
                try { using (var k = Registry.CurrentUser.OpenSubKey(Classes + @"Directory\shell\" + Root)) return k != null; }
                catch { return false; }
            }
        }

        public static void Install()
        {
            var exe = Process.GetCurrentProcess().MainModule.FileName;
            foreach (var (type, items) in Menus)
            {
                using (var menu = Registry.CurrentUser.CreateSubKey(Classes + type + @"\shell\" + Root))
                {
                    menu.SetValue("MUIVerb", "Kahya");
                    menu.SetValue("Icon", exe + ",0");
                    menu.SetValue("SubCommands", "");
                    menu.SetValue("MultiSelectModel", "Single"); // birden çok öğe seçiliyken görünmez
                    foreach (var (id, text, arg) in items)
                        using (var item = menu.CreateSubKey(@"shell\" + id))
                        {
                            item.SetValue("MUIVerb", text);
                            using (var cmd = item.CreateSubKey("command"))
                                cmd.SetValue("", $"\"{exe}\" {arg} \"%1\"");
                        }
                }
            }
        }

        public static void Uninstall()
        {
            foreach (var (type, _) in Menus)
                try { Registry.CurrentUser.DeleteSubKeyTree(Classes + type + @"\shell\" + Root, false); } catch { }
        }

        /// <summary>Kahya taşındıysa komutlardaki yolu günceller (açılışta çağrılır).</summary>
        public static void Refresh()
        {
            if (!Installed) return;
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(Classes + @"Directory\shell\" + Root + @"\shell\1size\command"))
                {
                    var cmd = k?.GetValue("") as string ?? "";
                    if (cmd.Contains(Process.GetCurrentProcess().MainModule.FileName)) return;
                }
                Install();
            }
            catch { }
        }
    }
}
