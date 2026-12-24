using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Kahya.Core;
using static Kahya.Core.Lang;

namespace Kahya
{
    /// <summary>Genel bakış sayfasındaki bir kutucuk. Level: good | warn | bad | info | wait.</summary>
    public sealed class HealthTile : INotifyPropertyChanged
    {
        public Action Open { get; set; }

        string _icon, _title, _value = "…", _detail = "", _level = "wait", _tooltip;
        public string Icon { get => _icon; set { _icon = value; Notify(nameof(Icon)); } }
        public string Title { get => _title; set { _title = value; Notify(nameof(Title)); } }
        public string Value { get => _value; set { _value = value; Notify(nameof(Value)); } }
        public string Detail { get => _detail; set { _detail = value; Notify(nameof(Detail)); } }
        public string Level { get => _level; set { _level = value; Notify(nameof(Level)); } }
        public string Tooltip { get => _tooltip; set { _tooltip = value; Notify(nameof(Tooltip)); } }

        public bool NeedsAttention => _level == "warn" || _level == "bad";

        public void Set(string value, string detail, string level)
        {
            Value = value;
            Detail = detail;
            Level = level;
        }

        public event PropertyChangedEventHandler PropertyChanged;
        void Notify(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    /// <summary>Genel bakıştaki öneri kartı: yapılacak bir şey ve onu yapan sayfaya giden düğme.</summary>
    public sealed class Suggestion
    {
        public string Key { get; set; }
        public string Icon { get; set; }
        public string Title { get; set; }
        public string Detail { get; set; }
        public string ActionText { get; set; }
        public Action Open { get; set; }
    }

    // Genel bakış: bilgisayarın durumu tek bakışta; her kutucuk ilgili sayfayı açar
    public partial class MainWindow
    {
        readonly ObservableCollection<HealthTile> _tiles = new ObservableCollection<HealthTile>();
        HealthTile _tDisk, _tClean, _tUpdates, _tLast, _tAuto, _tHealth, _tStartup, _tPrivacy, _tExtra;
        int _startupOn = -1;
        Task _bgUpdates;
        readonly ObservableCollection<Suggestion> _tips = new ObservableCollection<Suggestion>();
        long _oldDownloads = -1;
        double _batteryHealth = -1;
        DateTime? _lastAutoBackup;
        bool _backupChecked;
        BackupWatch.Alert _backupAlert;
        int _unusedCount;
        GrowthItem _topGrowth;
        long _unusedSize;
        bool _overviewRefreshing;

        void InitOverview()
        {
            HealthTile Tile(string icon, string title, Action open)
            {
                var t = new HealthTile { Icon = icon, Title = T(title), Open = open };
                _tiles.Add(t);
                return t;
            }
            _tDisk = Tile("", "Disk alanı", () => Tabs.SelectedItem = DiskTab);
            _tClean = Tile("", "Temizlenebilir", () => Tabs.SelectedItem = CleanTab);
            _tUpdates = Tile("", "Uygulama güncellemeleri", () => Tabs.SelectedItem = UpdatesTab);
            _tLast = Tile("", "Son bakım", () => Maintenance_Click(null, null));
            _tAuto = Tile("", "Otomatik bakım", () => Maintenance_Click(null, null));
            _tHealth = Tile("", "Disk sağlığı", () => Tabs.SelectedItem = ToolsTab);
            _tStartup = Tile("", "Açılışta başlayanlar", () => Tabs.SelectedItem = StartupTab);
            _tPrivacy = Tile("", "Gizlilik", () => Tabs.SelectedItem = PrivacyTab);
            _tExtra = Tile("", "Açık kalma süresi", () => Tabs.SelectedItem = ToolsTab);
            TileList.ItemsSource = _tiles;
            TipList.ItemsSource = _tips;
        }

        void Tip_Click(object sender, RoutedEventArgs e) =>
            ((sender as FrameworkElement)?.DataContext as Suggestion)?.Open?.Invoke();

        void TipDismiss_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as FrameworkElement)?.DataContext is Suggestion tip)) return;
            Settings.DismissedTips[tip.Key] = DateTime.Today;
            SaveSettings();
            _tips.Remove(tip);
        }

        /// <summary>Eldeki bilgilerden öneri kartlarını yeniden kurar; gizlenenler 14 gün çıkmaz.</summary>
        void RefreshTips()
        {
            var list = new System.Collections.Generic.List<Suggestion>();
            void Add(string key, string icon, string title, string detail, string action, Action open)
            {
                if (Settings.DismissedTips.TryGetValue(key, out var day) && day > DateTime.Today.AddDays(-14)) return;
                list.Add(new Suggestion { Key = key, Icon = icon, Title = title, Detail = detail, ActionText = action, Open = open });
            }

            if (_updatesChecked)
            {
                int n = _packages.Count(p => !p.IsIgnored);
                if (n > 0)
                    Add("updates", "", n == 1 ? T("1 uygulamanın yeni sürümü var") : T("{0} uygulamanın yeni sürümü var", n),
                        string.Join(", ", _packages.Where(p => !p.IsIgnored).Take(3).Select(p => p.Name)) + (n > 3 ? "…" : ""),
                        T("Güncelle"), () => Tabs.SelectedItem = UpdatesTab);
            }
            if (_backupChecked && Settings.AutoBackupMode == "off")
            {
                int days = _lastAutoBackup == null ? -1 : (int)(DateTime.Now - _lastAutoBackup.Value).TotalDays;
                if (days < 0 || days > 30)
                    Add("backup", "", days < 0 ? T("Düzenli yedeğin yok") : T("Son yedek {0} gün önce", days),
                        T("Masaüstü, Belgeler ve Resimler'i haftada bir kendiliğinden yedekleyebilirsin"),
                        T("Otomatik yedeği aç"), () => Tabs.SelectedItem = AutoBackupTab);
            }
            if (_backupChecked && Settings.AutoBackupMode != "off" && _backupAlert != null)
                Add(_backupAlert.Key, "\uE7BA", _backupAlert.Title, _backupAlert.Detail, T("Yedeğe bak"), () => Tabs.SelectedItem = AutoBackupTab);
            if (_oldDownloads >= 500L * 1024 * 1024)
                Add("downloads", "", T("İndirilenler'de {0} eski dosya var", Format.Bytes(_oldDownloads)),
                    T("3 aydan eski kurulum dosyaları ve arşivler"), T("Göz at"), () => Tabs.SelectedItem = DownloadsTab);
            if (_unusedCount >= 3)
                Add("unused", "\uE74C", T("{0} programı 3 aydır açmadın", _unusedCount),
                    _unusedSize > 0 ? T("Toplam {0} yer kaplıyorlar; kullanmıyorsan kaldırabilirsin", Format.Bytes(_unusedSize))
                                    : T("Kullanmıyorsan kaldırabilirsin"),
                    T("Göz at"), ShowUnusedPrograms);
            if (_topGrowth != null)
                Add("growth:" + _topGrowth.Path, "\uE9F9", T("{0} klasörü {1} büyüdü", _topGrowth.Name, Format.Bytes(_topGrowth.Delta)),
                    T("Son iki disk taraması arasında · {0}", _topGrowth.Path), T("Göz at"), () => Tabs.SelectedItem = DiskTab);
            if (_batteryHealth >= 0 && _batteryHealth < 80)
                Add("battery", "", T("Pil kapasitesi {0}'e düştü", Format.Percent(_batteryHealth)),
                    _batteryHealth < 60 ? T("Pil eskimiş; şarjı eskisinden çok daha kısa sürer, değiştirmeyi düşünebilirsin")
                                        : T("Pil yıprandıkça şarj süresi kısalır; ayrıntılar Durum sayfasında"),
                    T("Ayrıntılar"), () => Tabs.SelectedItem = ToolsTab);

            if (list.Select(t => t.Key).SequenceEqual(_tips.Select(t => t.Key)) &&
                list.Select(t => t.Title).SequenceEqual(_tips.Select(t => t.Title))) return;
            _tips.Clear();
            foreach (var t in list) _tips.Add(t);
        }

        /// <summary>Önerilerin yavaş bilgileri: eski indirilenler ve son otomatik yedek.</summary>
        async Task RefreshTipDataAsync()
        {
            var target = _backupTarget;
            var mode = Settings.AutoBackupMode;
            var (old, last, alert, unused) = await Task.Run(() =>
            {
                long size = 0;
                try { size = DownloadsFinder.Find(DownloadsFinder.Folder, 90).Sum(d => d.Size); } catch { }
                var apps = new System.Collections.Generic.List<InstalledApp>();
                try { apps = InstalledApps.Load(); AppUsage.Apply(apps); apps = apps.Where(a => a.IsUnused).ToList(); } catch { }
                try
                {
                    var root = System.IO.Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
                    var cur = DiskCache.Load(root);
                    var prev = DiskCache.Load(root, previous: true);
                    _topGrowth = cur != null && prev != null && prev.ScannedAt < cur.ScannedAt
                        ? DiskGrowth.Compare(prev.Root, cur.Root, 1).FirstOrDefault(g => g.Delta >= 2L * 1024 * 1024 * 1024)
                        : null;
                }
                catch { _topGrowth = null; }
                BackupWatch.Alert problem = null;
                try { if (mode != "off") problem = BackupWatch.Check(target, mode); } catch { }
                return (size, AutoBackup.Latest(target), problem, apps);
            });
            _unusedCount = unused.Count;
            _unusedSize = unused.Where(a => a.Size > 0).Sum(a => a.Size);
            _oldDownloads = old;
            _lastAutoBackup = last;
            _backupAlert = alert;
            _backupChecked = true;
        }

        void Tile_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
            ((sender as FrameworkElement)?.DataContext as HealthTile)?.Open?.Invoke();

        async void OverviewRefresh_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            _updatesChecked = false;
            await AnalyzeAsync();
            await RefreshOverviewAsync(full: true);
        }

        /// <summary>
        /// Kutucukları günceller. full: yavaş kontrolleri de yapar (disk sağlığı, güncellemeler, başlangıç, gizlilik);
        /// değilse sadece eldeki bilgilerle yeniler (sayfaya her dönüşte).
        /// </summary>
        async Task RefreshOverviewAsync(bool full)
        {
            RefreshQuickTiles();
            if (!full || _overviewRefreshing) return;
            _overviewRefreshing = true;
            try
            {
                var tasks = new[]
                {
                    RefreshScheduleTileAsync(),
                    RefreshHealthTileAsync(),
                    RefreshStartupAndBootAsync(),
                    RefreshPrivacyTileAsync(),
                    RefreshExtraTileAsync(),
                    RefreshTipDataAsync(),
                    _updatesChecked ? Task.CompletedTask : (_bgUpdates = BackgroundUpdatesAsync()),
                };
                await Task.WhenAll(tasks);
            }
            finally
            {
                _overviewRefreshing = false;
            }
            RefreshQuickTiles();
        }

        /// <summary>Bellekte zaten olan bilgilerden hesaplananlar ve üstteki özet.</summary>
        void RefreshQuickTiles()
        {
            // Disk alanı
            var (free, total) = SystemDrive.Space();
            if (total > 0)
            {
                double pct = free * 100.0 / total;
                var letter = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)).TrimEnd('\\');
                _tDisk.Set(T("{0} boş", Format.Bytes(free)), T("{0} diskinin {1} kadarı boş · toplam {2}", letter, Format.Percent(pct), Format.Bytes(total)),
                           pct < 10 ? "bad" : pct < 20 ? "warn" : "good");
            }

            // Temizlenebilir
            if (_items.Any(i => i.Size >= 0))
            {
                long clean = _items.Where(i => i.IsChecked && i.Size > 0).Sum(i => i.Size);
                int locked = _items.Count(i => i.Locked);
                _tClean.Set(Format.Bytes(clean),
                            locked > 0 ? T("{0} kategori yönetici ister", locked) : T("Temizlik sekmesinde seçili olanlar"),
                            clean > 2L * 1024 * 1024 * 1024 ? "warn" : "good");
            }
            else
            {
                _tClean.Set(T("taranıyor…"), "", "wait");
            }

            // Güncellemeler
            if (_updatesChecked)
            {
                int n = _packages.Count(p => !p.IsIgnored);
                _tUpdates.Set(n == 0 ? T("Güncel") : n.ToString(),
                              n == 0 ? T("Bütün uygulamalar güncel") : T("uygulamanın yeni sürümü var"), n == 0 ? "good" : "warn");
            }

            // Son bakım
            var last = History.Load().FirstOrDefault(h => h.Kind != "change");
            if (last == null)
            {
                _tLast.Set(T("Hiç yapılmadı"), T("Tek tıkla bakımı başlatmak için tıkla"), "warn");
            }
            else
            {
                int days = (int)(DateTime.Now.Date - last.Date.Date).TotalDays;
                _tLast.Set(days == 0 ? T("Bugün") : days == 1 ? T("Dün") : T("{0} gün önce", days),
                           $"{last.KindText} · {last.Details}", days > 30 ? "warn" : "good");
            }

            RefreshTips();

            // Özet
            bool waiting = _tiles.Any(t => t.Level == "wait");
            var attention = _tiles.Where(t => t.NeedsAttention).ToList();
            if (attention.Count == 0)
            {
                OverviewIcon.Text = waiting ? "" : "";
                OverviewIcon.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, waiting ? "Muted" : "Good");
                OverviewTitle.Text = waiting ? T("Kontrol ediliyor…") : T("Bilgisayarın iyi durumda");
                OverviewSub.Text = waiting ? "" : T("Bakılacak bir şey yok. Ara sıra tek tıkla bakım yapmak yeterli.");
            }
            else
            {
                OverviewIcon.Text = "";
                OverviewIcon.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, attention.Any(t => t.Level == "bad") ? "Bad" : "Warn");
                OverviewTitle.Text = attention.Count == 1 ? T("Göz atman gereken 1 şey var") : T("Göz atman gereken {0} şey var", attention.Count);
                OverviewSub.Text = string.Join(" · ", attention.Select(t => t.Title)) + (waiting ? "  ·  " + T("diğerleri kontrol ediliyor…") : "");
            }
        }

        async Task RefreshScheduleTileAsync()
        {
            bool exists = await Task.Run(() => { try { return Scheduler.Exists(); } catch { return false; } });
            _tAuto.Set(exists ? T("Açık") : T("Kapalı"),
                       exists ? Scheduler.Describe(Settings.ScheduleMode, Settings.ScheduleDay, Settings.ScheduleHour) : T("Ayarlamak için tıkla"),
                       exists ? "good" : "warn");
        }

        async Task RefreshHealthTileAsync()
        {
            try
            {
                var disks = await Task.Run(() => SystemCare.DiskHealth(new CleanContext(_ => { }, CancellationToken.None)));
                var bad = disks.Where(d => d.AtRisk).ToList();
                if (disks.Count == 0)
                    _tHealth.Set("—", T("Diskler sağlık bilgisi vermiyor"), "info");
                else if (bad.Count == 0)
                    _tHealth.Set(T("Sağlıklı"), disks.Count == 1 ? disks[0].Name : T("{0} diskin hepsi sağlıklı", disks.Count), "good");
                else
                    _tHealth.Set(T("Dikkat"), $"{bad[0].Name}: {bad[0].RiskText}", "bad");
            }
            catch
            {
                _tHealth.Set("—", T("Disk bilgisi okunamadı"), "info");
            }
        }

        async Task RefreshStartupTileAsync()
        {
            try
            {
                int on = _startupLoaded ? _startup.Count(s => s.IsEnabled)
                                        : await Task.Run(() => StartupManager.Load().Count(s => s.IsEnabled));
                _startupOn = on;
                _tStartup.Title = T("Açılışta başlayanlar");
                _tStartup.Set(on.ToString(), T("uygulama Windows açılırken başlıyor"), on > 8 ? "warn" : "good");
                _tStartup.Tooltip = on > 8 ? T("Çok uygulama açılışı yavaşlatır; kullanmadıklarını kapat.") : null;
            }
            catch
            {
                _tStartup.Set("—", "", "info");
            }
        }

        async Task RefreshPrivacyTileAsync()
        {
            var list = _privacyLoaded ? _privacy : await Task.Run(() => Privacy.Load());
            int left = list.Count(p => p.Recommended && !p.IsApplied);
            _tPrivacy.Set(left == 0 ? T("Tamam") : T("{0} öneri", left),
                          left == 0 ? T("Önerilen ayarların hepsi uygulanmış") : T("reklam/öneri ayarı hâlâ açık"), left == 0 ? "good" : "warn");
        }

        /// <summary>
        /// Son açılışın süresi (masaüstü görünene kadar) ve son 30 günün ortalamasına göre değişim. Ölçümler yalnızca
        /// yönetici olarak okunabildiği için yöneticiyken kaydedilir; normalde kayıttan gösterilir.
        /// </summary>
        /// <remarks>
        /// Ayrı kutucuk değil: "Açılışta başlayanlar" kutucuğu ölçüm varsa "Açılış süresi"ne dönüşür ve başlayan uygulama
        /// sayısını alt satırda gösterir (ikisi aynı sorunun cevabı: bilgisayar neden geç açılıyor?).
        /// </remarks>
        async Task RefreshStartupAndBootAsync()
        {
            await RefreshStartupTileAsync();
            try { await RefreshBootTileAsync(); } catch { }
        }

        async Task RefreshBootTileAsync()
        {
            var (times, slow) = await Task.Run(() =>
            {
                BootTimes.Record();
                return (BootTimes.LoadTimes(), BootTimes.Slowest());
            });
            if (times.Count == 0)
            {
                if (!Elevation.IsAdmin)
                    _tStartup.Tooltip = (_tStartup.Tooltip != null ? _tStartup.Tooltip + "\n\n" : "") +
                        T("Görmek için Kahya'yı bir kez yönetici olarak aç.");
                return;
            }

            var last = times[times.Count - 1];
            var month = times.Where(t => t.Date >= DateTime.Now.AddDays(-30) && t != last).ToList();
            double sec = last.MainPathMs / 1000.0;
            string detail;
            string level = sec > 90 ? "bad" : sec > 45 ? "warn" : "good";
            if (month.Count >= 3)
            {
                double avg = month.Average(t => t.MainPathMs) / 1000.0, diff = sec - avg;
                detail = Math.Abs(diff) < 3 ? T("Son 30 günün ortalamasıyla aynı ({0:0} sn)", avg)
                       : diff > 0 ? T("Ortalamadan {0:0} sn yavaş (ortalama {1:0} sn)", diff, avg)
                       : T("Ortalamadan {0:0} sn hızlı (ortalama {1:0} sn)", -diff, avg);
                if (diff > 15 && diff > avg * 0.3 && level == "good") level = "warn";
            }
            else detail = T("Masaüstü görünene kadar · {0:dd.MM HH:mm}", last.Date);

            // Açılışta başlayan uygulama çok olması da uyarı sebebi; ikisinin kötü olanı geçerli.
            if (_tStartup.Level == "warn" && level == "good") level = "warn";
            var startupText = _startupOn >= 0 ? T("{0} uygulama açılışta başlıyor", _startupOn) : null;

            _tStartup.Title = T("Açılış süresi");
            _tStartup.Set(T("{0:0} sn", sec), startupText != null ? detail + " · " + startupText : detail, level);
            _tStartup.Tooltip = T("Masaüstü görünene kadar geçen süre. Tamamen hazır olana kadar: {0:0} sn.", last.TotalMs / 1000.0) +
                (slow.Count == 0 ? "" : "\n\n" + T("Son 30 günde açılışı en çok yavaşlatanlar:") + "\n" +
                  string.Join("\n", slow.Select(x => T("• {0} (+{1:0.0} sn, {2} kez)", x.name, x.avgMs / 1000.0, x.count))));
        }

        /// <summary>Dizüstünde pil sağlığı, masaüstünde bilgisayarın ne zamandır açık olduğu.</summary>
        async Task RefreshExtraTileAsync()
        {
            var batteries = await Task.Run(() => { try { return Battery.Read(); } catch { return new System.Collections.Generic.List<BatteryInfo>(); } });
            if (batteries.Count > 0)
            {
                var b = batteries[0];
                _batteryHealth = b.Health;
                _tExtra.Icon = "";
                _tExtra.Title = T("Pil sağlığı");
                _tExtra.Set(b.HealthText, T("Yeniyken olan kapasitesine göre"), b.Health < 0 ? "info" : b.Healthy ? "good" : "warn");
                return;
            }
            var up = AppInfo.UptimeSpan;
            _tExtra.Set(AppInfo.Uptime(), up.TotalDays >= 7 ? T("Uzun süredir yeniden başlatılmadı; yeniden başlatmak iyi gelebilir") : T("Son açılıştan beri"),
                        up.TotalDays >= 7 ? "warn" : "good");
        }

        /// <summary>Güncellemeleri arayüzü kilitlemeden kontrol eder; Güncellemeler sekmesi de bu sonucu kullanır.</summary>
        async Task BackgroundUpdatesAsync()
        {
            _tUpdates.Set(T("kontrol ediliyor…"), "", "wait");
            try
            {
                var list = await Task.Run(() =>
                {
                    if (!Winget.IsInstalled()) return null;
                    return Winget.ListUpgrades(new CleanContext(_ => { }, CancellationToken.None));
                });
                if (list == null)
                {
                    _tUpdates.Set("—", T("winget yüklü değil"), "info");
                    return;
                }
                if (_updatesChecked || _busy) return; // bu arada elle kontrol edildi
                ShowPackages(list);
                FetchSizesInBackground(_packages.ToList());
            }
            catch (Exception ex)
            {
                _tUpdates.Set("—", ex.Message, "info");
            }
        }
    }
}
