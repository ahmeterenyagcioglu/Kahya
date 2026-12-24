using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Kahya.Core;
using Xunit;

namespace Kahya.Tests
{
    // Her test, gerçek bir bilgisayarda yakalanmış bir hatanın tekrarıdır; düzeltme bozulursa test kırılır.

    public class BackupManifestTests
    {
        static BackupManifest Parse(string text) => BackupManifest.Parse(text.Replace("\r", "").Split('\n'), null);

        [Fact] // 1.8.1: iki ağ kartı '|' ile yazılıyordu, yol kontrolü hata fırlatıp yedeği okunmaz yapıyordu.
        public void Several_network_drivers_do_not_break_the_backup()
        {
            var m = Parse("[Kahya]\nComputer=PC\n[Contents]\nDrivers=suruculer\n" +
                          "NetworkDrivers=NET - Killer E2600 - 10.43|NET - MediaTek Wi-Fi 6 MT7921 - 3.4\n[Folders]\nDesktop=klasorler\\Masaüstü\n");
            Assert.Equal(2, m.NetworkDrivers.Count);
            Assert.Equal("suruculer", m.Drivers);
            Assert.Equal("klasorler\\Masaüstü", m.Folders["Desktop"]);
        }

        [Theory] // Yedekten dışarı yazan yollar kabul edilmez.
        [InlineData("..\\..\\Windows")]
        [InlineData("C:\\Windows")]
        [InlineData("bozuk|yol")]
        public void Unsafe_paths_are_ignored(string path)
        {
            var m = Parse("[Kahya]\nComputer=PC\n[Folders]\nDesktop=" + path + "\n");
            Assert.False(m.Folders.ContainsKey("Desktop"));
        }
    }

    public class SplitCommandTests
    {
        [Theory] // 1.7.0: tırnaksız, içinde .exe geçen komutlar yanlış bölünüp kaldırıcı hiç başlamıyordu.
        [InlineData("cmd /c del /q \"C:\\Program Files\\X\\a.exe\" & reg delete HKLM\\X /f", "cmd")]
        [InlineData("RunDll32 C:\\PROGRA~2\\COMMON~1\\INSTAL~1\\PROFES~1\\RunTime\\Ctor.dll,LaunchSetup \"C:\\x\\setup.exe\" -l0x9", "RunDll32")]
        [InlineData("MsiExec.exe /X{1234}", "MsiExec.exe")]
        [InlineData("\"C:\\Program Files\\App\\uninst.exe\" /S", "C:\\Program Files\\App\\uninst.exe")]
        public void Finds_the_program(string command, string exe)
        {
            Assert.Equal(exe, InstalledApps.SplitCommand(command).exe);
        }
    }

    public class ComponentStoreTests
    {
        [Fact] // 1.7.0: hiç temizlik yapılmamış sistemde "Date of Last Cleanup :" boş kalınca özet açılmıyordu.
        public void Empty_last_cleanup_date_is_read()
        {
            var lines = new[]
            {
                "Component Store (WinSxS) information:", "",
                "Windows Explorer Reported Size of Component Store : 7.44 GB",
                "Actual Size of Component Store : 7.44 GB",
                "    Shared with Windows : 0 bytes",
                "    Backups and Disabled Features : 7.37 GB",
                "    Cache and Temporary Data : 65.32 MB",
                "Date of Last Cleanup :",
                "Number of Reclaimable Packages : 0",
                "Component Store Cleanup Recommended : Yes",
            };
            var s = ComponentStore.Parse(lines);
            Assert.NotNull(s);
            Assert.Equal("7.37 GB", s.Backups);
            Assert.True(s.CleanupRecommended);
        }
    }

    public class NetworkTests
    {
        [Fact] // 1.8.0: kayıt defteri değerinin sonundaki dolgu yüzünden Cloudflare tanınmıyordu.
        public void Padded_registry_value_is_parsed()
        {
            var servers = NetworkTools.ParseServers("1.1.1.1,1.0.0.1          \0\0");
            Assert.Equal(new[] { "1.1.1.1", "1.0.0.1" }, servers);
        }

        [Fact]
        public void Cloudflare_is_recognized()
        {
            var match = NetworkTools.Match(new[] { ("Ethernet", NetworkTools.ParseServers("1.1.1.1 1.0.0.1")) }.ToList());
            Assert.Equal("cloudflare", match?.Id);
        }

        [Fact]
        public void Hosts_comments_are_not_counted()
        {
            Assert.Equal(1, NetworkTools.ActiveEntries(NetworkTools.DefaultHosts + "\n0.0.0.0 reklam.example\n"));
            Assert.Equal(0, NetworkTools.ActiveEntries(NetworkTools.DefaultHosts));
        }

        [Theory]
        [InlineData(unchecked((int)0x80072EE6), true)]  // WinINet: sunucuya ulaşılamıyor
        [InlineData(unchecked((int)0x8024402C), true)]  // Windows Update ağ hatası
        [InlineData(unchecked((int)0x80070005), false)] // erişim reddedildi: ağ değil
        public void Network_error_codes(int hresult, bool network)
        {
            Assert.Equal(network, Format.IsNetworkCode(hresult));
        }
    }

    public class InstalledNameTests
    {
        [Theory] // 1.8.1: winget'in eşleştiremediği Brave ve Zoom "kurulu" görünmüyordu.
        [InlineData("Brave", "Brave", true)]
        [InlineData("Zoom Workplace", "Zoom", true)]
        [InlineData("Microsoft Teams Meeting Add-in for Microsoft Office", "Microsoft Teams", false)]
        [InlineData("Steamworks Common Redistributables", "Steam", false)]
        [InlineData("Java 8 Update 431", "Java 8 (JRE)", true)]
        public void Matches(string installed, string catalog, bool expected)
        {
            Assert.Equal(expected, AppCatalog.NameMatches(installed, catalog));
        }
    }

    public class ArchiveTests : IDisposable
    {
        readonly string _dir = Path.Combine(Path.GetTempPath(), "kahya-test-" + Guid.NewGuid().ToString("N"));
        readonly CleanContext _ctx = new CleanContext(_ => { }, default);

        public void Dispose() => FormatBackup.ForceDelete(_dir);

        [Fact] // 1.7.1: gizli/salt okunur öznitelikleri ve boş klasörler yedekten geri gelmiyordu.
        public void Attributes_and_empty_folders_survive()
        {
            var src = Path.Combine(_dir, "src");
            Directory.CreateDirectory(Path.Combine(src, "a", "bos"));
            File.WriteAllText(Path.Combine(src, "a", "gizli.txt"), "g");
            File.SetAttributes(Path.Combine(src, "a", "gizli.txt"), FileAttributes.Hidden);
            var zip = Path.Combine(_dir, "y.zip");

            Assert.Empty(BackupArchive.Create(src, zip, _ctx));
            Assert.Empty(BackupArchive.Verify(zip, src, _ctx));
            BackupArchive.ExtractPart(zip, "a", Path.Combine(_dir, "out"), _ctx);

            Assert.True(Directory.Exists(Path.Combine(_dir, "out", "a", "bos")));
            Assert.True(File.GetAttributes(Path.Combine(_dir, "out", "a", "gizli.txt")).HasFlag(FileAttributes.Hidden));
        }

        [Fact] // Tek dosya geri alma: var olanın üzerine yazmaz, " (2)" ekler.
        public void Extract_item_does_not_overwrite()
        {
            var src = Path.Combine(_dir, "src");
            Directory.CreateDirectory(src);
            File.WriteAllText(Path.Combine(src, "rapor.txt"), "yedek");
            var zip = Path.Combine(_dir, "y.zip");
            BackupArchive.Create(src, zip, _ctx);
            var dest = Path.Combine(_dir, "dest");
            Directory.CreateDirectory(dest);
            File.WriteAllText(Path.Combine(dest, "rapor.txt"), "yeni");

            BackupArchive.ExtractItem(zip, "rapor.txt", dest, _ctx);

            Assert.Equal("yeni", File.ReadAllText(Path.Combine(dest, "rapor.txt")));
            Assert.Equal("yedek", File.ReadAllText(Path.Combine(dest, "rapor (2).txt")));
        }

        [Fact] // Arşivden dışarı yazmaya çalışan girdi ("../") atlanır.
        public void Zip_slip_is_blocked()
        {
            Directory.CreateDirectory(_dir);
            var zip = Path.Combine(_dir, "kotu.zip");
            using (var z = ZipFile.Open(zip, ZipArchiveMode.Create))
                using (var w = new StreamWriter(z.CreateEntry("a/../../kacak.txt").Open())) w.Write("x");
            BackupArchive.ExtractPart(zip, "a", Path.Combine(_dir, "out"), _ctx);
            Assert.False(File.Exists(Path.Combine(_dir, "kacak.txt")));
        }
    }
}

namespace Kahya.Tests
{
    public class QrTests
    {
        [Fact] // Standart örnek: "HELLO WORLD", sürüm 1-M veri kod sözcükleri → bilinen 10 düzeltme sözcüğü.
        public void Reed_solomon_matches_known_vector()
        {
            var data = new byte[] { 32, 91, 11, 120, 209, 114, 220, 77, 67, 64, 236, 17, 236, 17, 236, 17 };
            var ecc = QrCode.RsRemainder(data, QrCode.RsDivisorFor(10));
            Assert.Equal(new byte[] { 196, 35, 39, 119, 235, 215, 231, 226, 93, 23 }, ecc);
        }

        [Theory] // Standart tablo: M seviyesi, maske 0-7.
        [InlineData(0, 0x5412)] [InlineData(1, 0x5125)] [InlineData(2, 0x5E7C)] [InlineData(3, 0x5B4B)]
        [InlineData(4, 0x45F9)] [InlineData(5, 0x40CE)] [InlineData(6, 0x4F97)] [InlineData(7, 0x4AA0)]
        public void Format_bits_match_table(int mask, int expected)
        {
            Assert.Equal(expected, QrCode.FormatBits(mask));
        }

        [Theory]
        [InlineData("WIFI:T:WPA;S:Ev;P:12345678;;", 29)] // 28 bayt: sürüm 3-M (en fazla 42)
        [InlineData(@"WIFI:T:WPA;S:TurkTelekom_TP9CA4_2.4GHz;P:çok\;uzun\;şifre-1234567890;;", 37)] // 72 bayt: sürüm 5-M (en fazla 84)
        public void Picks_smallest_version(string text, int size)
        {
            Assert.Equal(size, QrCode.Encode(text).Size);
        }

        [Fact]
        public void Wifi_text_escapes_special_characters()
        {
            Assert.Equal(@"WIFI:T:WPA;S:a\;b;P:p\:q;;", QrCode.WifiText("a;b", "p:q"));
            Assert.Equal("WIFI:T:nopass;S:Misafir;;", QrCode.WifiText("Misafir", null));
        }
    }
}

namespace Kahya.Tests
{
    public class DownloadsTests : IDisposable
    {
        readonly string _dir = Path.Combine(Path.GetTempPath(), "kahya-dl-" + Guid.NewGuid().ToString("N"));
        public void Dispose() => FormatBackup.ForceDelete(_dir);

        string Old(string name, int daysAgo)
        {
            var p = Path.Combine(_dir, name);
            File.WriteAllText(p, "x");
            var t = DateTime.Now.AddDays(-daysAgo);
            File.SetCreationTime(p, t);
            File.SetLastWriteTime(p, t);
            return p;
        }

        [Fact]
        public void Only_old_items_and_installers_preselected()
        {
            Directory.CreateDirectory(_dir);
            Old("setup.exe", 200);
            Old("arsiv.zip", 200);
            Old("fatura.pdf", 200);
            Old("yeni.exe", 2);
            Old("yarim.crdownload", 200);

            var found = DownloadsFinder.Find(_dir, 90);

            Assert.Equal(new[] { "arsiv.zip", "fatura.pdf", "setup.exe" }, found.Select(f => f.Name).OrderBy(n => n));
            Assert.True(found.Single(f => f.Name == "setup.exe").IsChecked);
            Assert.True(found.Single(f => f.Name == "arsiv.zip").IsChecked);
            Assert.False(found.Single(f => f.Name == "fatura.pdf").IsChecked); // belge: kullanıcı seçmeli
        }

        [Fact] // İçinde yakında değişmiş dosya olan klasör "eski" sayılmaz.
        public void Folder_age_is_its_newest_file()
        {
            Directory.CreateDirectory(Path.Combine(_dir, "proje"));
            var oldDir = Path.Combine(_dir, "proje");
            Directory.SetCreationTime(oldDir, DateTime.Now.AddDays(-300));
            File.WriteAllText(Path.Combine(oldDir, "taze.txt"), "x");
            Assert.Empty(DownloadsFinder.Find(_dir, 90));
        }
    }
}

namespace Kahya.Tests
{
    public class RestorePointTests
    {
        [Theory] // 1.8.5: geri yükleme noktası hatası İngilizce ham metin olarak çıkıyordu.
        [InlineData("This command cannot be run due to the following error: the service cannot be started because it is disabled or does not have enabled devices associated with it.", "Gölge Kopya")]
        [InlineData("The restore point could not be created because System Restore is turned off.", "Sistem Koruması")]
        public void English_errors_are_translated(string message, string expected)
        {
            Assert.Contains(expected, RestorePoint.Friendly(message));
        }
    }
}

namespace Kahya.Tests
{
    public class StoreAppTests
    {
        [Theory] // 1.9.3: Store'dan kurulan Spotify "kurulu değil" görünüyordu.
        [InlineData("SpotifyAB.SpotifyMusic", "Spotify", true)]
        [InlineData("5319275A.WhatsAppDesktop", "WhatsApp", true)]
        [InlineData("Microsoft.WindowsTerminal", "Windows Terminal", true)]
        [InlineData("Microsoft.WindowsNotepad", "Notepad++", false)]
        [InlineData("Microsoft.WindowsStore", "Steam", false)]
        public void Matches(string package, string catalog, bool expected)
        {
            Assert.Equal(expected, AppCatalog.StoreMatches(package, catalog));
        }
    }

    public class ReinstallTests
    {
        [Theory] // Audacity "farklı kurulum türü" yüzünden güncellenemiyordu; Edge kendini günceller.
        [InlineData("Audacity.Audacity", "A newer version was found, but the install technology is different from the current version installed.", true)]
        [InlineData("Microsoft.Edge", "A newer version was found, but the install technology is different from the current version installed.", false)]
        [InlineData("Audacity.Audacity", "Installer failed with exit code: 1603", false)]
        [InlineData("Audacity.Audacity", null, false)]
        public void Needs(string id, string output, bool expected)
        {
            Assert.Equal(expected, Winget.NeedsReinstall(new UpgradePackage { Id = id, Output = output }));
        }
    }

    public class StartupImpactTests
    {
        const string Xml = @"<?xml version=""1.0""?>
<StartupData Version=""1"">
  <Process Name=""C:\Users\a\AppData\Roaming\Spotify\Spotify.exe"" PID=""4120"">
    <StartTime>2026-10-17T09:00:01Z</StartTime>
    <DiskUsage Unit=""bytes"">5242880</DiskUsage>
    <CpuUsage Unit=""ms"">1500</CpuUsage>
  </Process>
  <Process Name=""C:\Users\a\AppData\Roaming\Spotify\Spotify.exe"" PID=""4200"">
    <DiskUsage Unit=""bytes"">0</DiskUsage>
    <CpuUsage Unit=""ms"">100</CpuUsage>
  </Process>
  <Process Name=""C:\Program Files\Tool\tray.exe"" PID=""5000"">
    <DiskUsage Unit=""bytes"">1000</DiskUsage>
    <CpuUsage Unit=""ms"">20</CpuUsage>
  </Process>
</StartupData>";

        [Fact]
        public void ParsesAndAveragesPerBoot()
        {
            var boot = StartupImpact.Parse(Xml);
            Assert.Equal(3, boot.Count);
            var avg = StartupImpact.Average(new System.Collections.Generic.List<System.Collections.Generic.List<(string, int, long)>>
                { boot, StartupImpact.Parse(Xml.Replace("1500", "500")) });
            Assert.Equal(1100, avg["spotify.exe"].CpuMs); // (1600 + 600) / 2
            Assert.Equal(2, avg["Spotify.exe"].Boots);
            Assert.Equal("high", StartupImpact.Level(avg["Spotify.exe"]));
            Assert.Equal("low", StartupImpact.Level(avg["tray.exe"]));
            Assert.Equal("medium", StartupImpact.Level(new StartupImpact.Usage { CpuMs = 400 }));
        }
    }

    public class CrashHistoryTests
    {
        static byte[] Dump(ulong param4, ulong rip)
        {
            var b = new byte[0x3200];
            void U(int o, uint v) => BitConverter.GetBytes(v).CopyTo(b, o);
            void Q(int o, ulong v) => BitConverter.GetBytes(v).CopyTo(b, o);
            void S(int o, string s) { U(o, (uint)s.Length); System.Text.Encoding.Unicode.GetBytes(s).CopyTo(b, o + 4); }
            System.Text.Encoding.ASCII.GetBytes("PAGEDU64").CopyTo(b, 0);
            U(0x38, 0xD1);
            Q(0x58, param4);
            const int t = 0x2000;
            U(t + 0x0C, 0x2100);            // CONTEXT
            Q(0x2100 + 0xF8, rip);
            U(t + 0x30, 0x3000); U(t + 0x34, 2);       // sürücü listesi
            U(t + 0x38, 0x3100); U(t + 0x3C, 0x100);  // dizgi havuzu
            U(0x3000, 0x3100); Q(0x3000 + 0x38, 0xFFFFF80000000000UL); U(0x3000 + 0x48, 0x1000000);
            U(0x3080, 0x3140); Q(0x3080 + 0x38, 0xFFFFF80010000000UL); U(0x3080 + 0x48, 0x100000);
            S(0x3100, "ntoskrnl.exe");
            S(0x3140, "nvlddmkm.sys");
            return b;
        }

        [Fact]
        public void ReadsBugCheckAndDriverFromParameter()
        {
            var info = CrashHistory.ParseKernelDump(Dump(0xFFFFF80010000123UL, 0xFFFFF80000000500UL));
            Assert.Equal(0xD1u, info.Code);
            Assert.Equal("nvlddmkm.sys", info.Driver);
        }

        [Fact]
        public void FallsBackToKernelWhenOnlyKernelSeen()
        {
            var info = CrashHistory.ParseKernelDump(Dump(0, 0xFFFFF80000000500UL));
            Assert.Equal("ntoskrnl.exe", info.Driver);
        }

        [Fact]
        public void RejectsOtherFiles()
        {
            Assert.Null(CrashHistory.ParseKernelDump(new byte[0x3000]));
        }

        [Theory]
        [InlineData("0x0000009f (0x0000000000000003, 0xffffd1, 0x0, 0x0)", 0x9Fu)]
        [InlineData("0x116", 0x116u)]
        [InlineData("", 0u)]
        public void ParsesBugCheckText(string text, uint code)
        {
            Assert.Equal(code, CrashHistory.ParseBugCheck(text));
        }
    }

    public class TreemapTests
    {
        [Fact]
        public void AreasAreProportionalAndInside()
        {
            var values = new double[] { 50, 25, 12.5, 6.25, 6.25 };
            var area = new System.Windows.Rect(0, 0, 400, 200);
            var rects = Treemap.Layout(values, area);
            Assert.Equal(5, rects.Count);
            for (int i = 0; i < values.Length; i++)
            {
                Assert.Equal(values[i] / 100 * 80000, rects[i].Width * rects[i].Height, 3);
                Assert.True(rects[i].Left >= -0.001 && rects[i].Right <= 400.001 && rects[i].Top >= -0.001 && rects[i].Bottom <= 200.001);
            }
        }

        [Fact]
        public void IgnoresZero()
        {
            var rects = Treemap.Layout(new double[] { 10, 0 }, new System.Windows.Rect(0, 0, 100, 100));
            Assert.True(rects[1].IsEmpty);
            Assert.Equal(10000, rects[0].Width * rects[0].Height, 3);
        }
    }

    public class DiskGrowthTests
    {
        const long G = 1024L * 1024 * 1024;

        static DirNode Tree(long temp, long docs)
        {
            var root = new DirNode { Name = @"C:\", Children = new System.Collections.Generic.List<DirNode>() };
            var users = new DirNode { Name = "Users", Parent = root, Children = new System.Collections.Generic.List<DirNode>() };
            var tmp = new DirNode { Name = "Temp", Parent = users, Size = temp };
            var doc = new DirNode { Name = "Docs", Parent = users, Size = docs };
            users.Children.Add(tmp); users.Children.Add(doc);
            users.Size = temp + docs;
            root.Children.Add(users);
            root.Size = users.Size;
            return root;
        }

        [Fact]
        public void PointsAtTheFolderThatGrew()
        {
            var list = DiskGrowth.Compare(Tree(1 * G, 5 * G), Tree(4 * G, 5 * G));
            Assert.Single(list);
            Assert.Equal(@"C:\Users\Temp", list[0].Path);
            Assert.Equal(3 * G, list[0].Delta);
        }

        [Fact]
        public void NothingWhenSmallChange()
        {
            Assert.Empty(DiskGrowth.Compare(Tree(1 * G, 5 * G), Tree(1 * G + 1000, 5 * G)));
        }
    }
}

namespace Kahya.Tests
{
    public class FileLocksTests : IDisposable
    {
        readonly string _dir = Path.Combine(Path.GetTempPath(), "kahya_fl_" + Guid.NewGuid().ToString("N"));

        public FileLocksTests() { Directory.CreateDirectory(_dir); }
        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        [Fact]
        public void FindsCurrentProcessHoldingFile()
        {
            string f = Path.Combine(_dir, "a.txt");
            using (new FileStream(f, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                var list = FileLocks.Find(f);
                Assert.Contains(list, p => p.Pid == System.Diagnostics.Process.GetCurrentProcess().Id);
            }
        }

        [Fact]
        public void FindsCurrentProcessInFolder()
        {
            string sub = Path.Combine(_dir, "sub");
            Directory.CreateDirectory(sub);
            string f = Path.Combine(sub, "b.txt");
            using (new FileStream(f, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                var list = FileLocks.Find(_dir);
                Assert.Contains(list, p => p.Pid == System.Diagnostics.Process.GetCurrentProcess().Id);
            }
        }

        [Fact]
        public void FreeFileHasNoLocks()
        {
            string f = Path.Combine(_dir, "c.txt");
            File.WriteAllText(f, "x");
            Assert.Empty(FileLocks.Find(f));
            Assert.Empty(FileLocks.Find(Path.Combine(_dir, "yok.txt")));
        }
    }
}

namespace Kahya.Tests
{
    using System;
    using System.IO;
    using System.Threading;
    using Kahya.Core;
    using Xunit;

    public class FolderBackupTests
    {
        [Fact]
        public void TokenizesKnownFolders()
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var t = FolderBackup.Tokenize(Path.Combine(desktop, "gizli"));
            Assert.Equal(@"{DESKTOP}\gizli", t);
            Assert.Equal(Path.Combine(desktop, "gizli"), FolderBackup.Expand(t));
            Assert.Equal(@"D:\Projeler", FolderBackup.Expand(FolderBackup.Tokenize(@"D:\Projeler")));
        }

        [Fact]
        public void RoundTripRestoresInPlaceAndKeepsNewer()
        {
            var root = Path.Combine(Path.GetTempPath(), "kahya-fb-" + Guid.NewGuid().ToString("N"));
            var src = Path.Combine(root, "klasor");
            Directory.CreateDirectory(Path.Combine(src, "alt"));
            File.WriteAllText(Path.Combine(src, "a.txt"), "eski");
            File.WriteAllText(Path.Combine(src, "alt", "b.txt"), "b");
            var pkg = Path.Combine(root, "yedek.kahya");
            var ctx = new CleanContext(_ => { }, CancellationToken.None);
            try
            {
                FolderBackup.Create(src, pkg, ctx);
                var info = FolderBackup.Read(pkg);
                Assert.NotNull(info);
                Assert.Equal(Path.GetFullPath(src), info.Target);

                // Klasör silinmiş: tamamen geri gelir.
                Directory.Delete(src, true);
                FolderBackup.Restore(pkg, info.Target, "replace", ctx);
                Assert.Equal("eski", File.ReadAllText(Path.Combine(src, "a.txt")));
                Assert.Equal("b", File.ReadAllText(Path.Combine(src, "alt", "b.txt")));

                // Bilgisayardaki daha yeni dosyaya "newer" dokunmaz.
                File.WriteAllText(Path.Combine(src, "a.txt"), "yeni");
                File.SetLastWriteTime(Path.Combine(src, "a.txt"), DateTime.Now.AddMinutes(5));
                File.Delete(Path.Combine(src, "alt", "b.txt"));
                FolderBackup.Restore(pkg, info.Target, "newer", ctx);
                Assert.Equal("yeni", File.ReadAllText(Path.Combine(src, "a.txt")));
                Assert.True(File.Exists(Path.Combine(src, "alt", "b.txt")));

                // "copy" yanına açar.
                var copy = FolderBackup.Restore(pkg, info.Target, "copy", ctx);
                Assert.NotEqual(Path.GetFullPath(src), copy);
                Assert.Equal("eski", File.ReadAllText(Path.Combine(copy, "a.txt")));
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        [Fact]
        public void FormatPackageIsNotFolderBackup()
        {
            var f = Path.GetTempFileName();
            try { Assert.Null(FolderBackup.Read(f)); } finally { File.Delete(f); }
        }
    }

    public class AutoBackupExtraTests
    {
        [Fact] // 1.9.6: sağ tıkla eklenen klasörler ayrı dosyada; tekrar eden ve boş satırlar atlanır, "|nocloud" okunur.
        public void Parses_extra_folders()
        {
            var list = AutoBackup.ParseExtras(new[] { "{DESKTOP}\\gizli", "", "D:\\Projeler|nocloud", "{desktop}\\gizli" });
            Assert.Equal(2, list.Count);
            Assert.False(list[0].NoCloud);
            Assert.True(list[1].NoCloud);
            Assert.Equal("Projeler", list[1].Name);
        }

        [Fact] // "D:\\Proje" "D:\\Projeler"in içinde sayılmamalı (yalnız önek benzerliği).
        public void Inside_checks_whole_folder_names()
        {
            Assert.True(AutoBackup.IsInside("D:\\Projeler\\a", "D:\\Projeler"));
            Assert.True(AutoBackup.IsInside("D:\\Projeler\\", "D:\\Projeler"));
            Assert.False(AutoBackup.IsInside("D:\\ProjelerX", "D:\\Projeler"));
            Assert.False(AutoBackup.IsInside("D:\\Proje", "D:\\Projeler"));
        }

        [Fact] // Yedek paketindeki anahtar bir yoldur: Windows klasörüne ya da sürücü köküne geri yükletmemeli.
        public void Restore_destination_refuses_system_paths()
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            Assert.Equal(desktop, FormatBackup.FolderDestination("Desktop"));
            Assert.Equal(Path.Combine(desktop, "gizli"), FormatBackup.FolderDestination("{DESKTOP}\\gizli"));
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            Assert.Null(FormatBackup.FolderDestination(Path.Combine(windows, "System32")));
            Assert.Null(FormatBackup.FolderDestination(Path.GetPathRoot(windows)));
            Assert.Null(FormatBackup.FolderDestination("..\\..\\x"));
            Assert.Null(FormatBackup.FolderDestination("\\\\server\\share"));
        }
    }

    public class FontCheckTests
    {
        [Fact] // issue #1: dosyası eksik font kullanılınca kayıt kutusu çiziminde çöküyordu.
        public void Mono_font_uses_only_fonts_with_files()
        {
            Assert.True(FontCheck.Usable("Consolas"));
            Assert.False(FontCheck.Usable("Kahya Olmayan Font 123"));
            Assert.Contains("Consolas", FontCheck.Mono().Source);
        }

        [Fact]
        public void Recognizes_missing_font_file_errors()
        {
            Assert.False(FontCheck.IsMissingFontFile(new System.IO.FileNotFoundException("x")));
            Assert.False(FontCheck.IsMissingFontFile(new InvalidOperationException("x")));
        }
    }

    public class LiteModeTests
    {
        [Fact] // 8 GB takılı RAM'li bilgisayar hafif moda girmemeli; 4 GB ya da yazılımla çizim yapan ekran kartı girmeli.
        public void Weak_pc_detection()
        {
            const long gb = 1024L * 1024;
            Assert.Null(LiteMode.WeakReason(8 * gb, 2));
            Assert.Null(LiteMode.WeakReason(16 * gb, 2));
            Assert.NotNull(LiteMode.WeakReason(4 * gb, 2));
            Assert.NotNull(LiteMode.WeakReason(16 * gb, 0));
            Assert.Null(LiteMode.WeakReason(0, 2)); // RAM okunamadıysa yalnız ekran kartına bakılır
        }
    }

    public class UpdateTextTests
    {
        [Fact] // Windows'un verdiği şişik boyutlar (tüm seçeneklerin toplamı) gösterilmemeli.
        public void Inflated_update_size_is_hidden()
        {
            Assert.Equal("", WindowsUpdateInfo.SizeText(0));
            Assert.Equal("", WindowsUpdateInfo.SizeText(94L * 1024 * 1024 * 1024));
            Assert.Contains("185", WindowsUpdateInfo.SizeText(185L * 1024 * 1024));
        }

        [Fact]
        public void Winget_dependency_lines()
        {
            Assert.DoesNotContain("This package", Winget.Friendly("This package requires the following dependencies:"));
            Assert.Null(Winget.Friendly("- Packages"));
            Assert.Equal("Microsoft.VCRedist.2015+.x64", Winget.Friendly("Microsoft.VCRedist.2015+.x64"));
        }
    }

    public class BackupWatchTests
    {
        static readonly DateTime Now = new DateTime(2026, 12, 24, 12, 0, 0);
        static string Key(BackupWatch.State s, string mode, bool reachable, int? latestDaysAgo, bool bad = false) =>
            BackupWatch.Evaluate(s, mode, reachable, latestDaysAgo == null ? (DateTime?)null : Now.AddDays(-latestDaysAgo.Value), bad, Now)?.Key;
        static BackupWatch.State S(int since, int? ok = null, int? fail = null) => new BackupWatch.State
        { Target = "E:\\", Since = Now.AddDays(-since), Ok = ok == null ? (DateTime?)null : Now.AddDays(-ok.Value), Fail = fail == null ? (DateTime?)null : Now.AddDays(-fail.Value), Reason = "neden" };

        [Fact]
        public void Warns_only_when_backup_is_late_or_failing()
        {
            Assert.Null(Key(S(1), "weekly", true, null));              // yeni açıldı, ilk yedek zamanı gelmedi
            Assert.Null(Key(S(90), "weekly", true, 7));
            Assert.Null(Key(S(90), "biweekly", true, 14));
            Assert.Equal("backup-late", Key(S(90), "weekly", true, 11));
            Assert.Equal("backup-late", Key(S(90), "daily", true, 4));
            Assert.Equal("backup-late", Key(S(90, ok: 1), "weekly", true, null)); // yedekler silinmiş
            Assert.Null(Key(S(90, ok: 3), "weekly", false, null));     // USB takılı değil ama yedek yeni
            Assert.Equal("backup-late", Key(S(90, ok: 20), "weekly", false, null));
            Assert.Equal("backup-failed", Key(S(90, ok: 7, fail: 0), "weekly", true, 7));
            Assert.Null(Key(S(90, fail: 5), "weekly", true, 1));       // hatadan sonra yedek alınmış
            Assert.Equal("backup-bad", Key(S(90), "weekly", true, 1, bad: true));
        }

        [Fact]
        public void State_round_trips()
        {
            var s = S(5, 2, 1);
            s.Reason = "a=b\nc";
            var r = BackupWatch.Parse(BackupWatch.Lines(s));
            Assert.Equal((s.Target, s.Since, s.Ok, s.Fail, "a=b c"), (r.Target, r.Since, r.Ok, r.Fail, r.Reason));
            Assert.Null(r.Test);
        }
    }

    /// <summary>1.9.8: yedek ve kalıcı silmede veri kaybettiren durumlar.</summary>
    public class BackupSafetyTests : IDisposable
    {
        readonly string _root = Path.Combine(Path.GetTempPath(), "kahya-safe-" + Guid.NewGuid().ToString("N"));
        readonly CleanContext _ctx = new CleanContext(_ => { }, CancellationToken.None);
        string P(params string[] parts) => Path.Combine(new[] { _root }.Concat(parts).ToArray());

        public BackupSafetyTests()
        {
            Directory.CreateDirectory(P("klasor"));
            Directory.CreateDirectory(P("disari"));
            File.WriteAllText(P("klasor", "a.txt"), "a");
            File.WriteAllText(P("disari", "ozel.txt"), "ozel");
        }

        public void Dispose() => FileTree.Delete(_root);

        void Junction(string link, string target)
        {
            using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { UseShellExecute = false, CreateNoWindow = true }))
                p.WaitForExit();
            Assert.True(FileTree.IsLink(link));
        }

        static System.Collections.Generic.List<string> Names(string package) => BackupArchive.List(package).Select(e => e.name).ToList();

        [Fact] // Kilitli dosya pakete 0 bayt olarak girip geri yüklerken sağlamının üzerine yazılıyordu.
        public void Locked_file_is_left_out_not_emptied()
        {
            var db = P("klasor", "veri.db");
            File.WriteAllText(db, "onemli");
            System.Collections.Generic.List<string> skipped;
            using (new FileStream(db, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                skipped = FolderBackup.Create(P("klasor"), P("y.kahya"), _ctx);
            Assert.Equal(new[] { "veri.db" }, skipped);
            Assert.Equal(new[] { "a.txt" }, Names(P("y.kahya")));

            // Geri yüklerken yedeğe girememiş dosya "fazla" sayılıp atılmaz.
            var kept = new System.Collections.Generic.List<string>();
            FolderBackup.Restore(P("y.kahya"), P("klasor"), "replace", _ctx, kept);
            Assert.Equal("onemli", File.ReadAllText(db));
            Assert.Equal(new[] { "veri.db" }, kept);
        }

        [Fact] // Ortasında kilitli bölge olan dosya (ör. açık bir PST) pakette kesik kalmamalı.
        public void Partly_locked_file_is_left_out()
        {
            var pst = P("klasor", "posta.pst");
            File.WriteAllBytes(pst, new byte[300000]);
            System.Collections.Generic.List<string> skipped;
            using (var fs = new FileStream(pst, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                fs.Lock(200000, 10);
                skipped = FolderBackup.Create(P("klasor"), P("y.kahya"), _ctx);
                fs.Unlock(200000, 10);
            }
            Assert.Equal(new[] { "posta.pst" }, skipped);
            Assert.Equal(new[] { "a.txt" }, Names(P("y.kahya")));
        }

        [Fact] // 1.9.7 ve öncesinin paketleri: içindeki boş girdi, dolu dosyanın üzerine yazılmasın.
        public void Empty_entry_never_replaces_real_file()
        {
            File.WriteAllText(P("klasor", "veri.db"), "");
            FolderBackup.Create(P("klasor"), P("y.kahya"), _ctx);
            File.WriteAllText(P("klasor", "veri.db"), "onemli");
            var kept = new System.Collections.Generic.List<string>();
            FolderBackup.Restore(P("y.kahya"), P("klasor"), "replace", _ctx, kept);
            Assert.Equal("onemli", File.ReadAllText(P("klasor", "veri.db")));
            Assert.Equal(new[] { "veri.db" }, kept);
        }

        [Fact]
        public void Old_dates_and_attributes_survive()
        {
            var f = P("klasor", "eski.txt");
            File.WriteAllText(f, "x");
            File.SetLastWriteTime(f, new DateTime(1975, 1, 1));
            File.SetAttributes(f, FileAttributes.Hidden | FileAttributes.ReadOnly);
            FolderBackup.Create(P("klasor"), P("y.kahya"), _ctx);
            FolderBackup.Restore(P("y.kahya"), P("geri"), "replace", _ctx);
            Assert.Equal(1980, File.GetLastWriteTime(P("geri", "eski.txt")).Year);
            Assert.Equal(FileAttributes.Hidden | FileAttributes.ReadOnly, File.GetAttributes(P("geri", "eski.txt")) & (FileAttributes.Hidden | FileAttributes.ReadOnly));
        }

        [Fact] // Bağlantının gösterdiği yer ne yedeğe girer ne de "tamamen değiştir"de silinir.
        public void Restore_does_not_touch_link_targets()
        {
            FolderBackup.Create(P("klasor"), P("y.kahya"), _ctx);
            File.WriteAllText(P("klasor", "fazla.txt"), "f");
            Junction(P("klasor", "bag"), P("disari"));
            FolderBackup.Restore(P("y.kahya"), P("klasor"), "replace", _ctx);
            Assert.True(File.Exists(P("disari", "ozel.txt")));
            Assert.False(File.Exists(P("klasor", "fazla.txt")));

            FolderBackup.Create(P("klasor"), P("z.kahya"), _ctx);
            Assert.Equal(new[] { "a.txt" }, Names(P("z.kahya")));
        }

        [Fact] // 1.9.7'nin paketinde bağlantının içi de vardı: geri yüklerken klasörün dışına yazılmasın.
        public void Restore_does_not_write_through_links()
        {
            Directory.CreateDirectory(P("klasor", "bag"));
            File.WriteAllText(P("klasor", "bag", "ozel.txt"), "eski hali");
            FolderBackup.Create(P("klasor"), P("y.kahya"), _ctx);
            FileTree.Delete(P("klasor", "bag"));
            Junction(P("klasor", "bag"), P("disari"));
            var kept = new System.Collections.Generic.List<string>();
            FolderBackup.Restore(P("y.kahya"), P("klasor"), "replace", _ctx, kept);
            Assert.Equal("ozel", File.ReadAllText(P("disari", "ozel.txt")));
            Assert.Equal(new[] { "bag/ozel.txt" }, kept);
        }

        [Fact]
        public void Delete_removes_link_but_not_its_target()
        {
            File.SetAttributes(P("disari", "ozel.txt"), FileAttributes.Hidden | FileAttributes.ReadOnly);
            File.SetAttributes(P("klasor", "a.txt"), FileAttributes.ReadOnly);
            Junction(P("klasor", "bag"), P("disari"));
            FileTree.Delete(P("klasor"));
            Assert.False(Directory.Exists(P("klasor")));
            Assert.Equal(FileAttributes.Hidden | FileAttributes.ReadOnly, File.GetAttributes(P("disari", "ozel.txt")) & (FileAttributes.Hidden | FileAttributes.ReadOnly));
        }

        [Fact]
        public void Delete_reports_locked_file_and_removes_the_rest()
        {
            File.WriteAllText(P("klasor", "acik.txt"), "x");
            using (new FileStream(P("klasor", "acik.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Equal(32, Assert.ThrowsAny<IOException>(() => FileTree.Delete(P("klasor"))).HResult & 0xFFFF);
            Assert.True(File.Exists(P("klasor", "acik.txt")));
            Assert.False(File.Exists(P("klasor", "a.txt")));
        }

        [Fact] // .NET Framework CRC'ye bakmaz: sıkıştırılmadan duran fotoğrafın içi bozulunca da yakalanmalı.
        public void Backup_test_finds_damaged_file()
        {
            File.WriteAllText(P("klasor", BackupArchive.ManifestEntry), "m");
            File.WriteAllText(P("klasor", "foto.jpg"), "SAGLAMFOTOGRAF");
            var zip = P("y.kahya");
            BackupArchive.Create(P("klasor"), zip, _ctx);
            Assert.Empty(BackupArchive.Test(zip, _ctx, out var files));
            Assert.Equal(3, files);

            var bytes = File.ReadAllBytes(zip);
            var at = System.Text.Encoding.GetEncoding(28591).GetString(bytes).IndexOf("SAGLAMFOTOGRAF", StringComparison.Ordinal);
            bytes[at + 3] ^= 0xFF;
            File.WriteAllBytes(zip, bytes);
            Assert.StartsWith("foto.jpg", Assert.Single(BackupArchive.Test(zip, _ctx, out _)));
        }

        [Fact] // Elektrik gidince yarım kalan yedek klasörü "son yedek" sayılmaz.
        public void Unfinished_backup_is_not_latest()
        {
            var name = "Kahya-Yedek-" + FormatBackup.Safe(Environment.MachineName) + "-2026-12-";
            Directory.CreateDirectory(P("t", name + "20_1200-oto"));
            var good = P("t", name + "20_1200-oto", name + "20_1200-oto.kahya");
            BackupArchive.Create(P("klasor"), good, _ctx);
            BackupArchive.WriteComment(good, "ozet");
            Directory.CreateDirectory(P("t", name + "21_1200-oto"));
            File.WriteAllText(P("t", name + "21_1200-oto", name + "21_1200-oto.kahya"), "yarim");
            Assert.Equal(good, AutoBackup.LatestPackage(P("t")));
        }

        [Fact]
        public void Main_folders_are_protected()
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Assert.True(SafePaths.HoldsPersonalFolders(profile));
            Assert.True(SafePaths.HoldsPersonalFolders(Path.GetDirectoryName(profile)));
            Assert.True(SafePaths.HoldsPersonalFolders(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) + "\\"));
            Assert.False(SafePaths.HoldsPersonalFolders(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "klasor")));
        }

        [Fact] // Aynı bulutu ya da USB'yi kullanan başka bilgisayarın yedeği silinmesin.
        public void Other_computers_backups_are_not_ours()
        {
            Assert.True(AutoBackup.IsOwn("D:\\Kahya-Yedek-PC-2026-12-24_1200-oto", "PC"));
            Assert.True(AutoBackup.IsOwn("Kahya-Yedek-PC-2026-12-24_1200-2-oto.kahya", "PC"));
            Assert.False(AutoBackup.IsOwn("Kahya-Yedek-PC-2-2026-12-24_1200-oto", "PC"));
            Assert.False(AutoBackup.IsOwn("Kahya-Yedek-DIGER-2026-12-24_1200-oto", "PC"));
            Assert.False(AutoBackup.IsOwn("Kahya-Yedek-PC-2026-12-24_1200", "PC")); // elle alınan

            var cloud = P("bulut");
            Directory.CreateDirectory(CloudFolders.BackupFolder(cloud));
            var own = "Kahya-Yedek-" + FormatBackup.Safe(Environment.MachineName) + "-2026-12-";
            File.WriteAllText(Path.Combine(CloudFolders.BackupFolder(cloud), "Kahya-Yedek-DIGER_PC-2026-12-01_1200-oto.kahya"), "d");
            File.WriteAllText(Path.Combine(CloudFolders.BackupFolder(cloud), own + "01_1200-oto.kahya"), "eski");
            File.WriteAllText(P(own + "24_1200-oto.kahya"), "yeni");
            CloudFolders.CopyBackup(P(own + "24_1200-oto.kahya"), cloud, _ctx);
            Assert.Equal(new[] { "Kahya-Yedek-DIGER_PC-2026-12-01_1200-oto.kahya", own + "24_1200-oto.kahya" }.OrderBy(x => x, StringComparer.Ordinal),
                         Directory.GetFiles(CloudFolders.BackupFolder(cloud)).Select(Path.GetFileName).OrderBy(x => x, StringComparer.Ordinal));
        }
    }
}
