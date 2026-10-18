using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Kahya.Core;
using static Kahya.Core.Lang;

namespace Kahya
{
    // Temizlik › Disk analizi: önceki taramadan beri en çok büyüyen klasörler (Core/DiskGrowth.cs)
    public partial class MainWindow
    {
        async Task ShowGrowthAsync(string root, DiskScanResult current)
        {
            GrowthCard.Visibility = Visibility.Collapsed;
            var (items, previousAt) = await Task.Run(() =>
            {
                var prev = DiskCache.Load(root, previous: true);
                if (prev == null || prev.ScannedAt >= current.ScannedAt) return (new List<GrowthItem>(), (DateTime?)null);
                return (DiskGrowth.Compare(prev.Root, current.Root, 6), (DateTime?)prev.ScannedAt);
            });
            if (_diskResult != current || items.Count == 0) return;
            GrowthTitle.Text = T("{0:dd.MM HH:mm} taramasından beri en çok büyüyenler", previousAt.Value);
            GrowthList.ItemsSource = items;
            GrowthCard.Visibility = Visibility.Visible;
        }

        void GrowthClose_Click(object sender, RoutedEventArgs e) => GrowthCard.Visibility = Visibility.Collapsed;

        /// <summary>Satıra tıklayınca o klasörü Klasörler görünümünde açar.</summary>
        void Growth_Click(object sender, MouseButtonEventArgs e)
        {
            if (!((sender as FrameworkElement)?.DataContext is GrowthItem g) || _diskResult == null) return;
            var node = _diskResult.Root;
            var parts = g.Path.Split('\\').Skip(1);
            foreach (var part in parts)
            {
                var next = node.Children?.FirstOrDefault(c => c.Name.Equals(part, StringComparison.OrdinalIgnoreCase));
                if (next == null) break;
                node = next;
            }
            _diskMode = DiskMode.Folders;
            _diskCurrent = node;
            ApplyDiskMode();
        }
    }
}
