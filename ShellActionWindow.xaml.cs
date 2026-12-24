using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Kahya.Core;
using static Kahya.Core.Lang;

namespace Kahya
{
    /// <summary>
    /// Sağ tık menüsünden açılan küçük pencere (ana pencere açılmaz, yönetici izni istenmez): klasör boyutu, dosyayı
    /// kullanan programlar, kalıcı silme, klasör yedeği ve klasör yedeğini yerine koyma.
    /// </summary>
    public partial class ShellActionWindow : Window
    {
        readonly string _path;
        readonly CancellationTokenSource _cts = new CancellationTokenSource();
        Func<Task> _primary, _secondary;

        ShellActionWindow(string path)
        {
            InitializeComponent();
            Lang.TranslateTree(this);
            SourceInitialized += (s, e) => TitleBar.Apply(this);
            Closed += (s, e) => _cts.Cancel();
            _path = path;
            PathText.Text = path;
            PathText.ToolTip = path;
        }

        /// <summary>Komut satırından gelen işlemi çalıştırır; pencere kapanınca döner.</summary>
        public static void Run(string action, string path)
        {
            var w = new ShellActionWindow(path);
            w.Loaded += async (s, e) =>
            {
                try
                {
                    switch (action)
                    {
                        case "--shell-size": await w.SizeAsync(); break;
                        case "--shell-lock": await w.LockAsync(); break;
                        case "--shell-delete": w.Delete(); break;
                        case "--shell-backup": w.Backup(); break;
                        case "--shell-autobackup": await w.AutoBackupAddAsync(); break;
                        case "--folder-restore": w.FolderRestore(); break;
                    }
                }
                catch (Exception ex) { w.Show(T("Bir sorun çıktı"), Format.Error(ex), ""); }
            };
            w.ShowDialog();
        }

        CleanContext Context() => new CleanContext(_ => { }, _cts.Token) { Progress = m => Dispatcher.BeginInvoke(new Action(() => MessageText.Text = m)) };

        void Show(string title, string message, string icon, bool busy = false)
        {
            TitleText.Text = title;
            MessageText.Text = message;
            MessageText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
            IconText.Text = icon;
            Bar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            PrimaryBtn.Visibility = SecondaryBtn.Visibility = Visibility.Collapsed;
            Choices.Visibility = Visibility.Collapsed;
        }

        void Primary(string text, Func<Task> action, bool danger = false)
        {
            PrimaryBtn.Content = text;
            PrimaryBtn.Visibility = Visibility.Visible;
            if (danger) PrimaryBtn.SetResourceReference(BackgroundProperty, "Bad");
            _primary = action;
        }

        void Secondary(string text, Func<Task> action)
        {
            SecondaryBtn.Content = text;
            SecondaryBtn.Visibility = Visibility.Visible;
            _secondary = action;
        }

        async void Primary_Click(object sender, RoutedEventArgs e) { if (_primary != null) await Guard(_primary); }
        async void Secondary_Click(object sender, RoutedEventArgs e) { if (_secondary != null) await Guard(_secondary); }
        void Close_Click(object sender, RoutedEventArgs e) => Close();

        async Task Guard(Func<Task> action)
        {
            try { await action(); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Show(T("Bir sorun çıktı"), Format.Error(ex), ""); }
        }

        void ShowList(IEnumerable<Tuple<string, string>> rows)
        {
            List.ItemsSource = rows.ToList();
            ListScroll.Visibility = Visibility.Visible;
        }

        // ───────────── boyut ─────────────

        async Task SizeAsync()
        {
            Show(T("Boyut hesaplanıyor…"), "", "", busy: true);
            var r = await Task.Run(() => DiskScanner.Scan(_path, n => Dispatcher.BeginInvoke(new Action(() => MessageText.Text = T("{0:N0} klasör tarandı", n))), _cts.Token));
            var root = r.Root;
            Show(T("{0} · {1}", Path.GetFileName(_path.TrimEnd('\\')), Format.Bytes(root.Size)),
                 T("{0:N0} alt klasör · bu klasörde doğrudan {1:N0} dosya", Math.Max(0, r.Folders - 1), root.FileCount) +
                 (r.Inaccessible > 0 ? " · " + T("{0:N0} korumalı klasöre erişilemedi", r.Inaccessible) : ""), "");
            var rows = (root.Children ?? new List<DirNode>()).OrderByDescending(c => c.Size).Take(10)
                .Select(c => Tuple.Create(c.Name, Format.Bytes(c.Size))).ToList();
            if (root.FilesSize > 0) rows.Add(Tuple.Create(T("Bu klasördeki dosyalar"), Format.Bytes(root.FilesSize)));
            ShowList(rows);
            Primary(T("Gezgin'de aç"), () => { Process.Start("explorer.exe", $"\"{_path}\""); Close(); return Task.CompletedTask; });
        }

        // ───────────── kilit ─────────────

        async Task LockAsync()
        {
            Show(T("Bakılıyor…"), "", "", busy: true);
            var list = await Task.Run(() => FileLocks.Find(_path));
            list = list.Where(p => p.Pid != Process.GetCurrentProcess().Id).ToList();
            if (list.Count == 0)
            {
                Show(T("Hiçbir program kullanmıyor"), T("Şu an bu dosyayı açık tutan bir program görünmüyor. Hâlâ silinemiyorsa birkaç saniye bekleyip tekrar dene ya da bilgisayarı yeniden başlat."), "");
                return;
            }
            Show(T("{0} program kullanıyor", list.Count), T("Kapatırsan kaydedilmemiş işin kaybolabilir. Windows'un kendi parçaları kapatılmaz."), "");
            ShowList(list.Select(p => Tuple.Create(p.Name, p.IsCritical ? T("Windows · kapatılmaz") : p.IsService ? T("hizmet") : "PID " + p.Pid)));
            if (list.Any(p => !p.IsCritical))
                Primary(T("Programları kapat"), async () =>
                {
                    Show(T("Kapatılıyor…"), "", "", busy: true);
                    int n = await Task.Run(() => FileLocks.Close(list));
                    Show(T("{0} program kapatıldı", n), T("Artık dosyayı silebilir ya da taşıyabilirsin."), "");
                }, danger: true);
        }

        // ───────────── kalıcı silme ─────────────

        void Delete()
        {
            var full = Path.GetFullPath(_path).TrimEnd('\\');
            bool isDir = Directory.Exists(full);
            if (Path.GetPathRoot(full).TrimEnd('\\').Equals(full, StringComparison.OrdinalIgnoreCase) || (isDir ? SafePaths.IsBlocked(full) || SafePaths.HoldsPersonalFolders(full) : SafePaths.IsBlockedFile(full)))
            {
                Show(T("Bu silinemez"), T("Sürücülerin kökü, Windows ve program klasörleri, Masaüstü ve Belgeler gibi ana klasörler buradan silinmez."), "");
                return;
            }
            Show(T("Kalıcı olarak silinsin mi?"),
                 T("{0} Geri Dönüşüm Kutusu'na gitmeden silinecek; geri alınamaz.", Path.GetFileName(full)), "");
            Primary(T("Kalıcı sil"), async () =>
            {
                Show(T("Siliniyor…"), "", "", busy: true);
                try
                {
                    await Task.Run(() => FileTree.Delete(full));
                    Show(T("Silindi"), "", "");
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    Show(T("Silinemedi"), (ex.HResult & 0xFFFF) == 32 || (ex.HResult & 0xFFFF) == 33
                        ? T("Dosya başka bir programda açık. Hangi program olduğuna bakıp kapatabilirsin.")
                        : ex is UnauthorizedAccessException ? T("Bu dosyayı silmeye iznin yok (yönetici gerekebilir).") : Format.Error(ex), "");
                    Secondary(T("Hangi program kullanıyor?"), LockAsync);
                }
            }, danger: true);
        }

        // ───────────── klasör yedeği ─────────────

        void Backup()
        {
            var package = FolderBackup.SuggestedPath(_path);
            Show(T("Klasörü yedekle"),
                 T("Yedek tek bir .kahya dosyası olur: {0}\n\nÇift tıklayınca Kahya klasörü eski yerine geri koyar. İçi ZIP; 7-Zip de açar.", package), "");
            Primary(T("Yedekle"), () => DoBackupAsync(package));
            Secondary(T("Başka yere…"), () =>
            {
                var dialog = new Microsoft.Win32.SaveFileDialog
                {
                    FileName = Path.GetFileName(package),
                    InitialDirectory = Path.GetDirectoryName(package),
                    Filter = T("Kahya yedeği") + " (*.kahya)|*.kahya",
                };
                return dialog.ShowDialog(this) == true ? DoBackupAsync(dialog.FileName) : Task.CompletedTask;
            });
        }

        async Task DoBackupAsync(string package)
        {
            Show(T("Yedekleniyor…"), "", "", busy: true);
            var skipped = await Task.Run(() => FolderBackup.Create(_path, package, Context()));
            var text = package;
            if (skipped.Count > 0)
                text += "\n\n⚠ " + T("{0} öğe yedeğe girmedi (açık bir programda ya da erişilemiyor):", skipped.Count) + "\n" +
                        string.Join("\n", skipped.Take(5)) + (skipped.Count > 5 ? "\n…" : "");
            // Görünür bağlantılar: kullanıcı içindekileri de yedeklendi sanmasın. (Belgeler'deki gizli "Müziğim" gibi olanlar söylenmez.)
            var links = await Task.Run(() => FileTree.Scan(_path).Links.Where(l => (File.GetAttributes(l) & FileAttributes.Hidden) == 0).ToList());
            if (links.Count > 0)
                text += "\n\n" + T("Başka yere giden {0} bağlantı klasörünün içi yedeğe girmedi.", links.Count);
            Show(T("Yedek hazır"), text, "");
            Primary(T("Klasörde göster"), () => { Process.Start("explorer.exe", $"/select,\"{package}\""); Close(); return Task.CompletedTask; });
        }

        // ───────────── otomatik yedeğe ekleme ─────────────

        const long BigFolder = 5L * 1024 * 1024 * 1024;
        const long BigForCloud = 1L * 1024 * 1024 * 1024;

        async Task AutoBackupAddAsync()
        {
            var full = Path.GetFullPath(_path).TrimEnd('\\');
            if (!Directory.Exists(full)) { Show(T("Klasör bulunamadı"), "", ""); return; }
            if (full.StartsWith(@"\\") || Path.GetPathRoot(full).TrimEnd('\\').Equals(full, StringComparison.OrdinalIgnoreCase) || SafePaths.IsBlocked(full))
            {
                Show(T("Bu klasör eklenemez"), T("Sürücülerin kökü, ağ klasörleri, Windows ve program klasörleri otomatik yedeğe eklenmez."), "");
                return;
            }
            var own = AutoBackup.Extras().FirstOrDefault(x => x.Path.Equals(full, StringComparison.OrdinalIgnoreCase));
            var covered = AutoBackup.CoveredBy(full);
            if (own != null || covered != null)
            {
                Show(T("Zaten otomatik yedekte"), own != null ? T("Bu klasör her otomatik yedekte alınıyor.") : T("{0} içinde olduğu için zaten yedekleniyor.", covered), "");
                if (own != null)
                    Primary(T("Otomatik yedekten çıkar"), () =>
                    {
                        AutoBackup.RemoveExtra(own.Source);
                        Show(T("Çıkarıldı"), T("Önceki yedeklerdeki kopyası silinmedi."), "");
                        return Task.CompletedTask;
                    });
                return;
            }

            Show(T("Boyut hesaplanıyor…"), "", "", busy: true);
            var target = Settings.BackupTarget ?? MainWindow.DefaultBackupTarget();
            var (size, total, free) = await Task.Run(() =>
            {
                long s = FormatBackup.FolderSize(full);
                // Bu klasörün içinde kalan, daha önce eklenmiş klasörler eklenince çıkarılır: iki kez sayılmasın.
                long inside = AutoBackup.Extras().Where(x => AutoBackup.IsInside(x.Path, full) && Directory.Exists(x.Path)).Sum(x => FormatBackup.FolderSize(x.Path));
                long t = AutoBackup.EstimateSize() - inside + s;
                long f = -1;
                try { f = new DriveInfo(Path.GetPathRoot(target)).AvailableFreeSpace; } catch { }
                return (s, t, f);
            });

            var lines = new List<string>
            {
                T("Bu klasör: {0}", Format.Bytes(size)),
                T("Her otomatik yedek en fazla {0} olur; son {1} yedek en fazla {2} yer tutar.", Format.Bytes(total), AutoBackup.Keep, Format.Bytes(total * AutoBackup.Keep)),
                free >= 0 ? T("Yedek yeri: {0} · {1} boş", target, Format.Bytes(free)) : T("Yedek yeri: {0} (şu an takılı değil)", target),
            };
            if (size > BigFolder) lines.Add("⚠ " + T("Büyük bir klasör: her yedekte baştan kopyalanır, yedek uzun sürer."));
            if (free >= 0 && total * AutoBackup.Keep > free) lines.Add("⚠ " + T("Yedek yerinde {0} yedeğe yetecek yer yok.", AutoBackup.Keep));
            if (Settings.AutoBackupMode == "off") lines.Add(T("Otomatik yedek şu an kapalı. Açmak için: Kahya › Yedekleme › Otomatik yedek."));
            Show(T("Otomatik yedeğe eklensin mi?"), string.Join("\n", lines), "");

            // Bulut kopyası açıksa ve klasör büyükse sorulur: ücretsiz bulut kotaları küçük.
            bool noCloud = false;
            if (Settings.AutoBackupCloud != null && size > BigForCloud)
            {
                noCloud = true;
                Choices.Children.Clear();
                foreach (var (value, text) in new[] { (true, T("Bulut kopyasına girmesin (yalnız yedek yerinde dursun)")),
                                                      (false, T("Bulut kopyasına da girsin")) })
                {
                    var rb = new RadioButton { Content = text, IsChecked = value == noCloud, Margin = new Thickness(0, 4, 0, 4), GroupName = "cloud" };
                    rb.SetResourceReference(ForegroundProperty, "Text");
                    var captured = value;
                    rb.Checked += (s, e) => noCloud = captured;
                    Choices.Children.Add(rb);
                }
                Choices.Visibility = Visibility.Visible;
            }

            Primary(T("Ekle"), () =>
            {
                AutoBackup.AddExtra(full, noCloud);
                Show(T("Eklendi"), Settings.AutoBackupMode == "off"
                    ? T("Otomatik yedek açılınca alınacak. Açmak için: Kahya › Yedekleme › Otomatik yedek.")
                    : T("Bir sonraki otomatik yedekte alınacak."), "");
                return Task.CompletedTask;
            });
        }

        // ───────────── klasör yedeğini yerine koyma ─────────────

        void FolderRestore()
        {
            var info = FolderBackup.Read(_path);
            if (info == null) { Show(T("Bu bir klasör yedeği değil"), "", ""); return; }
            var target = info.Target;
            bool exists = Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any();
            Show(T("{0} klasörünü geri yükle", info.Name),
                 T("Yedek {0:dd.MM.yyyy HH:mm} tarihinde alınmış. Yeri: {1}", info.Date, target) +
                 (exists ? "\n\n" + T("Bu klasör hâlâ duruyor. Ne yapılsın?") : ""), "");
            string mode = exists ? "newer" : "replace";
            if (exists)
            {
                Choices.Children.Clear();
                foreach (var (m, text) in new[] { ("newer", T("Sadece yedekteki daha yeni ve eksik dosyaları al")),
                                                 ("replace", T("Tamamen yedektekiyle değiştir (fazlalar Geri Dönüşüm Kutusu'na)")),
                                                 ("copy", T("Yanına ayrı bir klasör olarak aç")) })
                {
                    var rb = new RadioButton { Content = text, IsChecked = m == mode, Margin = new Thickness(0, 4, 0, 4), GroupName = "mode" };
                    rb.SetResourceReference(ForegroundProperty, "Text");
                    var captured = m;
                    rb.Checked += (s, e) => mode = captured;
                    Choices.Children.Add(rb);
                }
                Choices.Visibility = Visibility.Visible;
            }
            Primary(T("Geri yükle"), () => DoRestoreAsync(target, () => mode));
            Secondary(T("Başka yere…"), () =>
            {
                using (var dialog = new System.Windows.Forms.FolderBrowserDialog { Description = T("Yedeğin açılacağı yeri seç") })
                    return dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK
                        ? DoRestoreAsync(Path.Combine(dialog.SelectedPath, info.Name), () => "copy")
                        : Task.CompletedTask;
            });
        }

        async Task DoRestoreAsync(string target, Func<string> mode)
        {
            var m = mode();
            Show(T("Geri yükleniyor…"), "", "", busy: true);
            var kept = new List<string>();
            var written = await Task.Run(() => FolderBackup.Restore(_path, target, m, Context(), kept));
            Show(T("Geri yüklendi"), written + (kept.Count == 0 ? "" : "\n\n" +
                 T("{0} dosyaya dokunulmadı: yedekte yok, yedekte boş ya da başka yere giden bir bağlantının içinde.", kept.Count) + "\n" +
                 string.Join("\n", kept.Take(5)) + (kept.Count > 5 ? "\n…" : "")), "");
            Primary(T("Klasörü aç"), () => { Process.Start("explorer.exe", $"\"{written}\""); Close(); return Task.CompletedTask; });
        }
    }
}
