using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Kahya.Core;
using static Kahya.Core.Lang;

namespace Kahya
{
    // Windows ayarları › Sağ tık menüsü (Core/ContextMenu.cs)
    public partial class MainWindow
    {
        bool _contextLoaded;

        async Task LoadContextMenuAsync()
        {
            _contextLoaded = true;
            ContextInfo.Text = T("Okunuyor…");
            List<ContextEntry> list;
            try { list = await Task.Run(() => Core.ContextMenu.Load()); }
            catch (Exception ex) { ContextInfo.Text = T("Okunamadı: {0}", ex.Message); return; }

            var view = new System.Windows.Data.ListCollectionView(list);
            view.GroupDescriptions.Add(new System.Windows.Data.PropertyGroupDescription(nameof(ContextEntry.Group)));
            ContextList.ItemsSource = view;
            ContextEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            int off = list.Count(e => !e.IsEnabled), orphan = list.Count(e => e.Orphan);
            ContextInfo.Text = T("{0} satır · {1} kapalı", list.Count, off) +
                               (orphan > 0 ? " · " + T("{0} tanesi kaldırılmış programlardan kalmış", orphan) : "");
        }

        async void ContextRefresh_Click(object sender, RoutedEventArgs e) => await LoadContextMenuAsync();

        void ContextRestartExplorer_Click(object sender, RoutedEventArgs e) => RestartExplorer_Click(sender, e);

        void ContextToggle_Click(object sender, RoutedEventArgs e)
        {
            if (!((sender as FrameworkElement)?.DataContext is ContextEntry item)) return;
            bool on = ((CheckBox)sender).IsChecked == true;
            try
            {
                Core.ContextMenu.SetEnabled(item, on);
                Log((on ? "✔ " : "⏸ ") + T("Sağ tık menüsü: {0} {1}", item.Name, on ? T("açıldı") : T("kapatıldı")));
                History.AddChange(T("Sağ tık menüsü"), item.Name + " · " + (on ? T("açıldı") : T("kapatıldı")), Undo.ContextItem(item, !on));
                RefreshHistoryList();
            }
            catch (Exception ex)
            {
                ((CheckBox)sender).IsChecked = !on;
                Info(T("Değiştirilemedi: {0}", ex.Message));
            }
        }
    }
}
