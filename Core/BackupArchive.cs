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
    /// Windows'ta uzun yollar varsayılan olarak kapalıdır (LongPathsEnabled=0): 260 karakteri aşan dosyalar normal
    /// yolla açılamaz, silinemez. "\\?\" önekli yolda bu sınır yoktur. Robocopy bu dosyaları kopyalar, bu yüzden
    /// yedeğin geri kalanı da (paketleme, doğrulama, açma, silme) onlarla baş edebilmeli.
    /// </summary>
    public static class LongPath
    {
        public static string Of(string path)
        {
            if (string.IsNullOrEmpty(path) || path.StartsWith(@"\\?\")) return path;
            var full = Path.GetFullPath(path);
            return full.StartsWith(@"\\") ? @"\\?\UNC\" + full.Substring(2) : @"\\?\" + full;
        }

        /// <summary>Önekli yolu ekranda ve kayıtta gösterilecek hale getirir.</summary>
        public static string Strip(string path) =>
            path == null ? null : path.StartsWith(@"\\?\UNC\") ? @"\\" + path.Substring(8) : path.StartsWith(@"\\?\") ? path.Substring(4) : path;
    }

    /// <summary>
    /// Format yedeğinin tek dosyası (.zip). Yedeğin ne içerdiği (<see cref="BackupManifest"/>) ZIP'in açıklamasına yazılır:
    /// arşiv açılmadan, dosyanın sonundan okunur (WinRAR / 7-Zip de gösterir). Açıklama kaybolursa diye aynı metin
    /// arşivin içinde <see cref="ManifestEntry"/> olarak da durur.
    /// </summary>
    public static class BackupArchive
    {
        public const string ManifestEntry = "kahya-yedek.txt";

        /// <summary>
        /// Yedek paketinin uzantısı. İçi düz ZIP'tir (.docx gibi): 7-Zip / WinRAR açar, Gezgin için uzantıyı .zip yapmak yeter.
        /// Eski sürümlerin metin halindeki .kahya'sıyla aynı uzantı; hangisi olduğu içeriğinden anlaşılır (<see cref="IsZip"/>).
        /// </summary>
        public const string PackageExtension = ".kahya";

        /// <summary>Dosya ZIP mi (uzantıya değil ilk baytlara bakar: "PK").</summary>
        public static bool IsZip(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    return fs.ReadByte() == 'P' && fs.ReadByte() == 'K';
            }
            catch { return false; }
        }

        // Zaten sıkıştırılmış dosyalar yeniden sıkıştırılmaz: zaman kaybı, boyut kazancı yok.
        static readonly HashSet<string> Stored = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".gif", ".webp", ".heic", ".avif", ".mp4", ".mkv", ".mov", ".avi", ".webm", ".m4v",
            ".mp3", ".m4a", ".aac", ".ogg", ".opus", ".flac", ".zip", ".7z", ".rar", ".gz", ".xz", ".bz2", ".zst", ".cab",
            ".jar", ".docx", ".xlsx", ".pptx", ".pdf", ".msi", ".iso", ".nupkg", ".apk",
            // .mca (Minecraft dünyaları) burada değil: içleri sıkıştırılmış olsa da 4 KB'lık boşluklarla dolu, epey küçülür.
        };

        /// <summary>
        /// Klasörün içeriğini ZIP'e koyar (klasörün kendisi değil). Okunamayan dosyalar kayda yazılır ve atlanır;
        /// atlananların adları döndürülür ki yedek "tamam" denmeden önce kullanıcı bunu görsün. Başka yere giden
        /// bağlantıların içine girilmez (robocopy /XJ gibi).
        /// </summary>
        public static List<string> Create(string folder, string zipPath, CleanContext ctx)
        {
            // Yarısında okunamayan bir dosya pakette kesik kalır ve ZIP'ten geri çıkarılamaz: paket onsuz baştan yazılır.
            var broken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int attempt = 0; ; attempt++)
            {
                int before = broken.Count;
                var skipped = CreateOnce(folder, zipPath, broken, ctx);
                if (broken.Count == before) return skipped;
                if (attempt == 3) throw new IOException(T("Bazı dosyalar okunurken değişiyor ya da kilitleniyor; açık programları kapatıp tekrar dene."));
            }
        }

        static List<string> CreateOnce(string folder, string zipPath, HashSet<string> broken, CleanContext ctx)
        {
            var root = LongPath.Of(folder).TrimEnd('\\') + "\\";
            var tree = FileTree.Scan(folder);
            string NameOf(string path) => path.Substring(root.Length).Replace('\\', '/');
            var skipped = broken.ToList();
            foreach (var d in tree.Denied)
            {
                skipped.Add(NameOf(d));
                ctx.Log("   ! " + T("{0} klasörü okunamadı, atlandı.", NameOf(d)));
            }
            var files = tree.Files.Where(f => !broken.Contains(NameOf(f))).ToList();
            long total = Math.Max(1, files.Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } })), done = 0;
            int lastPercent = -1;

            if (File.Exists(zipPath)) File.Delete(zipPath);
            // Kodlama verilmez: .NET Framework ancak öyle Türkçe adları UTF-8 yazıp "UTF-8" işaretini koyar
            // (kodlama elle verilirse işaret konmaz, 7-Zip ve Gezgin "Masaüstü"nü bozuk gösterir).
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                foreach (var file in files)
                {
                    ctx.Token.ThrowIfCancellationRequested();
                    var name = NameOf(file);
                    // Önce dosya açılır, sonra girdi oluşturulur: kilitli dosya pakete 0 bayt olarak girmesin.
                    FileStream src = null;
                    DateTime time = default;
                    FileAttributes attributes = 0;
                    try
                    {
                        time = ZipTime(file);
                        attributes = File.GetAttributes(file) & KeptAttributes;
                        src = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        skipped.Add(name);
                        ctx.Log("   ! " + T("{0} arşive eklenemedi: {1}", name, ex.Message));
                    }
                    // Pakete yazma hatası (ör. disk doldu) atlanmış dosya sayılmaz: yedek hatayla biter.
                    if (src != null)
                        using (src)
                        {
                            var entry = zip.CreateEntry(name, Stored.Contains(Path.GetExtension(file)) ? CompressionLevel.NoCompression : CompressionLevel.Optimal);
                            entry.LastWriteTime = time;
                            entry.ExternalAttributes = (int)attributes;
                            using (var dst = entry.Open()) CopyInto(src, dst, name, broken);
                            done += src.Length;
                        }

                    int percent = (int)(done * 100 / total);
                    if (percent != lastPercent)
                    {
                        lastPercent = percent;
                        ctx.Progress?.Invoke(T("Yedek paketleniyor… %{0}", percent));
                    }
                }

                // Boş klasörler de yedeğe girsin (ZIP'te dosyasız klasör ancak "ad/" girdisiyle durur).
                foreach (var dir in tree.Folders)
                {
                    try
                    {
                        if (Directory.EnumerateFileSystemEntries(dir).Any()) continue;
                        zip.CreateEntry(NameOf(dir) + "/");
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            return skipped;
        }

        /// <summary>Dosyayı pakete aktarır. Okuma yarıda kesilirse dosya <paramref name="broken"/>'a eklenir; diske yazma hatası fırlatılır.</summary>
        static void CopyInto(Stream src, Stream dst, string name, HashSet<string> broken)
        {
            var buffer = new byte[1 << 16];
            while (true)
            {
                int n;
                try { n = src.Read(buffer, 0, buffer.Length); }
                catch (IOException) { broken.Add(name); return; }
                if (n <= 0) return;
                dst.Write(buffer, 0, n);
            }
        }

        /// <summary>
        /// Dosyanın tarihi, ZIP'in tutabildiği aralığa (1980-2107) çekilmiş. Dışındaki tek bir dosya bütün yedeği durduruyordu.
        /// </summary>
        static DateTime ZipTime(string file)
        {
            var min = new DateTime(1980, 1, 1);
            try
            {
                var t = File.GetLastWriteTime(file);
                return t < min ? min : t.Year > 2107 ? new DateTime(2107, 12, 31) : t;
            }
            catch (ArgumentOutOfRangeException) { return min; } // dosyadaki tarih geçersiz
        }

        /// <summary>
        /// Geri yüklemede korunan öznitelikler (ZIP'in "harici öznitelik" alanında, 7-Zip de böyle yazar). Gizli kalmayan
        /// desktop.ini masaüstünde görünür; salt okunur dosya da öyle kalmalı.
        /// </summary>
        const FileAttributes KeptAttributes = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System;

        /// <summary>Girdiyi dosyaya çıkarır; gizli / salt okunur işaretleri de geri gelir.</summary>
        internal static void ExtractEntry(ZipArchiveEntry e, string target, bool overwrite)
        {
            if (overwrite && File.Exists(target)) File.SetAttributes(target, FileAttributes.Normal); // salt okunursa üzerine yazılamaz
            e.ExtractToFile(target, overwrite);
            var attributes = (FileAttributes)e.ExternalAttributes & KeptAttributes;
            if (attributes != 0) File.SetAttributes(target, File.GetAttributes(target) | attributes);
        }

        // ───────────── ZIP açıklaması ─────────────
        // ZIP'in sonunda "merkezi dizin sonu" kaydı (22 bayt + açıklama) durur; son 2 baytı açıklamanın uzunluğudur.

        const uint EndOfCentralDirectory = 0x06054b50;

        /// <summary>
        /// Açıklamaya yazılan kısa özet. ZIP açıklamalarında kodlama belirtilemiyor: 7-Zip / WinRAR Türkçe karakterleri
        /// bozuk gösteriyordu ("yedeÄŸi"). Bu yüzden açıklama sadece ASCII; asıl bilgiler içerideki UTF-8 dosyada.
        /// </summary>
        public static string Summary(BackupManifest m) =>
            Ascii($"Kahya format yedegi | {m.Computer} | {m.Date:yyyy-MM-dd HH:mm} | Kahya {m.Version}\r\n" +
                  "Format sonrasi: yanindaki Kahya.exe'yi ac > Format sonrasi asistani. Ici ZIP; 7-Zip/WinRAR acar.");

        static string Ascii(string s)
        {
            var map = new Dictionary<char, string> { ['ç'] = "c", ['Ç'] = "C", ['ğ'] = "g", ['Ğ'] = "G", ['ı'] = "i", ['İ'] = "I", ['ö'] = "o", ['Ö'] = "O", ['ş'] = "s", ['Ş'] = "S", ['ü'] = "u", ['Ü'] = "U" };
            var sb = new StringBuilder();
            foreach (var c in s ?? "")
                sb.Append(map.TryGetValue(c, out var r) ? r : c < 128 ? c.ToString() : "?");
            return sb.ToString();
        }

        /// <summary>Kapalı bir ZIP'e açıklama yazar (.NET Framework'te bunun hazır yolu yok; kayıt elle güncellenir).</summary>
        public static void WriteComment(string zipPath, string comment)
        {
            var bytes = Encoding.UTF8.GetBytes(comment ?? "");
            if (bytes.Length > ushort.MaxValue) bytes = bytes.Take(ushort.MaxValue).ToArray();
            using (var fs = new FileStream(zipPath, FileMode.Open, FileAccess.ReadWrite))
            {
                long eocd = FindEndRecord(fs) ?? throw new InvalidDataException(T("ZIP dosyası bozuk."));
                fs.SetLength(eocd + 22);
                fs.Position = eocd + 20;
                fs.WriteByte((byte)(bytes.Length & 0xFF));
                fs.WriteByte((byte)(bytes.Length >> 8));
                fs.Write(bytes, 0, bytes.Length);
            }
        }

        /// <summary>ZIP'in açıklaması; yoksa ya da ZIP değilse null.</summary>
        public static string ReadComment(string zipPath)
        {
            try
            {
                using (var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    var eocd = FindEndRecord(fs);
                    if (eocd == null) return null;
                    fs.Position = eocd.Value + 20;
                    int length = fs.ReadByte() | (fs.ReadByte() << 8);
                    if (length == 0) return null;
                    var buffer = new byte[length];
                    int read = fs.Read(buffer, 0, length);
                    return Encoding.UTF8.GetString(buffer, 0, read);
                }
            }
            catch { return null; }
        }

        /// <summary>Kaydın başlangıcı: sondan geriye imza aranır, açıklama uzunluğu dosyanın sonuna denk gelmeli.</summary>
        static long? FindEndRecord(FileStream fs)
        {
            long len = fs.Length;
            if (len < 22) return null;
            int window = (int)Math.Min(len, 22 + ushort.MaxValue);
            var buf = new byte[window];
            fs.Position = len - window;
            int read = 0;
            while (read < window) { int n = fs.Read(buf, read, window - read); if (n <= 0) break; read += n; }
            for (int i = window - 22; i >= 0; i--)
            {
                if (BitConverter.ToUInt32(buf, i) != EndOfCentralDirectory) continue;
                int commentLength = BitConverter.ToUInt16(buf, i + 20);
                if (i + 22 + commentLength == window) return len - window + i;
            }
            return null;
        }

        /// <summary>
        /// Var olan bir paketi sınar: her dosya sonuna kadar okunur, boyutu ve sağlama toplamı (CRC) karşılaştırılır.
        /// Sorunları döndürür; boşsa paket sağlam. Paket hiç açılamıyorsa hata fırlatır.
        /// </summary>
        public static List<string> Test(string zipPath, CleanContext ctx, out int files)
        {
            var problems = new List<string>();
            var buffer = new byte[1 << 16];
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Read, new UTF8Encoding(false)))
            {
                var entries = zip.Entries.Where(e => !e.FullName.EndsWith("/")).ToList();
                files = entries.Count;
                if (!entries.Any(e => e.FullName == ManifestEntry)) problems.Add(T("{0}: pakette yok", ManifestEntry));
                long total = Math.Max(1, entries.Sum(e => e.Length)), done = 0;
                int lastPercent = -1;
                foreach (var e in entries)
                {
                    try
                    {
                        var problem = ReadThrough(e, buffer, ctx);
                        if (problem != null) problems.Add(problem);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException)) { problems.Add(e.FullName + ": " + ex.Message); }
                    done += e.Length;
                    int percent = (int)(done * 100 / total);
                    if (percent != lastPercent) { lastPercent = percent; ctx.Progress?.Invoke(T("Yedek sınanıyor… %{0}", percent)); }
                }
            }
            return problems;
        }

        /// <summary>
        /// Girdiyi sonuna kadar okur; eksik ya da bozuksa sorunu, sağlamsa null döndürür. .NET Framework ZIP okurken CRC'ye
        /// bakmaz: sıkıştırılmadan duran bir fotoğrafın içi bozulsa hata vermezdi, bu yüzden burada hesaplanır.
        /// </summary>
        static string ReadThrough(ZipArchiveEntry e, byte[] buffer, CleanContext ctx)
        {
            long read = 0;
            uint crc = 0xFFFFFFFF;
            using (var s = e.Open())
                for (int n; (n = s.Read(buffer, 0, buffer.Length)) > 0;)
                {
                    ctx.Token.ThrowIfCancellationRequested();
                    read += n;
                    for (int i = 0; i < n; i++) crc = CrcTable[(crc ^ buffer[i]) & 0xFF] ^ (crc >> 8);
                }
            if (read != e.Length) return T("{0}: eksik okundu", e.FullName);
            return CrcField?.GetValue(e) is uint expected && expected != ~crc ? T("{0}: içeriği bozulmuş", e.FullName) : null;
        }

        /// <summary>Girdinin ZIP'te yazılı CRC'si; .NET Framework 4.8'de herkese açık değil.</summary>
        static readonly System.Reflection.FieldInfo CrcField =
            typeof(ZipArchiveEntry).GetField("_crc32", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
        {
            uint c = (uint)n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            return c;
        }).ToArray();

        /// <summary>
        /// Paketi baştan sona okur: her girdi açılıp sonuna kadar okunur (bozuk sıkıştırma hata verir) ve boyutu
        /// yedeklenen dosyanınkiyle karşılaştırılır; yedeklenen klasörde olup pakete hiç girmemiş dosya da sorundur.
        /// Sorunları döndürür; boşsa paket sağlam.
        /// </summary>
        public static List<string> Verify(string zipPath, string sourceFolder, CleanContext ctx)
        {
            var problems = new List<string>();
            var buffer = new byte[1 << 16];
            var root = LongPath.Of(sourceFolder).TrimEnd('\\') + "\\";
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Read, new UTF8Encoding(false)))
            {
                var entries = zip.Entries.Where(e => !e.FullName.EndsWith("/")).ToList();
                var names = new HashSet<string>(entries.Select(e => e.FullName), StringComparer.OrdinalIgnoreCase);
                foreach (var file in FileTree.Scan(sourceFolder).Files)
                {
                    var name = file.Substring(root.Length).Replace('\\', '/');
                    if (!names.Contains(name)) problems.Add(T("{0}: pakette yok", name));
                }
                long total = Math.Max(1, entries.Sum(e => e.Length)), done = 0;
                int lastPercent = -1;
                foreach (var e in entries)
                {
                    ctx.Token.ThrowIfCancellationRequested();
                    try
                    {
                        var problem = ReadThrough(e, buffer, ctx);
                        if (problem != null) problems.Add(problem);
                        var source = root + e.FullName.Replace('/', '\\');
                        if (File.Exists(source) && new FileInfo(source).Length != e.Length)
                            problems.Add(T("{0}: boyutu asıl dosyayla uyuşmuyor", e.FullName));
                    }
                    catch (Exception ex) { problems.Add(e.FullName + ": " + ex.Message); }
                    done += e.Length;
                    int percent = (int)(done * 100 / total);
                    if (percent != lastPercent) { lastPercent = percent; ctx.Progress?.Invoke(T("Yedek doğrulanıyor… %{0}", percent)); }
                }
            }
            return problems;
        }

        // ───────────── okuma ─────────────

        /// <summary>Yedekteki göreli yol, ZIP girdisi biçiminde (ileri eğik çizgi, sonda '/').</summary>
        public static string Prefix(string relative) => relative.Replace('\\', '/').Trim('/') + "/";

        /// <summary>
        /// Arşivden yalnız <paramref name="relative"/> altındakileri (ya da o dosyayı) <paramref name="dest"/>'e çıkarır.
        /// Arşivin dışına yazmaya çalışan girdiler ("../") atlanır.
        /// </summary>
        public static int ExtractPart(string zipPath, string relative, string dest, CleanContext ctx)
        {
            var prefix = Prefix(relative);
            var file = prefix.TrimEnd('/');
            var root = Path.GetFullPath(dest).TrimEnd('\\') + "\\";
            int count = 0;
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Read, new UTF8Encoding(false)))
            {
                foreach (var e in zip.Entries)
                {
                    ctx.Token.ThrowIfCancellationRequested();
                    if (!(e.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || e.FullName.Equals(file, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    var plain = Path.GetFullPath(Path.Combine(root, e.FullName.Replace('/', '\\')));
                    if (!plain.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                    // Önek, "../" denetimi normal yolla yapıldıktan sonra eklenir (önekli yolda ".." çözülmez).
                    var target = LongPath.Of(plain);
                    if (e.FullName.EndsWith("/")) { Directory.CreateDirectory(target); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    ExtractEntry(e, target, true);
                    count++;
                }
            }
            return count;
        }

        /// <summary>
        /// Arşivdeki bir dosyayı ya da klasörü (altındakilerle) <paramref name="destFolder"/>'ın içine, yedekteki üst
        /// klasörleri olmadan çıkarır: "klasorler/Belgeler/rapor.txt" → destFolder\rapor.txt. Var olan dosyanın üzerine
        /// yazmaz; adının sonuna " (2)" ekler. Çıkarılan dosya sayısını döndürür.
        /// </summary>
        public static int ExtractItem(string zipPath, string relative, string destFolder, CleanContext ctx)
        {
            var name = relative.TrimEnd('/');
            var parent = name.Contains('/') ? name.Substring(0, name.LastIndexOf('/') + 1) : "";
            var root = Path.GetFullPath(destFolder).TrimEnd('\\') + "\\";
            int count = 0;
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Read, new UTF8Encoding(false)))
            {
                foreach (var e in zip.Entries)
                {
                    ctx.Token.ThrowIfCancellationRequested();
                    if (!(e.FullName.Equals(name, StringComparison.OrdinalIgnoreCase) || e.FullName.StartsWith(name + "/", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    var plain = Path.GetFullPath(Path.Combine(root, e.FullName.Substring(parent.Length).Replace('/', '\\')));
                    if (!plain.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                    if (e.FullName.EndsWith("/")) { Directory.CreateDirectory(LongPath.Of(plain)); continue; }
                    var target = LongPath.Of(FreeName(plain));
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    ExtractEntry(e, target, false);
                    count++;
                }
            }
            return count;
        }

        /// <summary>Dosya varsa "ad (2).uzantı", "ad (3).uzantı"… ilk boş adı verir.</summary>
        static string FreeName(string path)
        {
            if (!File.Exists(LongPath.Of(path))) return path;
            var dir = Path.GetDirectoryName(path);
            var stem = Path.GetFileNameWithoutExtension(path);
            var ext = Path.GetExtension(path);
            for (int i = 2; ; i++)
            {
                var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
                if (!File.Exists(LongPath.Of(candidate))) return candidate;
            }
        }

        /// <summary>Arşivdeki girdi adları ve boyutları (bir kez okunur, sonra sorgulanır).</summary>
        public static List<(string name, long size)> List(string zipPath)
        {
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Read, new UTF8Encoding(false)))
                return zip.Entries.Select(e => (e.FullName, e.Length)).ToList();
        }
    }
}
