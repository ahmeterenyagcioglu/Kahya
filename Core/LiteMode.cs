using System;
using System.Runtime.InteropServices;
using System.Windows.Media;
using static Kahya.Core.Lang;

namespace Kahya.Core
{
    /// <summary>
    /// Hafif mod: aynı arayüz, görsel efektler kapalı (Mica arka planı, sayfa geçişleri, kayan menü çubuğu, gölgeler).
    /// Eski bilgisayarda WPF'yi asıl yavaşlatan zayıf ekran kartı ve efektler; RAM'i az olan bilgisayarlar da
    /// çoğunlukla eski. "auto"da 8 GB'tan az RAM ya da donanım hızlandırması olmayan ekran kartında kendiliğinden açılır.
    /// </summary>
    public static class LiteMode
    {
        /// <summary>Bu açılışta hafif mod açık mı (ayar değişince Kahya yeniden açılınca uygulanır).</summary>
        public static bool Active { get; private set; }

        /// <summary>Otomatik açıldıysa nedeni ("4 GB RAM" gibi); değilse null.</summary>
        public static string AutoReason { get; private set; }

        const long MinRamKb = 8L * 1024 * 1024;

        public static void Init(string setting)
        {
            AutoReason = null;
            try { AutoReason = WeakReason(InstalledRamKb(), RenderCapability.Tier >> 16); } catch { }
            Active = setting == "on" || (setting != "off" && AutoReason != null);
        }

        /// <summary>Bilgisayar zayıfsa nedeni, değilse null. ramKb bilinmiyorsa 0; tier: 0 yazılım, 1 kısmi, 2 tam hızlandırma.</summary>
        internal static string WeakReason(long ramKb, int tier)
        {
            if (ramKb > 0 && ramKb < MinRamKb) return T("{0} RAM", Format.Bytes(ramKb * 1024));
            if (tier < 2) return T("ekran kartı zayıf");
            return null;
        }

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GetPhysicallyInstalledSystemMemory(out long totalKb);

        /// <summary>Takılı RAM (KB); Windows'un kullanabildiği değil (8 GB'lık bilgisayar 7,8 GB görünmesin).</summary>
        static long InstalledRamKb()
        {
            try { if (GetPhysicallyInstalledSystemMemory(out var kb) && kb > 0) return kb; } catch { }
            try { return (long)(new Microsoft.VisualBasic.Devices.ComputerInfo().TotalPhysicalMemory / 1024); } catch { return 0; }
        }
    }
}
