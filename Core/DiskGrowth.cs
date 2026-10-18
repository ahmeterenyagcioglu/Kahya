using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Kahya.Core
{
    public sealed class GrowthItem
    {
        public string Path { get; set; }
        public long Before { get; set; }
        public long After { get; set; }
        public long Delta => After - Before;
        public string Name => System.IO.Path.GetFileName(Path.TrimEnd('\\')) is string n && n.Length > 0 ? n : Path;
        public string DeltaText => "+" + Format.Bytes(Delta);
        public string Details => Before == 0 ? Lang.T("yeni · {0}", Format.Bytes(After)) : $"{Format.Bytes(Before)} → {Format.Bytes(After)}";
    }

    /// <summary>
    /// "Disk neden doluyor?": iki disk taramasını karşılaştırıp en çok büyüyen klasörleri bulur. Büyümenin çoğu tek bir alt
    /// klasörden geliyorsa üstü değil o gösterilir (ör. "Users" değil "Users\ali\AppData\Local\Temp").
    /// </summary>
    public static class DiskGrowth
    {
        public const long MinDelta = 300L * 1024 * 1024;

        public static List<GrowthItem> Compare(DirNode before, DirNode after, int top = 10)
        {
            var old = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            Flatten(before, "", old, 0, prune: false);
            var now = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            Flatten(after, "", now, 0, prune: true);

            var grown = now.Where(kv => kv.Value - (old.TryGetValue(kv.Key, out var b) ? b : 0) >= MinDelta)
                           .ToDictionary(kv => kv.Key, kv => kv.Value - (old.TryGetValue(kv.Key, out var b) ? b : 0), StringComparer.OrdinalIgnoreCase);

            // Büyümesinin %70'inden fazlası tek bir alt klasörde olan klasörü at; o alt klasör listede.
            var keep = grown.Where(kv => !grown.Any(c => c.Key.Length > kv.Key.Length &&
                                                         c.Key.StartsWith(kv.Key + "\\", StringComparison.OrdinalIgnoreCase) &&
                                                         c.Value >= kv.Value * 0.7))
                            .OrderByDescending(kv => kv.Value).Take(top);
            return keep.Select(kv => new GrowthItem
            {
                Path = kv.Key,
                Before = old.TryGetValue(kv.Key, out var b) ? b : 0,
                After = now[kv.Key],
            }).ToList();
        }

        static void Flatten(DirNode node, string parent, Dictionary<string, long> map, int depth, bool prune)
        {
            if (node == null) return;
            var path = parent.Length == 0 ? node.Name.TrimEnd('\\') : parent + "\\" + node.Name;
            map[path] = node.Size;
            if (depth >= 6 || node.Children == null) return;
            foreach (var c in node.Children)
                if (!prune || c.Size >= MinDelta) Flatten(c, path, map, depth + 1, prune); // yeni taramada küçük klasörlere inmeye gerek yok
        }
    }
}
