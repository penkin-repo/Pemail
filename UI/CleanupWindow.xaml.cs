using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Pemail.Models;
using Pemail.Net;
using Pemail.Storage;

namespace Pemail.UI
{
    public partial class CleanupWindow : Window
    {
        private readonly ArchiveStore _store;
        private List<MailIndexEntry> _candidates = new List<MailIndexEntry>();

        public bool Modified { get; private set; }

        public CleanupWindow(ArchiveStore store)
        {
            InitializeComponent();
            _store = store;
            CmbAccount.ItemsSource = _store.Accounts;
            if (_store.Accounts.Count > 0)
            {
                CmbAccount.SelectedIndex = 0;
            }
            Recalculate();
        }

        private void FilterChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded) return;
            Recalculate();
        }

        private void Recalculate()
        {
            AccountConfig acc = CmbAccount.SelectedItem as AccountConfig;
            if (acc == null)
            {
                _candidates = new List<MailIndexEntry>();
                GridCandidates.ItemsSource = _candidates;
                TxtSummary.Text = "Нет добавленных аккаунтов.";
                BtnRun.IsEnabled = false;
                return;
            }

            int ageDays = GetSelectedTagInt(CmbAge);
            long minBytes = GetSelectedTagLong(CmbSize);
            DateTime cutoffUtc = ageDays > 0 ? DateTime.UtcNow.AddDays(-ageDays) : DateTime.MaxValue;

            _candidates = _store.Entries
                .Where(e =>
                    e.AccountId == acc.Id &&
                    e.OnServer &&
                    e.Uid > 0 &&
                    e.DateUtc <= cutoffUtc &&
                    e.SizeBytes >= minBytes &&
                    _store.VerifyLocalCopy(e))
                .OrderByDescending(e => e.SizeBytes)
                .ToList();

            GridCandidates.ItemsSource = _candidates;
            long totalBytes = _candidates.Sum(e => e.SizeBytes);
            TxtSummary.Text = string.Format("Готово к очистке с сервера: {0} писем (~{1}) — все проверены локально.",
                _candidates.Count, AttachmentBadge.FormatSize(totalBytes));
            BtnRun.IsEnabled = _candidates.Count > 0;
        }

        private static int GetSelectedTagInt(ComboBox cmb)
        {
            ComboBoxItem item = cmb.SelectedItem as ComboBoxItem;
            int val;
            if (item != null && item.Tag != null && int.TryParse(item.Tag.ToString(), out val)) return val;
            return 0;
        }

        private static long GetSelectedTagLong(ComboBox cmb)
        {
            ComboBoxItem item = cmb.SelectedItem as ComboBoxItem;
            long val;
            if (item != null && item.Tag != null && long.TryParse(item.Tag.ToString(), out val)) return val;
            return 0;
        }

        private void AppendLog(string line)
        {
            Dispatcher.Invoke(new Action(() =>
            {
                TxtLog.AppendText("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + line + Environment.NewLine);
                TxtLog.ScrollToEnd();
            }));
        }

        private async void BtnRun_Click(object sender, RoutedEventArgs e)
        {
            AccountConfig acc = CmbAccount.SelectedItem as AccountConfig;
            if (acc == null || _candidates.Count == 0) return;

            long totalBytes = _candidates.Sum(x => x.SizeBytes);
            if (MessageBox.Show(
                string.Format("Удалить с сервера {0} писем (~{1}) из аккаунта \"{2}\"?\n\nЛокальные копии останутся в архиве Pemail.",
                    _candidates.Count, AttachmentBadge.FormatSize(totalBytes), acc.DisplayName),
                "Подтверждение очистки сервера", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                return;
            }

            BtnRun.IsEnabled = false;
            PrgCleanup.Visibility = Visibility.Visible;
            PrgCleanup.IsIndeterminate = true;
            bool emptyTrash = ChkEmptyTrash.IsChecked == true;
            List<MailIndexEntry> batch = new List<MailIndexEntry>(_candidates);

            try
            {
                await Task.Run(() =>
                {
                    AppendLog("Подключение к " + acc.ImapHost + "...");
                    using (ImapClient imap = new ImapClient())
                    {
                        imap.Connect(acc);
                        List<MailFolderInfo> folders = imap.ListFolders();
                        MailFolderInfo trash = folders.FirstOrDefault(f => f.IsTrash && f.IsSelectable);
                        string trashRaw = trash != null ? trash.RawName : null;

                        var byFolder = batch.GroupBy(x => new { x.FolderRaw, x.UidValidity });
                        int removedCount = 0;
                        int missingCount = 0;
                        int failedCount = 0;
                        int failedLogged = 0;

                        foreach (var grp in byFolder)
                        {
                            string rawFolder = grp.Key.FolderRaw;
                            List<MailIndexEntry> items = grp.OrderBy(x => x.SizeBytes).ToList();
                            AppendLog("Папка " + items[0].FolderDisplay + ": удаление " + items.Count + " писем...");

                            try
                            {
                                // Крупные письма отправляем отдельными пачками: Gmail
                                // может отклонить COPY слишком тяжёлой пачки.
                                const int MaxBatchCount = 50;
                                const long MaxBatchBytes = 50L * 1024 * 1024;
                                int index = 0;
                                int processedInFolder = 0;
                                int nextProgressAt = 1000;
                                while (index < items.Count)
                                {
                                    List<MailIndexEntry> chunk = new List<MailIndexEntry>();
                                    long chunkBytes = 0;
                                    while (index < items.Count)
                                    {
                                        MailIndexEntry next = items[index];
                                        if (chunk.Count > 0 &&
                                            (chunk.Count >= MaxBatchCount || chunkBytes + next.SizeBytes > MaxBatchBytes))
                                        {
                                            break;
                                        }
                                        chunk.Add(next);
                                        chunkBytes += next.SizeBytes;
                                        index++;
                                    }

                                    List<long> uids = chunk.Select(c => c.Uid).ToList();
                                    ImapDeleteResult del = imap.DeleteMessagesFromServer(
                                        rawFolder, uids, trashRaw, grp.Key.UidValidity);

                                    HashSet<long> deleted = new HashSet<long>(del.DeletedUids);
                                    HashSet<long> missing = new HashSet<long>(del.MissingUids);
                                    foreach (MailIndexEntry c in chunk)
                                    {
                                        if (deleted.Contains(c.Uid) || missing.Contains(c.Uid))
                                        {
                                            c.OnServer = false;
                                            c.IsArchived = true;
                                            if (missing.Contains(c.Uid)) missingCount++;
                                            else removedCount++;
                                        }
                                    }

                                    failedCount += del.FailedUids.Count;
                                    foreach (long failedUid in del.FailedUids)
                                    {
                                        if (failedLogged >= 20) break;
                                        AppendLog("UID " + failedUid + " не удалён — пропущен.");
                                        failedLogged++;
                                    }

                                    processedInFolder += chunk.Count;
                                    if (processedInFolder >= nextProgressAt)
                                    {
                                        AppendLog("Папка " + items[0].FolderDisplay + ": обработано " +
                                            processedInFolder + " из " + items.Count + ".");
                                        while (nextProgressAt <= processedInFolder) nextProgressAt += 1000;
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                AppendLog("Папка " + items[0].FolderDisplay + ": ОШИБКА — " + ex.Message);
                            }
                            finally
                            {
                                // Сохраняем отметки после каждой папки, чтобы при сбое
                                // не потерять уже удалённые с сервера письма.
                                _store.SaveIndex();
                            }
                        }

                        if (emptyTrash && removedCount > 0 && !string.IsNullOrEmpty(trashRaw))
                        {
                            AppendLog("Очистка Корзины на сервере (" + trash.DisplayName + ")...");
                            try
                            {
                                imap.EmptyTrash(trashRaw);
                            }
                            catch (Exception ex)
                            {
                                AppendLog("Корзина не очищена: " + ex.Message);
                            }
                        }

                        long usedKb, limitKb;
                        if (imap.TryGetQuota(out usedKb, out limitKb))
                        {
                            acc.QuotaUsedKb = usedKb;
                            acc.QuotaLimitKb = limitKb;
                            _store.SaveAccounts();
                            AppendLog("Текущая квота: " + acc.FormatQuota());
                        }

                        AppendLog(string.Format("Готово! Удалено: {0}, уже отсутствовали на сервере: {1}, пропущено: {2}.",
                            removedCount, missingCount, failedCount));
                    }
                });

                Modified = true;
                Recalculate();
            }
            catch (Exception ex)
            {
                AppendLog("ОШИБКА: " + ex.Message);
                MessageBox.Show("Ошибка при очистке: " + ex.Message, "Очистка", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                PrgCleanup.Visibility = Visibility.Collapsed;
                PrgCleanup.IsIndeterminate = false;
                BtnRun.IsEnabled = _candidates.Count > 0;
            }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
