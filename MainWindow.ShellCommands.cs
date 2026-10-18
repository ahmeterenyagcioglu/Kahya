using System;
using System.IO;
using System.Windows;
using Kahya.Core;
using static Kahya.Core.Lang;

namespace Kahya
{
    // Sağ tık menüsünden gelip ana pencerede yapılan işler (kopyaları bul, döküm oku) ve "Kahya" alt menüsünün anahtarı.
    public partial class MainWindow
    {
        public static string PendingCommandFile => Path.Combine(Settings.Folder, "pending-command.txt");

        /// <summary>Açılışta ya da başka bir kopyadan gelen isteği yapar.</summary>
        public void CheckPendingCommand()
        {
            string command = null;
            try
            {
                if (File.Exists(PendingCommandFile))
                {
                    command = File.ReadAllText(PendingCommandFile).Trim();
                    File.Delete(PendingCommandFile);
                }
            }
            catch { }
            RunShellCommand(command);
        }

        async void RunShellCommand(string command)
        {
            if (string.IsNullOrEmpty(command)) return;
            int bar = command.IndexOf('|');
            if (bar <= 0) return;
            var kind = command.Substring(0, bar);
            var path = command.Substring(bar + 1);
            if (kind == "dmp")
            {
                Tabs.SelectedItem = CrashTab;
                await ReadDumpAsync(path);
            }
            else if (kind == "dups" && Directory.Exists(path))
            {
                if (_busy) { Info(T("Kahya şu an başka bir iş yapıyor; bitince tekrar dene.")); return; }
                Tabs.SelectedItem = DiskTab;
                _diskMode = DiskMode.Duplicates;
                _dupFolder = path;
                ApplyDiskMode();
                if (RefuseProtected(path)) return;
                await DupScanAsync();
            }
        }

        void InitShellEntries()
        {
            try { ShellEntries.Refresh(); } catch { }
            ShellEntriesBox.IsChecked = ShellEntries.Installed;
        }

        void ShellEntries_Click(object sender, RoutedEventArgs e)
        {
            bool on = ShellEntriesBox.IsChecked == true;
            try
            {
                if (on) ShellEntries.Install(); else ShellEntries.Uninstall();
                Log(on ? "✔ " + T("Sağ tık menüsüne Kahya eklendi.") : T("Kahya sağ tık menüsünden kaldırıldı."));
            }
            catch (Exception ex)
            {
                ShellEntriesBox.IsChecked = !on;
                Info(T("Değiştirilemedi: {0}", ex.Message));
            }
        }
    }
}
