using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using static Kahya.Core.Lang;

namespace Kahya.Core
{
    /// <summary>
    /// Yedek güvencesi: otomatik yedek açık ama alınamıyorsa haber verir, son sınamanın sonucunu tutar. Durum ayrı dosyadadır
    /// (settings.ini değil): yedek arka planda alınırken ana pencere açıksa birbirlerinin kaydını silmesinler.
    /// </summary>
    public static class BackupWatch
    {
        public sealed class Alert
        {
            public string Key, Title, Detail;
        }

        internal sealed class State
        {
            public string Target;
            /// <summary>Bu hedefin izlenmeye başlandığı an: yeni açılmış yedek için hemen "gecikti" denmesin.</summary>
            public DateTime Since;
            public DateTime? Ok, Fail, Test;
            public string Reason, TestedName;
            public bool TestOk;
        }

        static string FilePath => Path.Combine(Settings.Folder, "auto-backup-state.txt");
        static readonly object Gate = new object();

        public static void Succeeded(string target) => Update(target, s => { s.Ok = DateTime.Now; s.Fail = null; s.Reason = null; });
        public static void Failed(string target, string reason) => Update(target, s => { s.Fail = DateTime.Now; s.Reason = reason; });
        public static void Tested(string target, string package, bool ok) =>
            Update(target, s => { s.Test = DateTime.Now; s.TestedName = Path.GetFileName(package); s.TestOk = ok; });

        /// <summary>En yeni yedeğin sınama sonucu; o yedek sınanmadıysa null.</summary>
        public static (DateTime date, bool ok)? LastTest(string target)
        {
            try
            {
                var s = Load(target);
                return s.Test != null && s.TestedName != null && s.TestedName == Path.GetFileName(AutoBackup.LatestPackage(target))
                    ? (s.Test.Value, s.TestOk) : ((DateTime, bool)?)null;
            }
            catch { return null; }
        }

        /// <summary>Otomatik yedek açıkken bir sorun varsa anlatır; yoksa null.</summary>
        public static Alert Check(string target, string mode)
        {
            if (!File.Exists(FilePath)) Update(target, s => { });
            var state = Load(target);
            bool reachable = !string.IsNullOrEmpty(target) && Directory.Exists(target);
            return Evaluate(state, mode, reachable, reachable ? AutoBackup.Latest(target) : null, LastTest(target)?.ok == false, DateTime.Now);
        }

        /// <summary>latest: hedefteki en yeni yedek (hedef takılı değilse null).</summary>
        internal static Alert Evaluate(State s, string mode, bool reachable, DateTime? latest, bool testedBad, DateTime now)
        {
            if (testedBad)
                return new Alert { Key = "backup-bad", Title = T("Son otomatik yedek bozuk"), Detail = T("Sınamada sorun çıktı; \"Şimdi al\" ile yeni bir yedek al") };

            // Hedef takılıysa gerçekte duran yedeğe bakılır (silinmiş olabilir), değilse son başarılı alınışa.
            var last = reachable ? latest : s.Ok;
            int late = mode == "daily" ? 3 : mode == "biweekly" ? 18 : 10;
            int days = (int)(now - (last ?? s.Since)).TotalDays;
            bool failed = s.Fail != null && (last == null || s.Fail > last);
            if (!failed && days < late) return null;

            return new Alert
            {
                Key = failed ? "backup-failed" : "backup-late",
                Title = last == null ? T("Otomatik yedek açık ama hiç yedek yok")
                      : days == 0 ? T("Son otomatik yedek alınamadı") : T("Otomatik yedek {0} gündür alınamıyor", days),
                Detail = failed && !string.IsNullOrEmpty(s.Reason) ? s.Reason
                       : !reachable ? T("Yedek konumu bulunamadı: {0}. USB bellek ya da disk takılı mı?", s.Target)
                       : T("Bilgisayar yedek saatinde kapalı kalmış olabilir; \"Şimdi al\" ile hemen alabilirsin"),
            };
        }

        static State Load(string target)
        {
            State s = null;
            try { if (File.Exists(FilePath)) s = Parse(File.ReadAllLines(FilePath)); } catch { }
            // Yedek konumu değiştiyse eskisinin kayıtları yenisi için bir şey söylemez.
            return s != null && string.Equals(s.Target, target ?? "", StringComparison.OrdinalIgnoreCase) ? s : new State { Target = target ?? "", Since = DateTime.Now };
        }

        static void Update(string target, Action<State> change)
        {
            lock (Gate)
                try
                {
                    var s = Load(target);
                    change(s);
                    Directory.CreateDirectory(Settings.Folder);
                    File.WriteAllLines(FilePath, Lines(s), new UTF8Encoding(false));
                }
                catch { } // kayıt tutulamadı diye yedek başarısız sayılmaz
        }

        internal static IEnumerable<string> Lines(State s)
        {
            string D(DateTime? d) => d?.ToString("s", CultureInfo.InvariantCulture) ?? "";
            yield return "target=" + s.Target;
            yield return "since=" + D(s.Since);
            yield return "ok=" + D(s.Ok);
            yield return "fail=" + D(s.Fail);
            yield return "reason=" + (s.Reason ?? "").Replace("\r", " ").Replace("\n", " ");
            yield return "test=" + D(s.Test);
            yield return "testOk=" + (s.TestOk ? "1" : "0");
            yield return "tested=" + s.TestedName;
        }

        internal static State Parse(IEnumerable<string> lines)
        {
            var map = lines.Select(l => l.Split(new[] { '=' }, 2)).Where(p => p.Length == 2).GroupBy(p => p[0]).ToDictionary(g => g.Key, g => g.Last()[1]);
            string V(string key) => map.TryGetValue(key, out var v) && v.Length > 0 ? v : null;
            DateTime? D(string key) => DateTime.TryParseExact(V(key), "s", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : (DateTime?)null;
            return new State
            {
                Target = V("target") ?? "", Since = D("since") ?? DateTime.Now, Ok = D("ok"), Fail = D("fail"), Reason = V("reason"),
                Test = D("test"), TestOk = V("testOk") == "1", TestedName = V("tested"),
            };
        }
    }
}
