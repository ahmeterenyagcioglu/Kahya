using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using static Kahya.Core.Lang;

namespace Kahya.Core
{
    /// <summary>
    /// Sağ tık › "Bu klasörü yedekle": tek bir klasörün .kahya paketi. Paket klasörün nereden alındığını hatırlar
    /// (Masaüstü, Belgeler… simgeyle; başka bir bilgisayarda ya da kullanıcıda da doğru yere gider). Bilgi ZIP açıklamasında
    /// durur, böylece paketi yeniden yazmaya gerek kalmaz ve içi 7-Zip ile açılmaya devam eder.
    /// </summary>
    public static class FolderBackup
    {
        const string Marker = "KAHYA-FOLDER:";

        public sealed class Info
        {
            /// <summary>Simgeli asıl yer, ör. "{DESKTOP}\gizlibelgeler".</summary>
            public string Source;
            public DateTime Date;
            public string Computer;
            /// <summary>Asıl yerin bu bilgisayardaki karşılığı.</summary>
            public string Target => Expand(Source);
            public string Name => Path.GetFileName(Source.TrimEnd('\\'));
        }

        static (string token, Func<string> path)[] Tokens => new (string, Func<string>)[]
        {
            ("{DESKTOP}", () => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
            ("{DOCUMENTS}", () => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            ("{PICTURES}", () => Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)),
            ("{MUSIC}", () => Environment.GetFolderPath(Environment.SpecialFolder.MyMusic)),
            ("{VIDEOS}", () => Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)),
            ("{DOWNLOADS}", () => FormatBackup.KnownFolderPath("Downloads")),
            ("{USERPROFILE}", () => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
        };

        internal static string Tokenize(string path)
        {
            var full = Path.GetFullPath(path).TrimEnd('\\');
            foreach (var (token, root) in Tokens)
            {
                var r = root()?.TrimEnd('\\');
                if (string.IsNullOrEmpty(r)) continue;
                if (full.Equals(r, StringComparison.OrdinalIgnoreCase)) return token;
                if (full.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase)) return token + full.Substring(r.Length);
            }
            return full;
        }

        internal static string Expand(string tokenized)
        {
            foreach (var (token, root) in Tokens)
                if (tokenized.StartsWith(token, StringComparison.OrdinalIgnoreCase))
                    return root()?.TrimEnd('\\') + tokenized.Substring(token.Length);
            return tokenized;
        }

        /// <summary>Paket için önerilen yer: klasörün yanına "ad (yedek 18.10.2026).kahya".</summary>
        public static string SuggestedPath(string folder)
        {
            var full = Path.GetFullPath(folder).TrimEnd('\\');
            var parent = Path.GetDirectoryName(full) ?? full;
            var name = Path.GetFileName(full);
            if (string.IsNullOrEmpty(name)) name = full.Substring(0, 1);
            var stem = FormatBackup.Safe(T("{0} (yedek {1:dd.MM.yyyy})", name, DateTime.Now));
            var path = Path.Combine(parent, stem + BackupArchive.PackageExtension);
            for (int i = 2; File.Exists(path); i++) path = Path.Combine(parent, $"{stem} {i}{BackupArchive.PackageExtension}");
            return path;
        }

        /// <summary>Klasörü pakete koyar, doğrular. Yedeğe giremeyen dosyaların adlarını döndürür.</summary>
        public static List<string> Create(string folder, string package, CleanContext ctx)
        {
            if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(folder);
            var full = Path.GetFullPath(folder).TrimEnd('\\');
            if (package.StartsWith(full + "\\", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(T("Yedek, yedeklenen klasörün içine kaydedilemez."));
            try
            {
                var skipped = BackupArchive.Create(full, package, ctx);
                var problems = BackupArchive.Verify(package, full, ctx).Where(p => !skipped.Any(s => p.StartsWith(s + ":"))).ToList();
                if (problems.Count > 0) throw new IOException(T("Doğrulamada {0} sorun bulundu.", problems.Count) + " " + problems[0]);
                var source = Tokenize(full);
                BackupArchive.WriteComment(package,
                    $"Kahya klasor yedegi | {Environment.MachineName} | {DateTime.Now:yyyy-MM-dd HH:mm}\r\n" +
                    "Cift tiklayinca Kahya klasoru eski yerine koyar. Ici ZIP; 7-Zip/WinRAR acar.\r\n" +
                    Marker + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{source}|{DateTime.Now:o}|{Environment.MachineName}")));
                return skipped;
            }
            catch
            {
                try { if (File.Exists(package)) File.Delete(package); } catch { }
                throw;
            }
        }

        /// <summary>Paket bir klasör yedeğiyse bilgileri; değilse (ör. format yedeği) null.</summary>
        public static Info Read(string package)
        {
            try
            {
                var comment = BackupArchive.ReadComment(package);
                var line = comment?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(Marker));
                if (line == null) return null;
                var parts = Encoding.UTF8.GetString(Convert.FromBase64String(line.Substring(Marker.Length))).Split('|');
                return new Info
                {
                    Source = parts[0],
                    Date = parts.Length > 1 && DateTime.TryParse(parts[1], null, System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d : File.GetLastWriteTime(package),
                    Computer = parts.Length > 2 ? parts[2] : null,
                };
            }
            catch { return null; }
        }

        /// <summary>
        /// Geri koyar. mode: "newer" (yalnız yedekteki daha yeni ya da eksik dosyalar), "replace" (klasör yedektekiyle
        /// aynı olur; fazlalar Geri Dönüşüm Kutusu'na), "copy" (yanına "ad (yedek)" olarak). Hedef yazılan klasörü döndürür.
        /// </summary>
        public static string Restore(string package, string target, string mode, CleanContext ctx)
        {
            target = Path.GetFullPath(target).TrimEnd('\\');
            if (mode == "copy" && Directory.Exists(target))
            {
                var baseName = target + " " + T("(yedek)");
                target = baseName;
                for (int i = 2; Directory.Exists(target); i++) target = $"{baseName} {i}";
            }
            Directory.CreateDirectory(target);

            int written = 0;
            var inBackup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var zip = ZipFile.Open(package, ZipArchiveMode.Read, new UTF8Encoding(false)))
            {
                var root = target + "\\";
                foreach (var e in zip.Entries)
                {
                    ctx.Token.ThrowIfCancellationRequested();
                    var plain = Path.GetFullPath(Path.Combine(root, e.FullName.Replace('/', '\\')));
                    if (!plain.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // "../" ile dışarı yazma yok
                    inBackup.Add(plain.TrimEnd('\\'));
                    var path = LongPath.Of(plain);
                    if (e.FullName.EndsWith("/")) { Directory.CreateDirectory(path); continue; }
                    if (mode == "newer" && File.Exists(path) && File.GetLastWriteTime(path) >= e.LastWriteTime.LocalDateTime.AddSeconds(-2))
                        continue; // bilgisayardaki daha yeni ya da aynı: dokunma
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
                    e.ExtractToFile(path, true);
                    written++;
                    if (written % 50 == 0) ctx.Progress?.Invoke(T("Geri yükleniyor… {0} dosya", written));
                }
            }

            if (mode == "replace")
            {
                // Yedekte olmayan dosyalar silinmez, Geri Dönüşüm Kutusu'na gider.
                foreach (var f in Directory.GetFiles(target, "*", SearchOption.AllDirectories))
                {
                    var plain = LongPath.Strip(f);
                    if (inBackup.Contains(plain)) continue;
                    try { Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(plain, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin); }
                    catch (Exception ex) { ctx.Log("   ! " + ex.Message); }
                }
            }
            ctx.Log(T("{0} dosya geri yüklendi: {1}", written, target));
            return target;
        }
    }
}
