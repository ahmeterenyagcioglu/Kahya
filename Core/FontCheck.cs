using System;
using System.IO;
using System.Linq;
using System.Windows.Media;

namespace Kahya.Core
{
    /// <summary>
    /// Kayıtlı görünen ama dosyası silinmiş bir font WPF'de metin çizilirken FileNotFoundException verir ve her
    /// çizimde tekrarlar (issue #1). Cascadia Mono çoğu zaman Windows Terminal ya da geliştirici araçlarıyla gelip
    /// gidiyor; dosyası yoksa yalnızca Consolas kullanılır.
    /// </summary>
    public static class FontCheck
    {
        static readonly string[] MonoFonts = { "Cascadia Mono", "Consolas" };

        /// <summary>Kayıt kutusu, hosts düzenleyici gibi yerler için eş aralıklı font; dosyası olanlardan.</summary>
        public static FontFamily Mono()
        {
            var usable = MonoFonts.Where(Usable).ToList();
            return new FontFamily(usable.Count > 0 ? string.Join(", ", usable) : "Segoe UI");
        }

        /// <summary>Font yüklü ve bütün dosyaları yerinde mi.</summary>
        public static bool Usable(string name)
        {
            try
            {
                var family = Fonts.SystemFontFamilies.FirstOrDefault(f => f.Source.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (family == null) return false;
                foreach (var typeface in family.GetTypefaces())
                {
                    if (!typeface.TryGetGlyphTypeface(out var glyphs)) return false;
                    if (glyphs.FontUri.IsFile && !File.Exists(glyphs.FontUri.LocalPath)) return false;
                }
                return true;
            }
            catch { return false; }
        }

        /// <summary>Hata, dosyası eksik bir fonttan mı geliyor (DirectWrite'ın font yüzeyi dosyayı bulamadı).</summary>
        public static bool IsMissingFontFile(Exception ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
                if ((e is FileNotFoundException || e is DirectoryNotFoundException) &&
                    (e.StackTrace ?? "").Contains("MS.Internal.Text.TextInterface"))
                    return true;
            return false;
        }
    }
}
