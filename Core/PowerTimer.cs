using System;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using static Kahya.Core.Lang;

namespace Kahya.Core
{
    /// <summary>
    /// "İndirme bitince kapat" ve "şu kadar süre sonra kapat". İndirmenin bittiği, ağdan gelen verinin birkaç dakika
    /// boyunca belli bir hızın altında kalmasından anlaşılır (hangi programla indirildiği fark etmez: tarayıcı, Steam…).
    /// </summary>
    public sealed class PowerTimer
    {
        /// <summary>shutdown | sleep | restart</summary>
        public string Action { get; set; } = "shutdown";
        /// <summary>Süreli modda bitiş zamanı; indirme modunda null.</summary>
        public DateTime? Deadline { get; set; }
        /// <summary>Bu hızın altı "indirme bitti" sayılır (bayt/sn).</summary>
        public long IdleBelow { get; set; } = 100 * 1024;
        public TimeSpan IdleFor { get; set; } = TimeSpan.FromMinutes(3);

        long _lastBytes = -1;
        DateTime _lastAt, _quietSince = DateTime.MaxValue;
        bool _sawTraffic;

        /// <summary>Şu anki indirme hızı (bayt/sn); <see cref="Tick"/> günceller.</summary>
        public long Rate { get; private set; }

        /// <summary>Her birkaç saniyede çağrılır; işlem zamanı geldiyse true.</summary>
        public bool Tick()
        {
            var now = DateTime.Now;
            if (Deadline != null) return now >= Deadline.Value;

            long bytes = ReceivedBytes();
            if (_lastBytes >= 0 && bytes >= _lastBytes)
                Rate = (long)((bytes - _lastBytes) / Math.Max(0.5, (now - _lastAt).TotalSeconds));
            _lastBytes = bytes;
            _lastAt = now;

            if (Rate >= IdleBelow) { _sawTraffic = true; _quietSince = DateTime.MaxValue; return false; }
            if (_quietSince == DateTime.MaxValue) _quietSince = now;
            // Hiç indirme görmeden kapatma: kullanıcı indirmeyi başlatmadan önce açmış olabilir.
            return _sawTraffic && now - _quietSince >= IdleFor;
        }

        /// <summary>İndirme modunda: sessizlik ne zamandır sürüyor (ilerleme göstermek için).</summary>
        public TimeSpan QuietFor => _quietSince == DateTime.MaxValue ? TimeSpan.Zero : DateTime.Now - _quietSince;
        public bool SawTraffic => _sawTraffic;

        static long ReceivedBytes()
        {
            try
            {
                return NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                                n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                    .Sum(n => n.GetIPStatistics().BytesReceived);
            }
            catch { return 0; }
        }

        /// <summary>İşlemi yapar. Kapatma ve yeniden başlatma 60 sn geri sayımla (shutdown /a ile iptal edilebilir).</summary>
        public void Run()
        {
            switch (Action)
            {
                case "sleep":
                    System.Windows.Forms.Application.SetSuspendState(System.Windows.Forms.PowerState.Suspend, false, false);
                    break;
                case "restart":
                    Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 60 /c \"" + T("Kahya: bilgisayar 1 dakika içinde yeniden başlayacak.") + "\"") { UseShellExecute = false, CreateNoWindow = true });
                    break;
                default:
                    Process.Start(new ProcessStartInfo("shutdown.exe", "/s /t 60 /c \"" + (Deadline == null ? T("Kahya: indirme bitti, bilgisayar 1 dakika içinde kapanacak.") : T("Kahya: süre doldu, bilgisayar 1 dakika içinde kapanacak.")) + "\"") { UseShellExecute = false, CreateNoWindow = true });
                    break;
            }
        }

        public static void Abort()
        {
            try { Process.Start(new ProcessStartInfo("shutdown.exe", "/a") { UseShellExecute = false, CreateNoWindow = true }); } catch { }
        }
    }
}
