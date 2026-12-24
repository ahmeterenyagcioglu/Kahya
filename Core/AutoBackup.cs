using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using static Kahya.Core.Lang;

namespace Kahya.Core
{
    /// <summary>
    /// Görev Zamanlayıcı'dan ("/backup") arayüzsüz çalışan düzenli yedek: seçili kişisel klasörler, Wi-Fi ağları,
    /// program listesi ve Windows ayarları, format yedeğiyle aynı biçimde bir .kahya paketine. Sürücü, font ve BitLocker
    /// gibi yalnız format öncesi anlamlı olanlar girmez. Klasör adı "-oto" ile biter; en yeni <see cref="Keep"/> tanesi
    /// tutulur, elle alınan yedeklere dokunulmaz.
    /// </summary>
    public static class AutoBackup
    {
        public const int Keep = 3;
        const string Suffix = "-oto";

        /// <summary>Ayar yoksa yedeklenen kişisel klasörler.</summary>
        public static readonly string[] DefaultFolders = { "Desktop", "Documents", "Pictures" };

        public static HashSet<string> FolderKeys =>
            Settings.AutoBackupFolders ?? new HashSet<string>(DefaultFolders, StringComparer.OrdinalIgnoreCase);

        /// <summary>Yedeği alır, eskileri siler; paketin yolunu döndürür. Hedef yoksa (USB takılı değil) hata fırlatır.</summary>
        public static string Run(string target, CleanContext ctx)
        {
            try
            {
                var zip = RunCore(target, ctx);
                BackupWatch.Succeeded(target);
                return zip;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                BackupWatch.Failed(target, ex.Message);
                throw;
            }
        }

        static string RunCore(string target, CleanContext ctx)
        {
            if (string.IsNullOrEmpty(target) || !Directory.Exists(target))
                throw new DirectoryNotFoundException(T("Yedek konumu bulunamadı: {0}. USB bellek ya da disk takılı mı?", target ?? "—"));

            var folders = FormatBackup.PersonalFolders().Where(f => FolderKeys.Contains(f.Key)).ToList();
            var extras = ExtrasToBackup(folders);
            long need = (long)((folders.Sum(f => FormatBackup.FolderSize(f.Path)) + extras.Sum(x => FormatBackup.FolderSize(x.Path))) * 1.9);
            long free = new DriveInfo(Path.GetPathRoot(target)).AvailableFreeSpace;
            if (need > free)
                throw new IOException(T("Hedefte yeterli yer yok: {0} gerekiyor, {1} boş.", Format.Bytes(need), Format.Bytes(free)));

            var stem = FormatBackup.Safe($"Kahya-Yedek-{Environment.MachineName}-{DateTime.Now:yyyy-MM-dd_HHmm}");
            var name = stem + Suffix;
            // Aynı dakikada ikinci yedek (ör. "Şimdi al" iki kez): öncekinin üzerine yazılmasın, hata olursa o silinmesin.
            for (int i = 2; Directory.Exists(Path.Combine(target, name)); i++) name = $"{stem}-{i}{Suffix}";
            var output = Path.Combine(target, name);
            var zip = Path.Combine(output, name + BackupArchive.PackageExtension);
            var folder = Path.Combine(output, ".gecici");
            var manifest = new BackupManifest();
            var done = new List<string>();
            string cloudZip = null;
            bool cloudFailed = false;
            ctx.Log(T("Otomatik yedek: {0}", zip));
            try
            {
                Directory.CreateDirectory(folder);
                try { new DirectoryInfo(folder).Attributes |= FileAttributes.Hidden; } catch { }

                Step(ctx, done, () =>
                {
                    var programs = Winget.IsInstalled()
                        ? ProgramList.Collect(ctx)
                        : InstalledApps.Load().Select(a => new ProgramEntry { Name = a.Name, Version = a.Version, Id = "", Source = "" }).ToList();
                    ProgramList.Save(Path.Combine(folder, T("programlar.txt")), programs);
                    manifest.Programs = T("programlar.txt");
                    return T("Program listesi ({0} program)", programs.Count);
                });
                Step(ctx, done, () =>
                {
                    var profiles = FormatBackup.WifiProfiles(ctx);
                    FormatBackup.SaveWifi(profiles, Path.Combine(folder, "wifi"));
                    manifest.Wifi = "wifi";
                    return T("Wi-Fi ({0} ağ)", profiles.Count);
                });
                Step(ctx, done, () =>
                {
                    int n = WindowsSettings.Save(Path.Combine(folder, T("windows-ayarlari")));
                    if (n > 0) manifest.WindowsSettings = T("windows-ayarlari");
                    return T("Windows ayarları ({0} grup)", n);
                });
                foreach (var f in folders)
                {
                    bool ok = FormatBackup.CopyFolder(f, Path.Combine(folder, T("klasorler")), output, ctx);
                    manifest.Folders[f.Key] = Path.Combine(T("klasorler"), FormatBackup.BackupName(f));
                    if (ok) done.Add(f.Name);
                    ctx.Log(ok ? "   ✔ " + f.Name : "   ✖ " + T("{0} tam kopyalanamadı (bazı dosyalar kullanımda olabilir).", f.Name));
                }
                // Sağ tıkla eklenen klasörler: klasorler\ekler\<ad>. Manifestte anahtar simgeli yoldur; geri yüklerken yeri oradan bulunur.
                var extraRel = Path.Combine(T("klasorler"), T("ekler"));
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var noCloud = new List<(string key, string dir, string name)>();
                foreach (var x in extras)
                {
                    if (!Directory.Exists(x.Path)) { ctx.Log("   ! " + T("{0} bulunamadı, atlandı.", x.Path)); continue; }
                    var baseName = FormatBackup.Safe(x.Name);
                    var unique = baseName;
                    for (int i = 2; !names.Add(unique); i++) unique = baseName + " " + i;
                    var pf = new PersonalFolder { Key = x.Source, Name = unique, Path = x.Path };
                    bool ok = FormatBackup.CopyFolder(pf, Path.Combine(folder, extraRel), output, ctx);
                    manifest.Folders[x.Source] = Path.Combine(extraRel, FormatBackup.BackupName(pf));
                    if (ok) done.Add(x.Name);
                    if (x.NoCloud) noCloud.Add((x.Source, Path.Combine(folder, extraRel, FormatBackup.BackupName(pf)), x.Name));
                    ctx.Log(ok ? "   ✔ " + x.Name : "   ✖ " + T("{0} tam kopyalanamadı (bazı dosyalar kullanımda olabilir).", x.Name));
                }

                try { File.Copy(System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName, Path.Combine(output, "Kahya.exe"), true); }
                catch { } // yedek Kahya.exe olmadan da açılır

                File.WriteAllText(Path.Combine(folder, BackupArchive.ManifestEntry), manifest.ToText(ReadMe(done)), new UTF8Encoding(true));
                var skipped = BackupArchive.Create(folder, zip, ctx);
                BackupArchive.WriteComment(zip, BackupArchive.Summary(manifest));
                var problems = BackupArchive.Verify(zip, folder, ctx).Where(p => !skipped.Any(s => p.StartsWith(s + ":"))).ToList();
                if (skipped.Count > 0) ctx.Log("! " + T("{0} dosya yedeğe girmedi.", skipped.Count));
                if (problems.Count > 0) throw new IOException(T("Doğrulamada {0} sorun bulundu.", problems.Count) + " " + problems[0]);

                // Buluta girmesin denen klasörler varsa bulut için onlarsız ayrı bir paket yapılır (asıl yedekte durur).
                if (Settings.AutoBackupCloud != null && noCloud.Count > 0)
                {
                    try { cloudZip = CloudPackage(folder, output, zip, manifest, done, noCloud, ctx); }
                    catch (Exception ex) { cloudFailed = true; ctx.Log("   ! " + T("Bulut kopyası alınamadı: {0}", ex.Message)); }
                }
            }
            catch
            {
                FormatBackup.ForceDelete(output); // yarım yedek bırakılmaz; eskiler yerinde durur
                throw;
            }
            finally
            {
                if (Directory.Exists(folder)) FormatBackup.ForceDelete(folder);
                if (Directory.Exists(folder + "-disi")) FormatBackup.ForceDelete(folder + "-disi");
            }

            Prune(target, ctx);

            if (Settings.AutoBackupCloud != null && !cloudFailed)
            {
                try
                {
                    ctx.Log(T("Bulut klasörüne kopyalanıyor: {0}", Settings.AutoBackupCloud));
                    CloudFolders.CopyBackup(cloudZip ?? zip, Settings.AutoBackupCloud, ctx);
                    ctx.Log("   ✔ " + T("Bulut kopyası hazır; eşitlemeyi bulut programı yapar."));
                }
                catch (Exception ex) { ctx.Log("   ! " + T("Bulut kopyası alınamadı: {0}", ex.Message)); } // asıl yedek yine de tamam
                finally
                {
                    if (cloudZip != null) FormatBackup.ForceDelete(Path.GetDirectoryName(cloudZip));
                }
            }
            return zip;
        }

        /// <summary>
        /// Bulut kopyası için, buluta girmesin denen klasörler olmadan ikinci bir paket. O klasörler geçici klasörden
        /// dışarı taşınır (aynı disk, anında) ve manifest onlarsız yeniden yazılır. Paketin yolunu döndürür (output\.bulut\ad.kahya).
        /// </summary>
        static string CloudPackage(string folder, string output, string zip, BackupManifest manifest, List<string> done,
                                   List<(string key, string dir, string name)> noCloud, CleanContext ctx)
        {
            var outside = folder + "-disi";
            Directory.CreateDirectory(outside);
            int n = 0;
            foreach (var (key, dir, _) in noCloud)
            {
                if (Directory.Exists(dir)) Directory.Move(dir, Path.Combine(outside, (n++).ToString()));
                manifest.Folders.Remove(key);
            }
            var left = done.Where(d => !noCloud.Any(x => x.name == d)).ToList();
            File.WriteAllText(Path.Combine(folder, BackupArchive.ManifestEntry), manifest.ToText(ReadMe(left)), new UTF8Encoding(true));
            var cloudDir = Path.Combine(output, ".bulut");
            Directory.CreateDirectory(cloudDir);
            try { new DirectoryInfo(cloudDir).Attributes |= FileAttributes.Hidden; } catch { }
            var cloudZip = Path.Combine(cloudDir, Path.GetFileName(zip));
            ctx.Log(T("Bulut paketi hazırlanıyor ({0} klasör dışarıda).", noCloud.Count));
            BackupArchive.Create(folder, cloudZip, ctx);
            BackupArchive.WriteComment(cloudZip, BackupArchive.Summary(manifest));
            return cloudZip;
        }

        // ───────────── sağ tıkla eklenen klasörler ─────────────

        /// <summary>Otomatik yedeğe sağ tıkla eklenen bir klasör.</summary>
        public sealed class Extra
        {
            /// <summary>Simgeli yol, ör. "{DESKTOP}\gizlibelgeler" ya da "D:\Projeler".</summary>
            public string Source;
            /// <summary>Bulut kopyasına girmesin.</summary>
            public bool NoCloud;
            public string Path => FolderBackup.Expand(Source);
            public string Name => System.IO.Path.GetFileName(Path.TrimEnd('\\'));
        }

        /// <summary>
        /// settings.ini'de değil, ayrı dosyada durur: sağ tık penceresi eklerken ana pencere açıksa, onun ayar kaydı
        /// eklenen klasörü silmesin. Satır: simgeli yol, buluta girmeyecekse "|nocloud".
        /// </summary>
        public static string ExtrasFile => Path.Combine(Settings.Folder, "auto-backup-folders.txt");

        public static List<Extra> Extras()
        {
            var list = new List<Extra>();
            try
            {
                if (File.Exists(ExtrasFile)) list = ParseExtras(File.ReadAllLines(ExtrasFile));
            }
            catch { }
            return list;
        }

        internal static List<Extra> ParseExtras(IEnumerable<string> lines)
        {
            var list = new List<Extra>();
            foreach (var line in lines)
            {
                var parts = line.Split('|');
                var source = parts[0].Trim();
                if (source.Length == 0 || list.Any(x => x.Source.Equals(source, StringComparison.OrdinalIgnoreCase))) continue;
                list.Add(new Extra { Source = source, NoCloud = parts.Length > 1 && parts[1].Trim() == "nocloud" });
            }
            return list;
        }

        static void SaveExtras(List<Extra> list)
        {
            Directory.CreateDirectory(Settings.Folder);
            File.WriteAllLines(ExtrasFile, list.Select(x => x.Source + (x.NoCloud ? "|nocloud" : "")), new UTF8Encoding(false));
        }

        /// <summary>Klasörü ekler; içindeki, daha önce eklenmiş klasörler çıkarılır (iki kez kopyalanmasın).</summary>
        public static void AddExtra(string path, bool noCloud)
        {
            var full = Path.GetFullPath(path).TrimEnd('\\');
            var list = Extras().Where(x => !IsInside(x.Path, full)).ToList();
            list.Add(new Extra { Source = FolderBackup.Tokenize(full), NoCloud = noCloud });
            SaveExtras(list);
        }

        public static void RemoveExtra(string source) =>
            SaveExtras(Extras().Where(x => !x.Source.Equals(source, StringComparison.OrdinalIgnoreCase)).ToList());

        public static void SetNoCloud(string source, bool noCloud)
        {
            var list = Extras();
            foreach (var x in list.Where(x => x.Source.Equals(source, StringComparison.OrdinalIgnoreCase))) x.NoCloud = noCloud;
            SaveExtras(list);
        }

        /// <summary>Yol <paramref name="parent"/> ile aynı ya da onun içinde mi.</summary>
        internal static bool IsInside(string path, string parent)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(parent)) return false;
            path = path.TrimEnd('\\');
            parent = parent.TrimEnd('\\');
            return path.Equals(parent, StringComparison.OrdinalIgnoreCase) || path.StartsWith(parent + "\\", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Klasör zaten otomatik yedekte mi (seçili bir kişisel klasörün ya da eklenmiş bir klasörün içinde): onun adı ya da yolu; değilse null.</summary>
        public static string CoveredBy(string path)
        {
            var full = Path.GetFullPath(path).TrimEnd('\\');
            var personal = FormatBackup.PersonalFolders().FirstOrDefault(f => FolderKeys.Contains(f.Key) && IsInside(full, f.Path));
            if (personal != null) return personal.Name;
            return Extras().FirstOrDefault(x => IsInside(full, x.Path))?.Path;
        }

        /// <summary>Yedeklenecek eklenmiş klasörler: seçili bir kişisel klasörün içinde kalanlar iki kez kopyalanmaz.</summary>
        static List<Extra> ExtrasToBackup(List<PersonalFolder> folders) =>
            Extras().Where(x => !folders.Any(f => IsInside(x.Path, f.Path))).ToList();

        /// <summary>Bir otomatik yedeğe giren klasörlerin toplam boyutu (sıkıştırmadan önce).</summary>
        public static long EstimateSize()
        {
            var folders = FormatBackup.PersonalFolders().Where(f => FolderKeys.Contains(f.Key)).ToList();
            return folders.Sum(f => FormatBackup.FolderSize(f.Path)) +
                   ExtrasToBackup(folders).Where(x => Directory.Exists(x.Path)).Sum(x => FormatBackup.FolderSize(x.Path));
        }

        static void Step(CleanContext ctx, List<string> done, Func<string> work)
        {
            try
            {
                var text = work();
                done.Add(text);
                ctx.Log("   ✔ " + text);
            }
            catch (Exception ex) { ctx.Log("   ! " + ex.Message); } // biri olmazsa diğerleri yine alınsın
        }

        /// <summary>
        /// Klasör ya da paket adı bu bilgisayarın otomatik yedeği mi. Aynı USB'yi ya da bulut klasörünü kullanan başka bir
        /// bilgisayarın yedeği sayılmaz ve silinmez.
        /// </summary>
        internal static bool IsOwn(string path, string machine = null)
        {
            var name = Path.GetFileName(path);
            if (name.EndsWith(BackupArchive.PackageExtension, StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - BackupArchive.PackageExtension.Length);
            return Regex.IsMatch(name, "^Kahya-Yedek-" + Regex.Escape(FormatBackup.Safe(machine ?? Environment.MachineName)) + @"-\d{4}-\d\d-\d\d_\d{4}(-\d+)?" + Suffix + "$",
                                 RegexOptions.IgnoreCase);
        }

        /// <summary>Bu bilgisayarın hedefteki otomatik yedeklerinden en yeni <see cref="Keep"/> tanesi dışındakileri siler.</summary>
        static void Prune(string target, CleanContext ctx)
        {
            var old = Directory.GetDirectories(target, "Kahya-Yedek-*" + Suffix).Where(d => IsOwn(d))
                .OrderByDescending(d => Directory.GetCreationTimeUtc(d))
                .Skip(Keep)
                .ToList();
            foreach (var d in old)
            {
                if (FormatBackup.ForceDelete(d)) ctx.Log("   " + T("Eski otomatik yedek silindi: {0}", Path.GetFileName(d)));
            }
        }

        /// <summary>Bu bilgisayarın hedefteki en yeni otomatik yedeğinin tarihi; yoksa null.</summary>
        public static DateTime? Latest(string target)
        {
            try
            {
                var package = LatestPackage(target);
                return package == null ? (DateTime?)null : Directory.GetCreationTime(Path.GetDirectoryName(package));
            }
            catch { return null; }
        }

        /// <summary>
        /// Bu bilgisayarın hedefteki en yeni otomatik yedek paketi; yoksa null. Yarım kalmış (elektrik gitti) ya da şu an
        /// yazılan yedek sayılmaz: paketin açıklaması en son yazılır.
        /// </summary>
        public static string LatestPackage(string target)
        {
            if (string.IsNullOrEmpty(target) || !Directory.Exists(target)) return null;
            return Directory.GetDirectories(target, "Kahya-Yedek-*" + Suffix).Where(d => IsOwn(d))
                .OrderByDescending(d => Directory.GetCreationTimeUtc(d))
                .Select(d => Path.Combine(d, Path.GetFileName(d) + BackupArchive.PackageExtension))
                .FirstOrDefault(z => File.Exists(z) && BackupArchive.ReadComment(z) != null);
        }

        static string ReadMe(List<string> done)
        {
            var sb = new StringBuilder();
            sb.AppendLine(T("Kahya otomatik yedeği — {0} · {1:dd.MM.yyyy HH:mm}", Environment.MachineName, DateTime.Now));
            sb.AppendLine();
            sb.AppendLine(T("İçindekiler:"));
            foreach (var d in done) sb.AppendLine("  • " + d);
            sb.AppendLine();
            sb.AppendLine(T("Tek bir dosyayı geri almak için: Kahya › Format yardımcısı › Yedeğe göz at. Format sonrası hepsini geri yüklemek için yanındaki Kahya.exe'yi aç."));
            sb.AppendLine(T("Kahya olmadan: uzantıyı .zip yapıp açabilirsin; kişisel dosyalar 'klasorler' içinde."));
            return sb.ToString();
        }
    }
}
