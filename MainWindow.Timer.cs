using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Kahya.Core;
using static Kahya.Core.Lang;

namespace Kahya
{
    // Windows ayarları › Güç › Zamanlayıcı: indirme bitince ya da belli süre sonra kapat / uyut (Core/PowerTimer.cs)
    public partial class MainWindow
    {
        string _timerWhen = "download", _timerAction = "shutdown";
        PowerTimer _timer;
        DispatcherTimer _timerTick;

        void InitTimer()
        {
            MarkSeg(TimerWhenPanel, b => (string)b.Tag == _timerWhen);
            MarkSeg(TimerActionPanel, b => (string)b.Tag == _timerAction);
        }

        void TimerWhen_Click(object sender, RoutedEventArgs e)
        {
            if (_timer != null) return;
            _timerWhen = (string)((Button)sender).Tag;
            InitTimer();
        }

        void TimerAction_Click(object sender, RoutedEventArgs e)
        {
            if (_timer != null) return;
            _timerAction = (string)((Button)sender).Tag;
            InitTimer();
        }

        void Timer_Click(object sender, RoutedEventArgs e)
        {
            if (_timer != null) { StopTimer(T("Zamanlayıcı durduruldu.")); return; }
            _timer = new PowerTimer
            {
                Action = _timerAction,
                Deadline = _timerWhen == "download" ? (DateTime?)null : DateTime.Now.AddMinutes(int.Parse(_timerWhen)),
            };
            _timerTick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _timerTick.Tick += TimerTick;
            _timerTick.Start();
            TimerBtn.Content = T("Durdur");
            TimerWhenPanel.IsEnabled = TimerActionPanel.IsEnabled = false;
            Log("⏲ " + T("Zamanlayıcı başladı: {0}", TimerSummary()));
            TimerTick(null, null);
        }

        string ActionText => _timerAction == "sleep" ? T("uyku") : _timerAction == "restart" ? T("yeniden başlatma") : T("kapatma");

        string TimerSummary() => _timer?.Deadline != null
            ? T("{0:HH:mm}'de {1}", _timer.Deadline.Value, ActionText)
            : T("indirme bitince {0}", ActionText);

        void TimerTick(object sender, EventArgs e)
        {
            if (_timer == null) return;
            bool due;
            try { due = _timer.Tick(); } catch { due = false; }
            if (_timer.Deadline != null)
            {
                var left = _timer.Deadline.Value - DateTime.Now;
                TimerInfo.Text = T("{0} · kalan {1:hh\\:mm\\:ss}", TimerSummary(), left < TimeSpan.Zero ? TimeSpan.Zero : left);
            }
            else
            {
                TimerInfo.Text = !_timer.SawTraffic
                    ? T("İndirme bekleniyor… (şu an {0}/sn). İndirme başlayınca izlemeye başlar.", Format.Bytes(_timer.Rate))
                    : _timer.Rate >= _timer.IdleBelow
                        ? T("İndiriliyor: {0}/sn · bitince {1}", Format.Bytes(_timer.Rate), ActionText)
                        : T("İndirme durmuş görünüyor ({0}/sn) · {1:0} sn sonra {2}", Format.Bytes(_timer.Rate),
                            Math.Max(0, (_timer.IdleFor - _timer.QuietFor).TotalSeconds), ActionText);
            }
            if (!due) return;

            var timer = _timer;
            StopTimer(null);
            Log("⏻ " + T("Zamanlayıcı: {0} yapılıyor.", ActionText));
            SaveSettings();
            try { timer.Run(); }
            catch (Exception ex) { Log("! " + T("Yapılamadı: {0}", ex.Message)); return; }
            if (timer.Action != "sleep")
            {
                bool restart = timer.Action == "restart";
                TimerInfo.Text = restart ? T("Bilgisayar 1 dakika içinde yeniden başlayacak.") : T("Bilgisayar 1 dakika içinde kapanacak.");
                if (KahyaDialog.Show(this, TimerInfo.Text + " " + T("Vazgeçmek için İptal'e bas."), "Kahya",
                        MessageBoxButton.OKCancel, MessageBoxImage.Information) == MessageBoxResult.Cancel)
                {
                    PowerTimer.Abort();
                    TimerInfo.Text = T("Kapatma iptal edildi.");
                    Log(T("Kapatma iptal edildi."));
                }
            }
        }

        void StopTimer(string message)
        {
            _timerTick?.Stop();
            _timerTick = null;
            _timer = null;
            TimerBtn.Content = T("Başlat");
            TimerWhenPanel.IsEnabled = TimerActionPanel.IsEnabled = true;
            if (message != null) { TimerInfo.Text = message; Log("⏲ " + message); }
        }
    }
}
