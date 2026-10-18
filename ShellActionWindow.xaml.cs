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
            if (Path.GetPathRoot(full).TrimEnd('\\').Equals(full, StringComparison.OrdinalIgnoreCase) || (isDir ? SafePaths.IsBlocked(full) : SafePaths.IsBlockedFile(full)))
            {
                Show(T("Bu silinemez"), T("Sürücülerin kökü, Windows ve program klasörleri buradan silinmez."), "");
                return;
            }
            Show(T("Kalıcı olarak silinsin mi?"),
                 T("{0} Geri Dönüşüm Kutusu'na gitmeden silinecek; geri alınamaz.", Path.GetFileName(full)), "");
            Primary(T("Kalıcı sil"), async () =>
            {
                Show(T("Siliniyor…"), "", "", busy: true);
                try
                {
                    await Task.Run(() =>
                    {
                        if (isDir)
                        {
                            foreach (var f in Directory.GetFiles(LongPath.Of(full), "*", SearchOption.AllDirectories))
                                File.SetAttributes(f, FileAttributes.Normal);
                            Directory.Delete(LongPath.Of(full), true);
                        }
                        else
                        {
                            File.SetAttributes(LongPath.Of(full), FileAttributes.Normal);
                            File.Delete(LongPath.Of(full));
                        }
                    });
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
            Show(T("Yedek hazır"), package + (skipped.Count > 0 ? "\n\n" + T("{0} dosya kullanımda olduğu için yedeğe girmedi.", skipped.Count) : ""), "");
            Primary(T("Klasörde göster"), () => { Process.Start("explorer.exe", $"/select,\"{package}\""); Close(); return Task.CompletedTask; });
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
            var written = await Task.Run(() => FolderBackup.Restore(_path, target, m, Context()));
            Show(T("Geri yüklendi"), written, "");
            Primary(T("Klasörü aç"), () => { Process.Start("explorer.exe", $"\"{written}\""); Close(); return Task.CompletedTask; });
        }
    }
}
