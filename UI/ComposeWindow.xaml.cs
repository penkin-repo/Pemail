using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using Pemail.Models;
using Pemail.Net;
using Pemail.Storage;

namespace Pemail.UI
{
    internal sealed class FastRichTextBox : RichTextBox
    {
        protected override AutomationPeer OnCreateAutomationPeer()
        {
            // Отключаем тяжёлый RichTextBoxAutomationPeer в .NET 4.8,
            // который на каждом нажатии клавиши пересчитывает дерево UI Automation и даёт лаг при печати
            return null;
        }
    }

    public partial class ComposeWindow : Window
    {
        private readonly ArchiveStore _store;
        private readonly List<string> _attachments = new List<string>();
        private readonly List<string> _tempAttachmentFiles = new List<string>();
        private readonly string _inReplyTo;
        private readonly string _references;
        private string _forwardedHtml;
        private string _forwardedPlain;
        private readonly System.Windows.Threading.DispatcherTimer _suggestTimer;
        private readonly System.Windows.Threading.DispatcherTimer _batchCountTimer;
        private FastRichTextBox _richBody;
        private TextBox _activeRecipientBox;
        private bool _suggestShowIfEmpty;
        private bool _suppressSuggest;
        private bool _skipSuggestOnFirstFocus;
        private bool _suppressListSelection;
        private bool _isBatchSending;
        private bool _isSending;
        private volatile bool _cancelBatchRequested;
        private string _draftId;
        private bool _isDirty;
        private bool _suppressDirty;

        private bool _suppressMinimizeHandling;
        private HwndSource _hwndSource;
        private const int WM_SYSCOMMAND = 0x0112;
        private const int SC_MINIMIZE = 0xF020;

        public bool SentSuccessfully { get; private set; }
        public bool DraftChanged { get; private set; }
        public string CurrentDraftId { get { return _draftId; } }
        public int SentCount { get; private set; }
        public string LastWarning { get; private set; }

        /// <summary>Письмо свернуто в панель вкладок главного окна.</summary>
        public bool IsMinimizedToPanel { get; private set; }

        public event EventHandler MinimizedToPanel;
        public event EventHandler RestoredFromPanel;
        public event EventHandler HeaderChanged;

        /// <summary>Короткая подпись для вкладки в панели главного окна.</summary>
        public string HeaderLabel
        {
            get
            {
                string subject = TxtSubject == null ? null : TxtSubject.Text;
                if (!string.IsNullOrWhiteSpace(subject)) return subject.Trim();
                if (TglBatch != null && TglBatch.IsChecked == true) return "Рассылка по списку";
                string to = TxtTo == null ? null : TxtTo.Text;
                if (!string.IsNullOrWhiteSpace(to)) return "Кому: " + to.Trim();
                return string.IsNullOrEmpty(_draftId) ? "Новое письмо" : "Черновик";
            }
        }

        public ComposeWindow(
            ArchiveStore store,
            AccountConfig defaultAccount,
            string to,
            string cc,
            string subject,
            string body,
            string inReplyTo,
            string references,
            bool startInBatchMode = false,
            string forwardedHtml = null,
            string forwardedPlain = null,
            List<string> initialAttachments = null,
            List<string> tempAttachmentFiles = null,
            DraftEntry existingDraft = null)
        {
            InitializeComponent();
            Loaded += ComposeWindow_Loaded;
            _store = store;

            if (existingDraft != null)
            {
                _draftId = existingDraft.Id;
                _inReplyTo = existingDraft.InReplyTo;
                _references = existingDraft.References;
                _forwardedHtml = existingDraft.ForwardedHtml;
                _forwardedPlain = existingDraft.ForwardedPlain;
            }
            else
            {
                _inReplyTo = inReplyTo;
                _references = references;
                _forwardedHtml = forwardedHtml;
                _forwardedPlain = forwardedPlain;
            }

            _suggestTimer = new System.Windows.Threading.DispatcherTimer();
            _suggestTimer.Interval = TimeSpan.FromMilliseconds(120);
            _suggestTimer.Tick += SuggestTimer_Tick;

            _batchCountTimer = new System.Windows.Threading.DispatcherTimer();
            _batchCountTimer.Interval = TimeSpan.FromMilliseconds(120);
            _batchCountTimer.Tick += BatchCountTimer_Tick;

            _suppressDirty = true;
            try
            {
                CmbFrom.ItemsSource = _store.Accounts;
                AccountConfig chosenAccount = defaultAccount;
                if (existingDraft != null && !string.IsNullOrEmpty(existingDraft.AccountId))
                {
                    AccountConfig byId = _store.Accounts.FirstOrDefault(a => a.Id == existingDraft.AccountId);
                    if (byId != null) chosenAccount = byId;
                }
                if (chosenAccount != null)
                {
                    CmbFrom.SelectedItem = chosenAccount;
                }
                else if (_store.Accounts.Count > 0)
                {
                    CmbFrom.SelectedIndex = 0;
                }

                DataObject.AddPastingHandler(TxtBodyPlain, TxtBodyPlain_Pasting);

                if (existingDraft != null)
                {
                    _suppressSuggest = true;
                    TxtTo.Text = existingDraft.To ?? string.Empty;
                    TxtCc.Text = existingDraft.Cc ?? string.Empty;
                    _suppressSuggest = false;

                    TxtSubject.Text = existingDraft.Subject ?? string.Empty;
                    TxtBatchTo.Text = existingDraft.BatchTo ?? string.Empty;

                    if (!string.IsNullOrWhiteSpace(existingDraft.BodyRichXaml))
                    {
                        LoadRichBodyFromXaml(existingDraft.BodyRichXaml, existingDraft.BodyPlain);
                    }
                    else
                    {
                        TxtBodyPlain.Text = existingDraft.BodyPlain ?? string.Empty;
                        TxtBodyPlain.CaretIndex = TxtBodyPlain.Text.Length;
                    }

                    if (existingDraft.Attachments != null && existingDraft.Attachments.Count > 0)
                    {
                        foreach (string path in existingDraft.Attachments)
                        {
                            if (!string.IsNullOrEmpty(path) && File.Exists(path) && !_attachments.Contains(path))
                            {
                                _attachments.Add(path);
                            }
                        }
                        RebuildAttachmentChips();
                    }

                    RefreshSavedListsCombo(null);

                    if (existingDraft.IsBatchMode)
                    {
                        TglBatch.IsChecked = true;
                        ApplyBatchModeUi(true);
                    }

                    Title = !string.IsNullOrWhiteSpace(existingDraft.Subject)
                        ? "Черновик: " + existingDraft.Subject
                        : "Черновик";
                }
                else
                {
                    _suppressSuggest = true;
                    TxtTo.Text = to ?? string.Empty;
                    TxtCc.Text = cc ?? string.Empty;
                    _suppressSuggest = false;

                    TxtSubject.Text = subject ?? string.Empty;
                    TxtBodyPlain.Text = body ?? string.Empty;
                    TxtBodyPlain.CaretIndex = 0;

                    if (tempAttachmentFiles != null && tempAttachmentFiles.Count > 0)
                    {
                        _tempAttachmentFiles.AddRange(tempAttachmentFiles);
                    }
                    if (initialAttachments != null && initialAttachments.Count > 0)
                    {
                        foreach (string path in initialAttachments)
                        {
                            if (!string.IsNullOrEmpty(path) && File.Exists(path) && !_attachments.Contains(path))
                            {
                                _attachments.Add(path);
                            }
                        }
                        RebuildAttachmentChips();
                    }

                    if (!string.IsNullOrEmpty(subject)) Title = subject;

                    RefreshSavedListsCombo(null);

                    if (startInBatchMode)
                    {
                        TglBatch.IsChecked = true;
                        ApplyBatchModeUi(true);
                    }
                }

                if (!string.IsNullOrEmpty(_forwardedHtml))
                {
                    PanelForwardPreview.Visibility = Visibility.Visible;
                    TxtForwardPreview.Text = "Пересылаемое письмо прикреплено с сохранением оригинального оформления (таблицы, шрифты, цвета). Введите свой комментарий выше или нажмите «Отправить».";
                }
            }
            finally
            {
                _suppressDirty = false;
                _isDirty = false;
            }
        }

        /// <summary>
        /// При открытии письма ставит курсор в «Кому»; далее Tab ведёт в «Тему», потом в тело
        /// (см. TabIndex в ComposeWindow.xaml). BeginInvoke нужен, чтобы фокус не перебило
        /// автоматическое назначение фокуса WPF при показе окна.
        /// </summary>
        private void ComposeWindow_Loaded(object sender, RoutedEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (!IsVisible) return;
                // В режиме рассылки поле «Кому» скрыто — фокус в список адресов.
                if (TglBatch.IsChecked == true && TxtBatchTo.IsVisible)
                {
                    TxtBatchTo.Focus();
                    TxtBatchTo.CaretIndex = TxtBatchTo.Text == null ? 0 : TxtBatchTo.Text.Length;
                    return;
                }
                // Не показываем попап недавних адресов от первого фокуса, только после ввода.
                _skipSuggestOnFirstFocus = true;
                TxtTo.Focus();
                TxtTo.CaretIndex = TxtTo.Text == null ? 0 : TxtTo.Text.Length;
            }), System.Windows.Threading.DispatcherPriority.Input);
        }

        /// <summary>
        /// Переводит фокус в тело письма: в rich-редактор, если он уже создан
        /// (вставка таблицы и т.п.), иначе в обычное текстовое поле.
        /// </summary>
        private void FocusBodyEditor()
        {
            if (_richBody != null && _richBody.IsVisible)
            {
                _richBody.Focus();
                return;
            }
            TxtBodyPlain.Focus();
        }

        private void TxtSubject_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                FocusBodyEditor();
            }
        }

        private void MarkDirty()
        {
            if (!_suppressDirty) _isDirty = true;
        }

        private void Field_TextChanged(object sender, TextChangedEventArgs e)
        {
            MarkDirty();
            RaiseHeaderChanged();
        }

        private void RaiseHeaderChanged()
        {
            EventHandler handler = HeaderChanged;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        private void LoadRichBodyFromXaml(string xaml, string fallbackPlain)
        {
            FastRichTextBox rtb = EnsureRichBody();
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(xaml);
                using (MemoryStream ms = new MemoryStream(bytes))
                {
                    TextRange range = new TextRange(rtb.Document.ContentStart, rtb.Document.ContentEnd);
                    range.Load(ms, DataFormats.Xaml);
                }
                RebindTableThemeBrushes(rtb.Document);
            }
            catch
            {
                PopulateRichTextWithCaret(fallbackPlain ?? string.Empty, 0);
            }
        }

        private static void RebindTableThemeBrushes(FlowDocument doc)
        {
            if (doc == null) return;
            foreach (Block block in doc.Blocks)
            {
                Table tbl = block as Table;
                if (tbl == null) continue;
                tbl.SetResourceReference(Table.BorderBrushProperty, "BorderInput");
                foreach (TableRowGroup grp in tbl.RowGroups)
                {
                    foreach (TableRow row in grp.Rows)
                    {
                        foreach (TableCell cell in row.Cells)
                        {
                            cell.SetResourceReference(TableCell.BorderBrushProperty, "BorderInput");
                        }
                    }
                }
            }
        }

        private bool HasDraftContent()
        {
            if (!string.IsNullOrWhiteSpace(TxtTo.Text)) return true;
            if (!string.IsNullOrWhiteSpace(TxtCc.Text)) return true;
            if (!string.IsNullOrWhiteSpace(TxtBatchTo.Text)) return true;
            if (!string.IsNullOrWhiteSpace(TxtSubject.Text)) return true;
            if (!string.IsNullOrWhiteSpace(_forwardedHtml)) return true;
            if (_attachments.Count > 0) return true;
            if (_richBody != null)
            {
                string plain, innerHtml;
                bool hasRich;
                ExportDocumentParts(_richBody.Document, out plain, out innerHtml, out hasRich);
                if (!string.IsNullOrWhiteSpace(plain) || hasRich) return true;
            }
            else if (!string.IsNullOrWhiteSpace(TxtBodyPlain.Text))
            {
                return true;
            }
            return false;
        }

        private void BtnSaveDraft_Click(object sender, RoutedEventArgs e)
        {
            if (_isBatchSending || _isSending) return;
            SaveCurrentDraft(true);
        }

        private void SaveCurrentDraft(bool showStatus)
        {
            string userPlain;
            string fullPlain;
            string htmlBody;
            ExportBodyDetailed(out userPlain, out fullPlain, out htmlBody);

            string richXaml = null;
            if (_richBody != null)
            {
                try
                {
                    using (MemoryStream ms = new MemoryStream())
                    {
                        TextRange range = new TextRange(_richBody.Document.ContentStart, _richBody.Document.ContentEnd);
                        range.Save(ms, DataFormats.Xaml);
                        richXaml = Encoding.UTF8.GetString(ms.ToArray());
                    }
                }
                catch { richXaml = null; }
            }

            AccountConfig acc = CmbFrom.SelectedItem as AccountConfig;
            DraftEntry draft = new DraftEntry
            {
                Id = _draftId,
                AccountId = acc != null ? acc.Id : null,
                To = TxtTo.Text ?? string.Empty,
                Cc = TxtCc.Text ?? string.Empty,
                Subject = TxtSubject.Text ?? string.Empty,
                BodyPlain = _richBody != null ? userPlain : (TxtBodyPlain.Text ?? string.Empty),
                BodyRichXaml = richXaml,
                BodyHtmlPreview = htmlBody,
                ForwardedHtml = _forwardedHtml,
                ForwardedPlain = _forwardedPlain,
                InReplyTo = _inReplyTo,
                References = _references,
                IsBatchMode = TglBatch.IsChecked == true,
                BatchTo = TxtBatchTo.Text ?? string.Empty,
                Attachments = new List<string>(_attachments)
            };

            DraftEntry saved = _store.UpsertDraft(draft);
            if (saved != null)
            {
                _draftId = saved.Id;
                if (saved.Attachments != null)
                {
                    _attachments.Clear();
                    _attachments.AddRange(saved.Attachments);
                    RebuildAttachmentChips();
                }
                _isDirty = false;
                DraftChanged = true;

                if (!string.IsNullOrWhiteSpace(saved.Subject))
                {
                    Title = "Черновик: " + saved.Subject;
                }
                if (showStatus)
                {
                    SetStatus("Черновик сохранён в «Черновики» (" + DateTime.Now.ToString("HH:mm:ss") + ")");
                }
            }
        }

        private FastRichTextBox EnsureRichBody()
        {
            if (_richBody != null) return _richBody;

            string existingText = TxtBodyPlain.Text ?? string.Empty;
            int caretIndex = TxtBodyPlain.CaretIndex;
            int selLen = TxtBodyPlain.SelectionLength;
            if (selLen > 0 && caretIndex >= 0 && caretIndex + selLen <= existingText.Length)
            {
                existingText = existingText.Remove(caretIndex, selLen);
            }

            FastRichTextBox rtb = new FastRichTextBox();
            rtb.AcceptsReturn = true;
            rtb.AcceptsTab = true;
            rtb.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            rtb.BorderThickness = new Thickness(0);
            rtb.Padding = new Thickness(10);
            rtb.FontFamily = new FontFamily("Segoe UI");
            rtb.FontSize = 13;
            rtb.Background = Brushes.Transparent;
            rtb.SetResourceReference(Control.ForegroundProperty, "TextPrimary");
            rtb.SetResourceReference(TextBoxBase.CaretBrushProperty, "TextPrimary");
            rtb.UndoLimit = 64;
            SpellCheck.SetIsEnabled(rtb, false);
            TextOptions.SetTextFormattingMode(rtb, TextFormattingMode.Display);

            FlowDocument doc = new FlowDocument();
            doc.PagePadding = new Thickness(0);
            doc.FontFamily = new FontFamily("Segoe UI");
            doc.FontSize = 13;
            doc.LineHeight = 19;
            Style pStyle = new Style(typeof(Paragraph));
            pStyle.Setters.Add(new Setter(Block.MarginProperty, new Thickness(0, 0, 0, 4)));
            doc.Resources.Add(typeof(Paragraph), pStyle);
            rtb.Document = doc;

            rtb.PreviewKeyDown += RichBody_PreviewKeyDown;
            rtb.TextChanged += Field_TextChanged;
            DataObject.AddPastingHandler(rtb, RichBody_Pasting);

            _richBody = rtb;
            BodyHost.Child = _richBody;

            PopulateRichTextWithCaret(existingText, caretIndex);
            return _richBody;
        }

        private void PopulateRichTextWithCaret(string text, int caretIndex)
        {
            if (_richBody == null) return;
            string normalized = (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
            // Пересчитываем caretIndex из исходной строки (с учётом возможных \r\n) в нормализованную
            int normCaret = 0;
            string raw = text ?? string.Empty;
            int limit = Math.Min(Math.Max(0, caretIndex), raw.Length);
            for (int i = 0; i < limit; i++)
            {
                if (raw[i] == '\r' && i + 1 < raw.Length && raw[i + 1] == '\n') continue;
                normCaret++;
            }

            _richBody.BeginChange();
            TextPointer targetPointer = null;
            try
            {
                _richBody.Document.Blocks.Clear();
                string[] lines = normalized.Split('\n');
                int pos = 0;
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i];
                    Paragraph p = new Paragraph();
                    Run r = null;
                    if (!string.IsNullOrEmpty(line))
                    {
                        r = new Run(line);
                        p.Inlines.Add(r);
                    }
                    _richBody.Document.Blocks.Add(p);

                    int lineEnd = pos + line.Length;
                    if (targetPointer == null && normCaret >= pos && normCaret <= lineEnd)
                    {
                        int offsetInLine = normCaret - pos;
                        if (r != null)
                        {
                            targetPointer = r.ContentStart.GetPositionAtOffset(offsetInLine);
                        }
                        else
                        {
                            targetPointer = p.ContentStart;
                        }
                    }
                    pos = lineEnd + 1;
                }
            }
            finally
            {
                _richBody.EndChange();
            }

            _richBody.CaretPosition = targetPointer ?? _richBody.Document.ContentEnd;
        }

        private void TxtBodyPlain_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.V &&
                (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control &&
                (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
            {
                if (Clipboard.ContainsText())
                {
                    string plain = Clipboard.GetText() ?? string.Empty;
                    int idx = TxtBodyPlain.CaretIndex;
                    TxtBodyPlain.SelectedText = plain;
                    TxtBodyPlain.CaretIndex = idx + plain.Length;
                    TxtBodyPlain.SelectionLength = 0;
                    e.Handled = true;
                }
            }
        }

        private void TxtBodyPlain_Pasting(object sender, DataObjectPastingEventArgs e)
        {
            string rawText = null;
            if (e.DataObject.GetDataPresent(DataFormats.UnicodeText))
            {
                rawText = e.DataObject.GetData(DataFormats.UnicodeText) as string;
            }
            else if (e.DataObject.GetDataPresent(DataFormats.Text))
            {
                rawText = e.DataObject.GetData(DataFormats.Text) as string;
            }

            if (string.IsNullOrEmpty(rawText)) return;

            int colCount;
            List<List<string>> rows = ParseExcelTsv(rawText, out colCount);
            if (rows != null && rows.Count >= 1 && colCount >= 2)
            {
                e.CancelCommand();
                EnsureRichBody();
                InsertTableAtCaret(rows, colCount);
                SetStatus(string.Format("Вставлена таблица {0}×{1}", rows.Count, colCount));
                return;
            }
        }

        private void RichBody_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (_richBody == null) return;
            if (e.Key == Key.V &&
                (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control &&
                (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
            {
                if (Clipboard.ContainsText())
                {
                    string plain = Clipboard.GetText();
                    _richBody.BeginChange();
                    try
                    {
                        _richBody.Selection.Text = plain ?? string.Empty;
                        _richBody.CaretPosition = _richBody.Selection.End;
                    }
                    finally
                    {
                        _richBody.EndChange();
                    }
                    e.Handled = true;
                }
            }
        }

        private void RichBody_Pasting(object sender, DataObjectPastingEventArgs e)
        {
            string rawText = null;
            if (e.DataObject.GetDataPresent(DataFormats.UnicodeText))
            {
                rawText = e.DataObject.GetData(DataFormats.UnicodeText) as string;
            }
            else if (e.DataObject.GetDataPresent(DataFormats.Text))
            {
                rawText = e.DataObject.GetData(DataFormats.Text) as string;
            }

            if (string.IsNullOrEmpty(rawText)) return;

            int colCount;
            List<List<string>> rows = ParseExcelTsv(rawText, out colCount);
            if (rows != null && rows.Count >= 1 && colCount >= 2)
            {
                e.CancelCommand();
                InsertTableAtCaret(rows, colCount);
                SetStatus(string.Format("Вставлена таблица {0}×{1}", rows.Count, colCount));
                return;
            }

            // Для обычного текста вставляем чистый Unicode без посторонних шрифтов/фонов
            if (e.DataObject.GetDataPresent(DataFormats.UnicodeText))
            {
                e.FormatToApply = DataFormats.UnicodeText;
            }
        }

        private static List<List<string>> ParseExcelTsv(string raw, out int maxCols)
        {
            maxCols = 0;
            if (string.IsNullOrEmpty(raw) || raw.IndexOf('\t') < 0) return null;

            List<List<string>> rows = new List<List<string>>();
            List<string> currentRow = new List<string>();
            StringBuilder cell = new StringBuilder();
            bool inQuotes = false;
            bool atCellStart = true;

            int len = raw.Length;
            for (int i = 0; i < len; i++)
            {
                char c = raw[i];
                if (inQuotes)
                {
                    if (c == '"')
                    {
                        if (i + 1 < len && raw[i + 1] == '"')
                        {
                            cell.Append('"');
                            i++;
                        }
                        else if (i + 1 >= len || raw[i + 1] == '\t' || raw[i + 1] == '\r' || raw[i + 1] == '\n')
                        {
                            inQuotes = false;
                        }
                        else
                        {
                            cell.Append('"');
                        }
                    }
                    else
                    {
                        cell.Append(c);
                    }
                }
                else
                {
                    if (atCellStart && c == '"')
                    {
                        inQuotes = true;
                        atCellStart = false;
                    }
                    else if (c == '\t')
                    {
                        currentRow.Add(cell.ToString().Trim());
                        cell.Clear();
                        atCellStart = true;
                    }
                    else if (c == '\r' || c == '\n')
                    {
                        if (c == '\r' && i + 1 < len && raw[i + 1] == '\n') i++;
                        currentRow.Add(cell.ToString().Trim());
                        cell.Clear();
                        rows.Add(currentRow);
                        currentRow = new List<string>();
                        atCellStart = true;
                    }
                    else
                    {
                        cell.Append(c);
                        atCellStart = false;
                    }
                }
            }

            if (cell.Length > 0 || currentRow.Count > 0)
            {
                currentRow.Add(cell.ToString().Trim());
                rows.Add(currentRow);
            }

            // Убираем пустые завершающие строки, которые Excel всегда добавляет в конец буфера
            while (rows.Count > 0 && rows[rows.Count - 1].All(s => string.IsNullOrEmpty(s)))
            {
                rows.RemoveAt(rows.Count - 1);
            }

            if (rows.Count == 0) return null;

            foreach (List<string> r in rows)
            {
                if (r.Count > maxCols) maxCols = r.Count;
            }
            if (maxCols < 2) return null;

            // Не превращаем в таблицу одиночную строку с ведущим отступом табом ("\tтекст")
            if (rows.Count == 1 && rows[0].Count == 2 && string.IsNullOrEmpty(rows[0][0]))
            {
                return null;
            }

            foreach (List<string> r in rows)
            {
                while (r.Count < maxCols) r.Add(string.Empty);
            }

            return rows;
        }

        private void InsertTableAtCaret(List<List<string>> rows, int colCount)
        {
            // Оцениваем относительную ширину колонок по длине текста
            double[] weights = new double[colCount];
            for (int c = 0; c < colCount; c++)
            {
                int maxLen = 4;
                for (int r = 0; r < rows.Count; r++)
                {
                    string val = rows[r][c] ?? string.Empty;
                    int lineLen = 0;
                    foreach (string line in val.Split('\n'))
                    {
                        if (line.Length > lineLen) lineLen = line.Length;
                    }
                    if (lineLen > maxLen) maxLen = lineLen;
                }
                if (maxLen > 60) maxLen = 60;
                weights[c] = maxLen;
            }

            Table table = new Table();
            table.CellSpacing = 0;
            table.Margin = new Thickness(0, 6, 0, 6);
            table.BorderThickness = new Thickness(1, 1, 0, 0);
            table.SetResourceReference(Table.BorderBrushProperty, "BorderInput");

            for (int c = 0; c < colCount; c++)
            {
                TableColumn col = new TableColumn();
                col.Width = new GridLength(weights[c], GridUnitType.Star);
                table.Columns.Add(col);
            }

            TableRowGroup group = new TableRowGroup();
            for (int r = 0; r < rows.Count; r++)
            {
                TableRow tr = new TableRow();
                for (int c = 0; c < colCount; c++)
                {
                    TableCell tc = new TableCell();
                    tc.BorderThickness = new Thickness(0, 0, 1, 1);
                    tc.SetResourceReference(TableCell.BorderBrushProperty, "BorderInput");
                    tc.Padding = new Thickness(8, 5, 8, 5);

                    string val = (rows[r][c] ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
                    string[] cellLines = val.Split('\n');
                    Paragraph cellPara = new Paragraph();
                    cellPara.Margin = new Thickness(0);
                    for (int li = 0; li < cellLines.Length; li++)
                    {
                        if (li > 0) cellPara.Inlines.Add(new LineBreak());
                        if (!string.IsNullOrEmpty(cellLines[li]))
                        {
                            cellPara.Inlines.Add(new Run(cellLines[li]));
                        }
                    }
                    tc.Blocks.Add(cellPara);
                    tr.Cells.Add(tc);
                }
                group.Rows.Add(tr);
            }
            table.RowGroups.Add(group);

            FastRichTextBox rtb = EnsureRichBody();
            rtb.BeginChange();
            try
            {
                if (!rtb.Selection.IsEmpty)
                {
                    rtb.Selection.Text = string.Empty;
                }

                BlockCollection blocks = rtb.Document.Blocks;
                Block topBlock = FindTopLevelBlock(rtb.CaretPosition);
                Paragraph afterPara = null;

                Paragraph curPara = topBlock as Paragraph;
                if (curPara != null)
                {
                    string paraText = new TextRange(curPara.ContentStart, curPara.ContentEnd).Text;
                    if (string.IsNullOrEmpty(paraText))
                    {
                        blocks.InsertBefore(curPara, table);
                        afterPara = curPara;
                    }
                    else
                    {
                        bool atStart = rtb.CaretPosition.CompareTo(curPara.ContentStart) <= 0;
                        bool atEnd = rtb.CaretPosition.CompareTo(curPara.ContentEnd) >= 0;
                        if (atStart)
                        {
                            blocks.InsertBefore(curPara, table);
                            afterPara = curPara;
                        }
                        else if (atEnd)
                        {
                            blocks.InsertAfter(curPara, table);
                            afterPara = table.NextBlock as Paragraph;
                            if (afterPara == null)
                            {
                                afterPara = new Paragraph();
                                blocks.InsertAfter(table, afterPara);
                            }
                        }
                        else
                        {
                            TextPointer newStart = rtb.CaretPosition.InsertParagraphBreak();
                            Paragraph splitRight = FindTopLevelBlock(newStart) as Paragraph;
                            if (splitRight != null)
                            {
                                blocks.InsertBefore(splitRight, table);
                                afterPara = splitRight;
                            }
                            else
                            {
                                blocks.InsertAfter(curPara, table);
                                afterPara = new Paragraph();
                                blocks.InsertAfter(table, afterPara);
                            }
                        }
                    }
                }
                else if (topBlock != null)
                {
                    blocks.InsertAfter(topBlock, table);
                    afterPara = table.NextBlock as Paragraph;
                    if (afterPara == null)
                    {
                        afterPara = new Paragraph();
                        blocks.InsertAfter(table, afterPara);
                    }
                }
                else
                {
                    blocks.Add(table);
                    afterPara = new Paragraph();
                    blocks.Add(afterPara);
                }

                if (afterPara != null)
                {
                    rtb.CaretPosition = afterPara.ContentStart;
                }
            }
            finally
            {
                rtb.EndChange();
            }
            MarkDirty();
            rtb.Focus();
        }

        private Block FindTopLevelBlock(TextPointer pointer)
        {
            if (pointer == null || _richBody == null) return null;
            DependencyObject node = pointer.Parent;
            Block lastBlock = null;
            while (node != null && node != _richBody.Document)
            {
                Block b = node as Block;
                if (b != null) lastBlock = b;
                node = LogicalTreeHelper.GetParent(node);
            }
            return lastBlock;
        }

        private void BtnDetachForwardHtml_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_forwardedHtml)) return;
            string plainAppend = _forwardedPlain ?? string.Empty;
            _forwardedHtml = null;
            _forwardedPlain = null;
            PanelForwardPreview.Visibility = Visibility.Collapsed;
            MarkDirty();

            if (!string.IsNullOrEmpty(plainAppend))
            {
                if (_richBody != null)
                {
                    _richBody.BeginChange();
                    try
                    {
                        string[] lines = plainAppend.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                        foreach (string line in lines)
                        {
                            Paragraph p = new Paragraph();
                            if (!string.IsNullOrEmpty(line)) p.Inlines.Add(new Run(line));
                            _richBody.Document.Blocks.Add(p);
                        }
                    }
                    finally
                    {
                        _richBody.EndChange();
                    }
                }
                else
                {
                    string cur = TxtBodyPlain.Text ?? string.Empty;
                    TxtBodyPlain.Text = string.IsNullOrEmpty(cur)
                        ? plainAppend
                        : (cur.TrimEnd('\r', '\n') + "\r\n\r\n" + plainAppend.TrimStart('\r', '\n'));
                }
            }
        }

        private void ExportBody(out string plainText, out string htmlBody)
        {
            string userPlain;
            ExportBodyDetailed(out userPlain, out plainText, out htmlBody);
        }

        private void ExportBodyDetailed(out string userPlain, out string plainText, out string htmlBody)
        {
            string userInnerHtml;
            bool userHasRich = false;

            if (_richBody != null)
            {
                ExportDocumentParts(_richBody.Document, out userPlain, out userInnerHtml, out userHasRich);
            }
            else
            {
                userPlain = (TxtBodyPlain.Text ?? string.Empty).TrimEnd('\r', '\n');
                userInnerHtml = ConvertPlainTextToHtml(userPlain);
                userHasRich = false;
            }

            if (!string.IsNullOrEmpty(_forwardedHtml))
            {
                string fwdPlain = _forwardedPlain ?? string.Empty;
                if (string.IsNullOrWhiteSpace(userPlain))
                {
                    plainText = fwdPlain.TrimStart('\r', '\n');
                }
                else
                {
                    plainText = userPlain + "\r\n\r\n" + fwdPlain.TrimStart('\r', '\n');
                }

                StringBuilder fullHtml = new StringBuilder();
                fullHtml.Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head>");
                fullHtml.Append("<body style=\"margin:0;padding:0;\">");
                fullHtml.Append("<div style=\"font-family:Segoe UI,Arial,sans-serif;font-size:13px;line-height:1.45;\">");
                if (!string.IsNullOrWhiteSpace(userPlain) || userHasRich)
                {
                    fullHtml.Append(userInnerHtml);
                    fullHtml.Append("<br>");
                }
                fullHtml.Append(_forwardedHtml);
                fullHtml.Append("</div></body></html>");
                htmlBody = fullHtml.ToString();
                return;
            }

            plainText = userPlain;
            if (userHasRich)
            {
                htmlBody = "<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head>" +
                           "<body style=\"margin:0;padding:0;\">" +
                           "<div style=\"font-family:Segoe UI,Arial,sans-serif;font-size:13px;line-height:1.45;\">" +
                           userInnerHtml +
                           "</div></body></html>";
            }
            else
            {
                htmlBody = null;
            }
        }

        private static string ConvertPlainTextToHtml(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return string.Empty;
            string[] lines = plain.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < lines.Length; i++)
            {
                if (string.IsNullOrEmpty(lines[i]))
                {
                    sb.Append("<p style=\"margin:0 0 8px 0;\">&nbsp;</p>");
                }
                else
                {
                    sb.Append("<p style=\"margin:0 0 8px 0;\">").Append(WebUtility.HtmlEncode(lines[i])).Append("</p>");
                }
            }
            return sb.ToString();
        }

        private static void ExportDocumentParts(FlowDocument doc, out string plainText, out string innerHtml, out bool hasRich)
        {
            StringBuilder plainSb = new StringBuilder();
            StringBuilder htmlSb = new StringBuilder();
            hasRich = false;

            foreach (Block block in doc.Blocks)
            {
                AppendBlockExport(block, plainSb, htmlSb, ref hasRich);
            }

            plainText = plainSb.ToString().TrimEnd('\r', '\n');
            innerHtml = htmlSb.ToString();
        }

        private static void AppendBlockExport(Block block, StringBuilder plainSb, StringBuilder htmlSb, ref bool hasRich)
        {
            Paragraph p = block as Paragraph;
            if (p != null)
            {
                StringBuilder pPlain = new StringBuilder();
                StringBuilder pHtml = new StringBuilder();
                AppendInlinesExport(p.Inlines, pPlain, pHtml, ref hasRich);
                plainSb.AppendLine(pPlain.ToString());
                if (pHtml.Length == 0)
                {
                    htmlSb.Append("<p style=\"margin:0 0 8px 0;\">&nbsp;</p>");
                }
                else
                {
                    htmlSb.Append("<p style=\"margin:0 0 8px 0;\">").Append(pHtml.ToString()).Append("</p>");
                }
                return;
            }

            Table tbl = block as Table;
            if (tbl != null)
            {
                hasRich = true;
                htmlSb.Append("<table cellpadding=\"0\" cellspacing=\"0\" style=\"border-collapse:collapse;margin:8px 0;font-family:Segoe UI,Arial,sans-serif;font-size:13px;\">");
                foreach (TableRowGroup grp in tbl.RowGroups)
                {
                    foreach (TableRow row in grp.Rows)
                    {
                        htmlSb.Append("<tr>");
                        List<string> plainCells = new List<string>();
                        foreach (TableCell cell in row.Cells)
                        {
                            StringBuilder cellPlain = new StringBuilder();
                            StringBuilder cellHtml = new StringBuilder();
                            int bIdx = 0;
                            foreach (Block cb in cell.Blocks)
                            {
                                Paragraph cp = cb as Paragraph;
                                if (cp != null)
                                {
                                    if (bIdx > 0)
                                    {
                                        cellPlain.Append(" / ");
                                        cellHtml.Append("<br>");
                                    }
                                    AppendInlinesExport(cp.Inlines, cellPlain, cellHtml, ref hasRich);
                                    bIdx++;
                                }
                            }
                            plainCells.Add(cellPlain.ToString().Trim());
                            string cellContent = cellHtml.Length > 0 ? cellHtml.ToString() : "&nbsp;";
                            htmlSb.Append("<td style=\"border:1px solid #cbd5e1;padding:6px 10px;vertical-align:top;text-align:left;\">")
                                  .Append(cellContent)
                                  .Append("</td>");
                        }
                        plainSb.AppendLine(string.Join(" | ", plainCells));
                        htmlSb.Append("</tr>");
                    }
                }
                htmlSb.Append("</table>");
                return;
            }

            System.Windows.Documents.List list = block as System.Windows.Documents.List;
            if (list != null)
            {
                hasRich = true;
                htmlSb.Append("<ul style=\"margin:4px 0 8px 20px;padding:0;\">");
                foreach (ListItem li in list.ListItems)
                {
                    StringBuilder liPlain = new StringBuilder();
                    StringBuilder liHtml = new StringBuilder();
                    foreach (Block lb in li.Blocks)
                    {
                        Paragraph lp = lb as Paragraph;
                        if (lp != null)
                        {
                            AppendInlinesExport(lp.Inlines, liPlain, liHtml, ref hasRich);
                        }
                    }
                    plainSb.AppendLine("• " + liPlain.ToString());
                    htmlSb.Append("<li>").Append(liHtml.ToString()).Append("</li>");
                }
                htmlSb.Append("</ul>");
            }
        }

        private static void AppendInlinesExport(InlineCollection inlines, StringBuilder plainSb, StringBuilder htmlSb, ref bool hasRich)
        {
            foreach (Inline inline in inlines)
            {
                Run run = inline as Run;
                if (run != null)
                {
                    string t = run.Text ?? string.Empty;
                    plainSb.Append(t);
                    string enc = WebUtility.HtmlEncode(t);
                    bool isBold = run.FontWeight >= FontWeights.SemiBold;
                    bool isItalic = run.FontStyle == FontStyles.Italic;
                    bool isUnderline = run.TextDecorations != null && run.TextDecorations.Contains(TextDecorations.Underline[0]);
                    if (isBold || isItalic || isUnderline) hasRich = true;

                    if (isBold) htmlSb.Append("<b>");
                    if (isItalic) htmlSb.Append("<i>");
                    if (isUnderline) htmlSb.Append("<u>");
                    htmlSb.Append(enc);
                    if (isUnderline) htmlSb.Append("</u>");
                    if (isItalic) htmlSb.Append("</i>");
                    if (isBold) htmlSb.Append("</b>");
                    continue;
                }

                if (inline is LineBreak)
                {
                    plainSb.Append("\r\n");
                    htmlSb.Append("<br>");
                    continue;
                }

                Span span = inline as Span;
                if (span != null)
                {
                    bool isBold = span is Bold || span.FontWeight >= FontWeights.SemiBold;
                    bool isItalic = span is Italic || span.FontStyle == FontStyles.Italic;
                    bool isUnderline = span is Underline || (span.TextDecorations != null && span.TextDecorations.Contains(TextDecorations.Underline[0]));
                    if (isBold || isItalic || isUnderline) hasRich = true;

                    if (isBold) htmlSb.Append("<b>");
                    if (isItalic) htmlSb.Append("<i>");
                    if (isUnderline) htmlSb.Append("<u>");
                    AppendInlinesExport(span.Inlines, plainSb, htmlSb, ref hasRich);
                    if (isUnderline) htmlSb.Append("</u>");
                    if (isItalic) htmlSb.Append("</i>");
                    if (isBold) htmlSb.Append("</b>");
                }
            }
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.S && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                if (BtnSaveDraft.IsEnabled && !_isBatchSending && !_isSending)
                {
                    e.Handled = true;
                    SaveCurrentDraft(true);
                }
                return;
            }
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                if (BtnSend.IsEnabled)
                {
                    e.Handled = true;
                    PopupSuggest.IsOpen = false;
                    BtnSend_Click(BtnSend, new RoutedEventArgs());
                }
            }
        }

        private void RecipientBox_GotFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            _activeRecipientBox = sender as TextBox;
            if (_skipSuggestOnFirstFocus)
            {
                _skipSuggestOnFirstFocus = false;
                return;
            }
            ScheduleSuggestions(false);
        }

        private void RecipientBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            _suggestTimer.Stop();
            if (!LstSuggest.IsKeyboardFocusWithin && !PopupSuggest.IsMouseOver)
            {
                PopupSuggest.IsOpen = false;
            }
        }

        private void RecipientBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            MarkDirty();
            RaiseHeaderChanged();
            if (_suppressSuggest) return;
            TextBox tb = sender as TextBox;
            _activeRecipientBox = tb;
            ScheduleSuggestions(true);
        }

        private void ScheduleSuggestions(bool showEvenIfEmpty)
        {
            _suggestShowIfEmpty = showEvenIfEmpty;
            _suggestTimer.Stop();
            _suggestTimer.Start();
        }

        private void SuggestTimer_Tick(object sender, EventArgs e)
        {
            _suggestTimer.Stop();
            if (_activeRecipientBox != null && _activeRecipientBox.IsKeyboardFocused)
            {
                UpdateSuggestions(_activeRecipientBox, _suggestShowIfEmpty);
            }
        }

        private void BatchCountTimer_Tick(object sender, EventArgs e)
        {
            _batchCountTimer.Stop();
            UpdateBatchCountUi();
        }

        private void UpdateSuggestions(TextBox tb, bool showEvenIfEmpty)
        {
            if (tb == null) return;
            string currentToken = GetCurrentRecipientToken(tb.Text);
            if (!showEvenIfEmpty && string.IsNullOrEmpty(currentToken))
            {
                // При фокусе на пустом поле «Кому» можно сразу показать недавних получателей
                if (tb != TxtTo)
                {
                    PopupSuggest.IsOpen = false;
                    return;
                }
            }

            List<ContactEntry> matches = _store.SuggestContacts(currentToken, 8);
            if (matches.Count == 0)
            {
                PopupSuggest.IsOpen = false;
                return;
            }

            LstSuggest.ItemsSource = matches;
            LstSuggest.SelectedIndex = 0;
            PopupSuggest.PlacementTarget = tb;
            PopupSuggest.MinWidth = Math.Max(320, tb.ActualWidth);
            PopupSuggest.IsOpen = true;
        }

        private static string GetCurrentRecipientToken(string fullText)
        {
            if (string.IsNullOrEmpty(fullText)) return string.Empty;
            int idx = fullText.LastIndexOfAny(new char[] { ',', ';' });
            return (idx >= 0 ? fullText.Substring(idx + 1) : fullText).Trim();
        }

        private void ApplySelectedSuggestion(ContactEntry contact)
        {
            if (contact == null || _activeRecipientBox == null) return;
            string text = _activeRecipientBox.Text ?? string.Empty;
            int idx = text.LastIndexOfAny(new char[] { ',', ';' });
            string prefix = idx >= 0 ? text.Substring(0, idx + 1) + " " : string.Empty;

            _suppressSuggest = true;
            _activeRecipientBox.Text = prefix + contact.Formatted + ", ";
            _activeRecipientBox.CaretIndex = _activeRecipientBox.Text.Length;
            _suppressSuggest = false;
            PopupSuggest.IsOpen = false;
            _activeRecipientBox.Focus();
        }

        private void RecipientBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            // Прямой Tab из «Кому» ведёт в «Тему». Если открыт попап подсказок,
            // Tab сначала выбирает подсвеченный адрес (обрабатывается ниже).
            if (sender == TxtTo && e.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None &&
                (!PopupSuggest.IsOpen || LstSuggest.SelectedItem == null))
            {
                e.Handled = true;
                TxtSubject.Focus();
                TxtSubject.CaretIndex = TxtSubject.Text == null ? 0 : TxtSubject.Text.Length;
                return;
            }

            if (!PopupSuggest.IsOpen) return;

            if (e.Key == Key.Down)
            {
                if (LstSuggest.Items.Count > 0)
                {
                    LstSuggest.SelectedIndex = (LstSuggest.SelectedIndex + 1) % LstSuggest.Items.Count;
                }
                e.Handled = true;
            }
            else if (e.Key == Key.Up)
            {
                if (LstSuggest.Items.Count > 0)
                {
                    LstSuggest.SelectedIndex = (LstSuggest.SelectedIndex - 1 + LstSuggest.Items.Count) % LstSuggest.Items.Count;
                }
                e.Handled = true;
            }
            else if ((e.Key == Key.Enter || e.Key == Key.Tab) && (Keyboard.Modifiers & ModifierKeys.Control) == 0)
            {
                ContactEntry sel = LstSuggest.SelectedItem as ContactEntry;
                if (sel != null)
                {
                    ApplySelectedSuggestion(sel);
                    e.Handled = true;
                }
            }
            else if (e.Key == Key.Escape)
            {
                PopupSuggest.IsOpen = false;
                e.Handled = true;
            }
        }

        private void LstSuggest_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            ContactEntry sel = LstSuggest.SelectedItem as ContactEntry;
            if (sel != null)
            {
                ApplySelectedSuggestion(sel);
            }
        }

        private void BtnAttach_Click(object sender, RoutedEventArgs e)
        {
            OpenFileDialog dlg = new OpenFileDialog();
            dlg.Multiselect = true;
            if (dlg.ShowDialog(this) != true) return;

            foreach (string path in dlg.FileNames)
            {
                if (!_attachments.Contains(path))
                {
                    _attachments.Add(path);
                }
            }
            MarkDirty();
            RebuildAttachmentChips();
        }

        private void Window_PreviewDragOver(object sender, DragEventArgs e)
        {
            // Перехватываем только файлы; обычный текст и перетаскивание внутри
            // RichTextBox должны работать как раньше.
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }

        private void Window_PreviewDrop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            string[] paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (paths == null || paths.Length == 0) return;
            e.Handled = true;

            int added = 0;
            int skipped = 0;
            foreach (string path in paths)
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path) || _attachments.Contains(path))
                {
                    skipped++;
                    continue;
                }
                _attachments.Add(path);
                added++;
            }

            if (added == 0)
            {
                SetStatus("Эти файлы уже прикреплены или недоступны.");
                return;
            }

            MarkDirty();
            RebuildAttachmentChips();

            string message = added == 1 && paths.Length == 1
                ? "Файл добавлен во вложение: " + Path.GetFileName(paths[0])
                : string.Format("Добавлено вложений: {0}.", added);
            if (skipped > 0) message += string.Format(" Пропущено: {0}.", skipped);
            SetStatus(message);
        }

        private void RebuildAttachmentChips()
        {
            if (TxtDropHint != null)
            {
                TxtDropHint.Visibility = _attachments.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            PanelAttachments.Children.Clear();
            foreach (string path in _attachments)
            {
                string captured = path;
                string fileName = Path.GetFileName(path);
                string shortName = AttachmentBadge.MakeShortName(fileName, 20);
                AttachmentStyleInfo st = AttachmentBadge.GetStyleForFile(fileName);

                Border chip = new Border();
                chip.Background = (Brush)new BrushConverter().ConvertFromString(st.BackgroundHex);
                chip.BorderBrush = (Brush)new BrushConverter().ConvertFromString(st.BorderHex);
                chip.BorderThickness = new Thickness(1);
                chip.CornerRadius = new CornerRadius(4);
                chip.Padding = new Thickness(6, 2, 4, 2);
                chip.Margin = new Thickness(0, 2, 6, 2);
                chip.ToolTip = path;

                StackPanel sp = new StackPanel { Orientation = Orientation.Horizontal };
                sp.Children.Add(new TextBlock
                {
                    Text = shortName,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = (Brush)new BrushConverter().ConvertFromString(st.ForegroundHex),
                    VerticalAlignment = VerticalAlignment.Center
                });

                Button rm = new Button
                {
                    Content = "×",
                    Padding = new Thickness(4, 0, 4, 0),
                    Margin = new Thickness(4, 0, 0, 0),
                    BorderThickness = new Thickness(0),
                    Background = Brushes.Transparent,
                    Foreground = (Brush)new BrushConverter().ConvertFromString(st.ForegroundHex),
                    FontSize = 11
                };
                rm.Click += delegate
                {
                    _attachments.Remove(captured);
                    MarkDirty();
                    RebuildAttachmentChips();
                };
                sp.Children.Add(rm);
                chip.Child = sp;
                PanelAttachments.Children.Add(chip);
            }
        }

        private void TglBatch_Click(object sender, RoutedEventArgs e)
        {
            MarkDirty();
            RaiseHeaderChanged();
            ApplyBatchModeUi(TglBatch.IsChecked == true);
        }

        private void ApplyBatchModeUi(bool isBatch)
        {
            PopupSuggest.IsOpen = false;
            if (isBatch)
            {
                LblTo.Text = "Список:";
                LblTo.VerticalAlignment = VerticalAlignment.Top;
                LblTo.Margin = new Thickness(0, 5, 0, 0);
                TxtTo.Visibility = Visibility.Collapsed;
                PanelBatchTo.Visibility = Visibility.Visible;
                LblCc.Visibility = Visibility.Collapsed;
                TxtCc.Visibility = Visibility.Collapsed;

                if (string.IsNullOrWhiteSpace(TxtBatchTo.Text) && !string.IsNullOrWhiteSpace(TxtTo.Text))
                {
                    int ignored;
                    List<string> moved = ParseBatchRecipients(TxtTo.Text, out ignored);
                    if (moved.Count > 0)
                    {
                        TxtBatchTo.Text = string.Join(Environment.NewLine, moved);
                    }
                }

                TxtBtnSend.Text = "Разослать по списку";
                BtnSend.ToolTip = "Отправить каждому адресату по очереди отдельным письмом (Ctrl+Enter)";
                if (string.IsNullOrWhiteSpace(TxtSubject.Text))
                {
                    Title = "Рассылка по списку";
                }
                if (Height < 600) Height = 600;
                UpdateBatchCountUi();
            }
            else
            {
                LblTo.Text = "Кому:";
                LblTo.VerticalAlignment = VerticalAlignment.Center;
                LblTo.Margin = new Thickness(0);
                TxtTo.Visibility = Visibility.Visible;
                PanelBatchTo.Visibility = Visibility.Collapsed;
                LblCc.Visibility = Visibility.Visible;
                TxtCc.Visibility = Visibility.Visible;

                if (string.IsNullOrWhiteSpace(TxtTo.Text) && !string.IsNullOrWhiteSpace(TxtBatchTo.Text))
                {
                    int ignored;
                    List<string> moved = ParseBatchRecipients(TxtBatchTo.Text, out ignored);
                    if (moved.Count > 0)
                    {
                        _suppressSuggest = true;
                        TxtTo.Text = string.Join(", ", moved);
                        _suppressSuggest = false;
                    }
                }

                TxtBtnSend.Text = "Отправить (Ctrl+Enter)";
                BtnSend.ToolTip = "Отправить письмо (Ctrl+Enter)";
                if (Title == "Рассылка по списку")
                {
                    Title = "Новое письмо";
                }
            }
        }

        private void TxtBatchTo_TextChanged(object sender, TextChangedEventArgs e)
        {
            MarkDirty();
            TxtBatchHint.Visibility = string.IsNullOrEmpty(TxtBatchTo.Text) ? Visibility.Visible : Visibility.Collapsed;
            _batchCountTimer.Stop();
            _batchCountTimer.Start();
        }

        private void UpdateBatchCountUi()
        {
            int invalidLines;
            List<string> list = ParseBatchRecipients(TxtBatchTo.Text, out invalidLines);
            StringBuilder sb = new StringBuilder();
            sb.AppendFormat("Адресатов: {0} (каждый получит отдельное письмо)", list.Count);
            if (invalidLines > 0)
            {
                sb.AppendFormat(" · без email: {0}", invalidLines);
            }
            if (list.Count > 50)
            {
                sb.Append(" · Внимание: >50 писем подряд может ограничить провайдер");
                TxtBatchCount.SetResourceReference(TextBlock.ForegroundProperty, "DangerBtnFg");
            }
            else
            {
                TxtBatchCount.SetResourceReference(TextBlock.ForegroundProperty, "TextMuted");
            }
            TxtBatchCount.Text = sb.ToString();
        }

        private static List<string> ParseBatchRecipients(string raw, out int invalidLines)
        {
            invalidLines = 0;
            List<string> result = new List<string>();
            if (string.IsNullOrWhiteSpace(raw)) return result;

            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string normalized = raw.Replace("\r\n", "\n").Replace('\r', '\n');
            string[] lines = normalized.Split('\n');
            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line)) continue;

                bool lineHadValid = false;
                string[] cells = line.Split(new char[] { ',', ';', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (string rawCell in cells)
                {
                    string addr = ExtractValidEmailFromCell(rawCell);
                    if (!string.IsNullOrEmpty(addr))
                    {
                        lineHadValid = true;
                        if (seen.Add(addr))
                        {
                            result.Add(addr);
                        }
                    }
                }

                if (!lineHadValid)
                {
                    invalidLines++;
                }
            }

            return result;
        }

        private static string ExtractValidEmailFromCell(string cell)
        {
            if (string.IsNullOrWhiteSpace(cell)) return null;
            string extracted = SmtpClientEx.ExtractEmailAddress(cell);
            if (IsValidEmail(extracted)) return extracted;

            string[] tokens = cell.Split(new char[] { ' ', '\t', '"', '\'', '(', ')', '<', '>' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string tok in tokens)
            {
                string clean = tok.Trim('.', ',', ';', ':');
                if (IsValidEmail(clean)) return clean;
            }
            return null;
        }

        private static bool IsValidEmail(string addr)
        {
            if (string.IsNullOrWhiteSpace(addr)) return false;
            if (addr.IndexOfAny(new char[] { ' ', '\t', '\r', '\n', '<', '>', ',', ';' }) >= 0) return false;
            int at = addr.IndexOf('@');
            if (at <= 0 || at != addr.LastIndexOf('@') || at >= addr.Length - 3) return false;
            string domain = addr.Substring(at + 1);
            int dot = domain.IndexOf('.');
            if (dot <= 0 || dot >= domain.Length - 1) return false;
            if (domain.EndsWith(".")) return false;
            return true;
        }

        private void RefreshSavedListsCombo(string selectId)
        {
            _suppressListSelection = true;
            CmbSavedLists.ItemsSource = null;
            List<MailingListEntry> items = new List<MailingListEntry>(_store.MailingLists);
            CmbSavedLists.ItemsSource = items;
            if (!string.IsNullOrEmpty(selectId))
            {
                MailingListEntry match = items.FirstOrDefault(x => x.Id == selectId);
                CmbSavedLists.SelectedItem = match;
            }
            else
            {
                CmbSavedLists.SelectedItem = null;
            }
            BtnDeleteList.IsEnabled = CmbSavedLists.SelectedItem != null;
            _suppressListSelection = false;
        }

        private void SetStatus(string text, bool showProgress = false, bool indeterminate = true, double value = 0, double maximum = 100)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                TxtStatus.Text = string.Empty;
                PrgSend.IsIndeterminate = false;
                PrgSend.Visibility = Visibility.Collapsed;
                BannerStatus.Visibility = Visibility.Collapsed;
                return;
            }

            TxtStatus.Text = text;
            BannerStatus.Visibility = Visibility.Visible;
            if (showProgress)
            {
                PrgSend.Visibility = Visibility.Visible;
                PrgSend.IsIndeterminate = indeterminate;
                if (!indeterminate)
                {
                    PrgSend.Maximum = maximum > 0 ? maximum : 1;
                    PrgSend.Value = Math.Max(0, Math.Min(value, PrgSend.Maximum));
                }
            }
            else
            {
                PrgSend.IsIndeterminate = false;
                PrgSend.Visibility = Visibility.Collapsed;
            }
        }

        private void ShowSendStage(string text)
        {
            Dispatcher.BeginInvoke(new Action(() => SetStatus(text, true, true)));
        }

        private void CmbSavedLists_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressListSelection) return;
            MailingListEntry sel = CmbSavedLists.SelectedItem as MailingListEntry;
            BtnDeleteList.IsEnabled = sel != null;
            if (sel == null) return;

            List<string> list = sel.Recipients ?? new List<string>();
            TxtBatchTo.Text = string.Join(Environment.NewLine, list);
            SetStatus(string.Format("Загружен список «{0}» ({1})", sel.Name, list.Count));
        }

        private void BtnSaveList_Click(object sender, RoutedEventArgs e)
        {
            int ignored;
            List<string> recipients = ParseBatchRecipients(TxtBatchTo.Text, out ignored);
            if (recipients.Count == 0)
            {
                MessageBox.Show("Сначала добавьте хотя бы один корректный email в поле списка.", "Сохранение списка", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            MailingListEntry currentSel = CmbSavedLists.SelectedItem as MailingListEntry;
            string defaultName = currentSel != null ? currentSel.Name : string.Empty;
            string enteredName = PromptListName(defaultName, recipients.Count);
            if (string.IsNullOrWhiteSpace(enteredName)) return;

            string cleanName = enteredName.Trim();
            MailingListEntry existingByName = _store.MailingLists.FirstOrDefault(x => string.Equals(x.Name, cleanName, StringComparison.OrdinalIgnoreCase));
            if (existingByName != null && (currentSel == null || existingByName.Id != currentSel.Id))
            {
                MessageBoxResult overwrite = MessageBox.Show(
                    string.Format("Список «{0}» уже существует ({1} адресов). Перезаписать его текущим списком ({2} адресов)?",
                        existingByName.Name,
                        existingByName.Recipients != null ? existingByName.Recipients.Count : 0,
                        recipients.Count),
                    "Перезапись списка",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (overwrite != MessageBoxResult.Yes) return;
            }

            MailingListEntry saved = _store.UpsertMailingList(cleanName, recipients);
            RefreshSavedListsCombo(saved != null ? saved.Id : null);
            SetStatus(string.Format("Список «{0}» сохранён ({1})", cleanName, recipients.Count));
        }

        private void BtnDeleteList_Click(object sender, RoutedEventArgs e)
        {
            MailingListEntry sel = CmbSavedLists.SelectedItem as MailingListEntry;
            if (sel == null) return;

            MessageBoxResult res = MessageBox.Show(
                string.Format("Удалить сохранённый список «{0}»?", sel.Name),
                "Удаление списка",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes) return;

            _store.DeleteMailingList(sel.Id);
            RefreshSavedListsCombo(null);
            SetStatus("Список удалён.");
        }

        private string PromptListName(string initialName, int recipientCount)
        {
            Window dlg = new Window
            {
                Title = "Сохранить список рассылки",
                Owner = this,
                Width = 390,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false
            };
            dlg.SetResourceReference(Window.BackgroundProperty, "BgWindow");
            dlg.SetResourceReference(Window.ForegroundProperty, "TextPrimary");

            StackPanel root = new StackPanel { Margin = new Thickness(14) };
            TextBlock label = new TextBlock
            {
                Text = string.Format("Название списка ({0} адресов):", recipientCount),
                FontSize = 12,
                Margin = new Thickness(0, 0, 0, 6)
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondary");

            TextBox txt = new TextBox
            {
                Text = initialName ?? string.Empty,
                Height = 28,
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(6, 0, 6, 0),
                FontSize = 12.5
            };

            StackPanel buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 12, 0, 0)
            };

            Button btnOk = new Button
            {
                Content = "Сохранить",
                IsDefault = true,
                MinWidth = 88,
                Margin = new Thickness(0, 0, 6, 0)
            };
            btnOk.Style = (Style)FindResource("PrimaryButton");
            btnOk.Click += delegate
            {
                if (string.IsNullOrWhiteSpace(txt.Text))
                {
                    MessageBox.Show(dlg, "Введите название списка.", "Сохранение списка", MessageBoxButton.OK, MessageBoxImage.Warning);
                    txt.Focus();
                    return;
                }
                dlg.DialogResult = true;
            };

            Button btnCancel = new Button
            {
                Content = "Отмена",
                IsCancel = true,
                MinWidth = 76
            };

            buttons.Children.Add(btnOk);
            buttons.Children.Add(btnCancel);

            root.Children.Add(label);
            root.Children.Add(txt);
            root.Children.Add(buttons);
            dlg.Content = root;

            dlg.Loaded += delegate
            {
                txt.Focus();
                txt.SelectAll();
            };

            return dlg.ShowDialog() == true ? txt.Text : null;
        }

        private void ResolveExistingSentFolder(AccountConfig acc, out string sentRaw, out string sentDisplay)
        {
            // Ищем уже существующую папку отправленных у аккаунта (на Яндексе это обычно "Sent",
            // чтобы не плодить вторую отдельную папку «Отправленные»)
            MailIndexEntry existing = _store.Entries.FirstOrDefault(e =>
                e.AccountId == acc.Id &&
                (string.Equals(e.FolderRaw, "Sent", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(e.FolderDisplay, "Sent", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(e.FolderDisplay, "Отправленные", StringComparison.OrdinalIgnoreCase) ||
                 (e.FolderDisplay != null && e.FolderDisplay.EndsWith("/Sent", StringComparison.OrdinalIgnoreCase)) ||
                 (e.FolderDisplay != null && e.FolderDisplay.EndsWith("/Отправленные", StringComparison.OrdinalIgnoreCase))));
            if (existing != null)
            {
                sentRaw = existing.FolderRaw;
                sentDisplay = existing.FolderDisplay;
                return;
            }

            sentRaw = "Sent";
            sentDisplay = "Sent";
        }

        private void SetBatchUiBusy(bool busy)
        {
            BtnSend.IsEnabled = !busy;
            BtnSaveDraft.IsEnabled = !busy;
            TglBatch.IsEnabled = !busy;
            CmbFrom.IsEnabled = !busy;
            TxtBatchTo.IsEnabled = !busy;
            CmbSavedLists.IsEnabled = !busy;
            BtnSaveList.IsEnabled = !busy;
            BtnDeleteList.IsEnabled = !busy && CmbSavedLists.SelectedItem != null;
            CmbBatchDelay.IsEnabled = !busy;
            TxtSubject.IsEnabled = !busy;
            TxtBodyPlain.IsEnabled = !busy;
            if (_richBody != null) _richBody.IsEnabled = !busy;
            BtnDetachForwardHtml.IsEnabled = !busy;
            ChkSaveOnServer.IsEnabled = !busy;
            BtnCancel.Content = busy ? "Остановить" : "Отмена";
            BtnCancel.IsEnabled = true;
        }

        private void GetSelectedDelayRange(out int minMs, out int maxMs, out string label)
        {
            minMs = 3000;
            maxMs = 6000;
            label = "3–6 сек";
            ComboBoxItem item = CmbBatchDelay.SelectedItem as ComboBoxItem;
            if (item == null) return;
            if (item.Content != null) label = item.Content.ToString();
            string tag = item.Tag as string;
            if (string.IsNullOrEmpty(tag)) return;
            string[] parts = tag.Split('-');
            int a, b;
            if (parts.Length == 2 && int.TryParse(parts[0], out a) && int.TryParse(parts[1], out b) && a >= 0 && b >= a)
            {
                minMs = a;
                maxMs = b;
            }
        }

        private async void BtnSend_Click(object sender, RoutedEventArgs e)
        {
            AccountConfig acc = CmbFrom.SelectedItem as AccountConfig;
            if (acc == null)
            {
                MessageBox.Show("Выберите аккаунт отправителя.", "Отправка", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (TglBatch.IsChecked == true)
            {
                await SendBatchAsync(acc);
                return;
            }

            List<string> recipients = new List<string>();
            recipients.AddRange(SmtpClientEx.ParseRecipients(TxtTo.Text));
            recipients.AddRange(SmtpClientEx.ParseRecipients(TxtCc.Text));
            if (recipients.Count == 0)
            {
                MessageBox.Show("Укажите хотя бы одного получателя в поле «Кому».", "Отправка", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _isSending = true;
            BtnSend.IsEnabled = false;
            BtnSaveDraft.IsEnabled = false;
            SetStatus("Подготовка письма к отправке...", true, true);
            bool saveServer = ChkSaveOnServer.IsChecked == true;
            string to = TxtTo.Text.Trim().TrimEnd(',', ';').Trim();
            string cc = TxtCc.Text.Trim().TrimEnd(',', ';').Trim();
            string subj = TxtSubject.Text.Trim();
            string body;
            string htmlBody;
            ExportBody(out body, out htmlBody);
            List<string> files = new List<string>(_attachments);
            string imapWarning = null;

            try
            {
                await Task.Run(() =>
                {
                    ShowSendStage("Формирование письма и вложений...");
                    MailLog.Info("SEND", "Формирование MIME. Вложений: " + files.Count + ".");
                    byte[] rawMime = SmtpClientEx.BuildMimeMessage(acc.DisplayName, acc.Email, to, cc, subj, body, _inReplyTo, _references, files, htmlBody);
                    SmtpClientEx.Send(acc, recipients, rawMime, ShowSendStage);

                    // Сохраняем адреса получателей в contacts.json для будущих автоподсказок
                    _store.RecordSentContacts(to, cc);

                    string sentRaw;
                    string sentDisplay;
                    ResolveExistingSentFolder(acc, out sentRaw, out sentDisplay);
                    bool appended = false;

                    if (saveServer)
                    {
                        try
                        {
                            using (ImapClient imap = new ImapClient())
                            {
                                ShowSendStage("SMTP: письмо принято. Подключение к IMAP для сохранения копии...");
                                MailLog.Info("IMAP", "Подключение для сохранения копии отправленного письма.");
                                imap.Connect(acc);
                                MailLog.Info("IMAP", "Подключение и авторизация выполнены. Поиск папки «Отправленные».");
                                ShowSendStage("SMTP: письмо принято. Проверка папки «Отправленные»...");
                                List<MailFolderInfo> folders = imap.ListFolders();
                                MailFolderInfo sent = folders.FirstOrDefault(f => f.IsSent && f.IsSelectable);
                                if (sent != null)
                                {
                                    sentRaw = sent.RawName;
                                    sentDisplay = sent.DisplayName;
                                    if (acc.Provider != MailProvider.Gmail)
                                    {
                                        imap.AppendMessage(sent.RawName, rawMime);
                                    }
                                    appended = true;
                                }
                                else
                                {
                                    imapWarning = "Письмо отправлено по SMTP, но папка «Отправленные» не найдена на сервере — копия сохранена только локально.";
                                }
                            }
                        }
                        catch (Exception imapEx)
                        {
                            MailLog.Error("IMAP", "Не удалось обработать серверную копию отправленного письма.", imapEx);
                            imapWarning = "Письмо отправлено по SMTP, но не удалось положить копию на сервер (IMAP): " + imapEx.Message;
                        }
                    }

                    ShowSendStage("Сохранение локальной копии отправленного письма...");
                    MailLog.Info("LOCAL", "Сохранение локальной копии отправленного письма.");
                    _store.SaveMessage(acc.Id, sentRaw, sentDisplay, 0, 0, rawMime, true, appended, !appended);
                    _store.SaveIndex();
                    MailLog.Info("SEND", "Отправка и локальное сохранение успешно завершены.");
                });

                if (!string.IsNullOrEmpty(_draftId))
                {
                    _store.DeleteDraft(_draftId);
                    _draftId = null;
                    DraftChanged = true;
                }
                _isDirty = false;
                LastWarning = imapWarning;
                SentSuccessfully = true;
                SentCount = 1;
                // OnClosing блокирует закрытие при _isSending, поэтому сбрасываем флаг до Close.
                _isSending = false;
                Close();
            }
            catch (Exception ex)
            {
                MailLog.Error("SEND", "Ошибка отправки письма.", ex);
                SetStatus("Ошибка: " + ex.Message);
                MessageBox.Show("Ошибка отправки: " + ex.Message + "\n\nЖурнал: " + MailLog.CurrentLogPath,
                    "SMTP", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                _isSending = false;
                BtnSend.IsEnabled = true;
                BtnSaveDraft.IsEnabled = true;
            }
        }

        private async Task SendBatchAsync(AccountConfig acc)
        {
            int invalidLines;
            List<string> recipients = ParseBatchRecipients(TxtBatchTo.Text, out invalidLines);
            if (recipients.Count == 0)
            {
                MessageBox.Show("Добавьте хотя бы один корректный email в список получателей.", "Рассылка", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string subj = TxtSubject.Text.Trim();
            if (string.IsNullOrEmpty(subj))
            {
                MessageBoxResult noSubj = MessageBox.Show(
                    "Тема письма не указана. Письма без темы чаще попадают в спам.\n\nПродолжить рассылку без темы?",
                    "Рассылка",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (noSubj != MessageBoxResult.Yes) return;
            }

            int minMs;
            int maxMs;
            string delayLabel;
            GetSelectedDelayRange(out minMs, out maxMs, out delayLabel);

            string confirmText = string.Format(
                "Отправить {0} отдельных писем с аккаунта {1}?\n\n" +
                "• Каждый адресат получит личное письмо (без копии и скрытых адресов).\n" +
                "• Случайная пауза между письмами: {2}.",
                recipients.Count, acc.Email, delayLabel);
            if (invalidLines > 0)
            {
                confirmText += string.Format("\n• Строк без email (будут пропущены): {0}.", invalidLines);
            }
            if (MessageBox.Show(confirmText, "Подтверждение рассылки", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }

            bool saveServer = ChkSaveOnServer.IsChecked == true;
            string body;
            string htmlBody;
            ExportBody(out body, out htmlBody);
            List<string> files = new List<string>(_attachments);

            _isBatchSending = true;
            _cancelBatchRequested = false;
            SetBatchUiBusy(true);
            SetStatus("Подключение к SMTP...", true, true);

            int sentNow = 0;
            List<string> failedDetails = new List<string>();
            List<string> skippedByCancel = new List<string>();
            string fatalError = null;

            try
            {
                await Task.Run(() =>
                {
                    Random rng = new Random();
                    string sentRaw;
                    string sentDisplay;
                    ResolveExistingSentFolder(acc, out sentRaw, out sentDisplay);
                    bool hasServerSentFolder = false;
                    ImapClient imap = null;

                    try
                    {
                        if (saveServer)
                        {
                            try
                            {
                                imap = new ImapClient();
                                imap.Connect(acc);
                                List<MailFolderInfo> folders = imap.ListFolders();
                                MailFolderInfo sentFolder = folders.FirstOrDefault(f => f.IsSent && f.IsSelectable);
                                if (sentFolder != null)
                                {
                                    sentRaw = sentFolder.RawName;
                                    sentDisplay = sentFolder.DisplayName;
                                    hasServerSentFolder = true;
                                }
                                if (acc.Provider == MailProvider.Gmail)
                                {
                                    // Gmail сам помещает отправленные через SMTP письма в Sent
                                    imap.Dispose();
                                    imap = null;
                                }
                            }
                            catch
                            {
                                if (imap != null) { try { imap.Dispose(); } catch { } imap = null; }
                            }
                        }

                        using (SmtpClientEx.SmtpSession smtp = new SmtpClientEx.SmtpSession())
                        {
                            smtp.ConnectAndAuth(acc);

                            for (int i = 0; i < recipients.Count; i++)
                            {
                                if (_cancelBatchRequested)
                                {
                                    for (int rem = i; rem < recipients.Count; rem++)
                                    {
                                        skippedByCancel.Add(recipients[rem]);
                                    }
                                    break;
                                }

                                string rcpt = recipients[i];
                                int currentNum = i + 1;
                                Dispatcher.BeginInvoke(new Action(delegate
                                {
                                    SetStatus(string.Format("Отправка {0} из {1}: {2}", currentNum, recipients.Count, rcpt), true, false, currentNum - 1, recipients.Count);
                                }));

                                byte[] rawMime = SmtpClientEx.BuildMimeMessage(
                                    acc.DisplayName, acc.Email, rcpt, string.Empty,
                                    subj, body, null, null, files, htmlBody);

                                List<string> singleRcpt = new List<string> { rcpt };
                                bool delivered = false;
                                Exception lastEx = null;

                                for (int attempt = 0; attempt < 2 && !delivered; attempt++)
                                {
                                    try
                                    {
                                        if (!smtp.IsConnected)
                                        {
                                            smtp.ConnectAndAuth(acc);
                                        }
                                        smtp.SendMessage(acc.Email, singleRcpt, rawMime);
                                        delivered = true;
                                    }
                                    catch (Exception ex)
                                    {
                                        lastEx = ex;
                                        string msg = ex.Message ?? string.Empty;
                                        // При обрыве соединения переподключаемся 1 раз; при отказе получателя (5xx) не повторяем
                                        bool isPermanentSmtpReject = msg.IndexOf(": 5", StringComparison.Ordinal) >= 0;
                                        if (attempt == 0 && !isPermanentSmtpReject)
                                        {
                                            try { smtp.ConnectAndAuth(acc); }
                                            catch { }
                                        }
                                        else
                                        {
                                            smtp.TryReset();
                                            break;
                                        }
                                    }
                                }

                                if (delivered)
                                {
                                    sentNow++;
                                    _store.RecordSentContacts(rcpt, string.Empty);

                                    bool onServer = false;
                                    if (saveServer)
                                    {
                                        if (acc.Provider == MailProvider.Gmail)
                                        {
                                            onServer = hasServerSentFolder;
                                        }
                                        else if (hasServerSentFolder)
                                        {
                                            try
                                            {
                                                if (imap == null)
                                                {
                                                    imap = new ImapClient();
                                                    imap.Connect(acc);
                                                }
                                                imap.AppendMessage(sentRaw, rawMime);
                                                onServer = true;
                                            }
                                            catch
                                            {
                                                if (imap != null) { try { imap.Dispose(); } catch { } imap = null; }
                                            }
                                        }
                                    }

                                    _store.SaveMessage(acc.Id, sentRaw, sentDisplay, 0, 0, rawMime, true, onServer, !onServer);
                                }
                                else
                                {
                                    failedDetails.Add(rcpt + " — " + (lastEx != null ? lastEx.Message : "ошибка SMTP"));
                                }

                                // Антиспам-пауза перед следующим письмом (с проверкой отмены каждые 200 мс)
                                if (i < recipients.Count - 1 && !_cancelBatchRequested)
                                {
                                    int delayMs = maxMs > minMs ? rng.Next(minMs, maxMs + 1) : minMs;
                                    int waited = 0;
                                    int nextNum = i + 2;
                                    while (waited < delayMs && !_cancelBatchRequested)
                                    {
                                        int remSec = (int)Math.Ceiling((delayMs - waited) / 1000.0);
                                        int doneNow = sentNow;
                                        Dispatcher.BeginInvoke(new Action(delegate
                                        {
                                            SetStatus(string.Format("Отправлено {0} из {1} · антиспам-пауза {2} с перед №{3}...", doneNow, recipients.Count, remSec, nextNum), true, false, doneNow, recipients.Count);
                                        }));
                                        int step = Math.Min(200, delayMs - waited);
                                        Thread.Sleep(step);
                                        waited += step;
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        fatalError = ex.Message;
                    }
                    finally
                    {
                        if (imap != null) { try { imap.Dispose(); } catch { } }
                        if (sentNow > 0)
                        {
                            _store.SaveIndex();
                        }
                    }
                });
            }
            finally
            {
                _isBatchSending = false;
                SetBatchUiBusy(false);
            }

            if (sentNow > 0)
            {
                SentSuccessfully = true;
                SentCount += sentNow;
            }

            if (!string.IsNullOrEmpty(fatalError))
            {
                SetStatus(string.Format("Остановлено с ошибкой (отправлено: {0})", sentNow));
                MessageBox.Show("Ошибка SMTP при рассылке: " + fatalError + (sentNow > 0 ? "\n\nУспешно отправлено до ошибки: " + sentNow : string.Empty),
                    "Рассылка", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            if (failedDetails.Count == 0 && skippedByCancel.Count == 0)
            {
                if (!string.IsNullOrEmpty(_draftId))
                {
                    _store.DeleteDraft(_draftId);
                    _draftId = null;
                    DraftChanged = true;
                }
                _isDirty = false;
                SetStatus(string.Format("Готово: отправлено {0}", sentNow));
                MessageBox.Show(string.Format("Рассылка завершена! Успешно отправлено писем: {0}.", sentNow),
                    "Рассылка", MessageBoxButton.OK, MessageBoxImage.Information);
                Close();
                return;
            }

            StringBuilder report = new StringBuilder();
            report.AppendFormat("Отправлено успешно: {0} из {1}\n", sentNow, recipients.Count);
            if (skippedByCancel.Count > 0)
            {
                report.AppendFormat("Отменено пользователем: {0}\n", skippedByCancel.Count);
            }
            if (failedDetails.Count > 0)
            {
                report.AppendFormat("\nОшибки ({0}):\n", failedDetails.Count);
                int showMax = Math.Min(failedDetails.Count, 12);
                for (int i = 0; i < showMax; i++)
                {
                    report.AppendLine("• " + failedDetails[i]);
                }
                if (failedDetails.Count > showMax)
                {
                    report.AppendFormat("... и ещё {0}\n", failedDetails.Count - showMax);
                }
            }

            SetStatus(string.Format("Отправлено: {0}, ошибок: {1}", sentNow, failedDetails.Count));
            MessageBox.Show(report.ToString(), "Итог рассылки", MessageBoxButton.OK,
                failedDetails.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }

        protected override void OnStateChanged(EventArgs e)
        {
            base.OnStateChanged(e);
            if (WindowState == WindowState.Minimized && !_suppressMinimizeHandling && !IsMinimizedToPanel)
            {
                // Если главное окно свернули целиком, не превращаем письма во вкладки:
                // они восстановятся вместе с главным окном.
                Window owner = Owner;
                if (owner != null && owner.WindowState == WindowState.Minimized) return;
                MinimizeToPanel();
            }
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            _hwndSource = PresentationSource.FromVisual(this) as HwndSource;
            if (_hwndSource != null)
            {
                _hwndSource.AddHook(ComposeWindowProc);
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            if (_hwndSource != null)
            {
                _hwndSource.RemoveHook(ComposeWindowProc);
                _hwndSource = null;
            }
            base.OnClosed(e);
        }

        /// <summary>
        /// Перехватываем SC_MINIMIZE до того, как Windows его обработает:
        /// иначе вместе с окном письма сворачивается всё приложение.
        /// </summary>
        private IntPtr ComposeWindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_SYSCOMMAND && ((int)wParam & 0xFFF0) == SC_MINIMIZE)
            {
                handled = true;
                if (!IsMinimizedToPanel)
                {
                    Dispatcher.BeginInvoke(new Action(MinimizeToPanel));
                }
            }
            return IntPtr.Zero;
        }

        /// <summary>
        /// Прячет окно письма и сообщает главному окну, что пора показать вкладку.
        /// Так кнопка «Свернуть» не сворачивает всё приложение.
        /// </summary>
        public void MinimizeToPanel()
        {
            if (IsMinimizedToPanel) return;
            _suppressMinimizeHandling = true;
            try
            {
                Hide();
                WindowState = WindowState.Normal;
                IsMinimizedToPanel = true;
            }
            finally
            {
                _suppressMinimizeHandling = false;
            }
            EventHandler handler = MinimizedToPanel;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        /// <summary>Возвращает письмо из панели вкладок в отдельное окно.</summary>
        public void RestoreFromPanel()
        {
            _suppressMinimizeHandling = true;
            try
            {
                IsMinimizedToPanel = false;
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Show();
                if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
                Activate();
            }
            finally
            {
                _suppressMinimizeHandling = false;
            }
            EventHandler handler = RestoredFromPanel;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_isBatchSending)
            {
                e.Cancel = true;
                _cancelBatchRequested = true;
                SetStatus("Остановка после текущего письма...", true, true);
                BtnCancel.IsEnabled = false;
                return;
            }
            if (_isSending)
            {
                e.Cancel = true;
                return;
            }
            if (!SentSuccessfully && _isDirty && HasDraftContent())
            {
                MessageBoxResult res = MessageBox.Show(
                    this,
                    "Сохранить письмо в «Черновики» перед закрытием?",
                    "Черновик",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question);
                if (res == MessageBoxResult.Cancel)
                {
                    e.Cancel = true;
                    return;
                }
                if (res == MessageBoxResult.Yes)
                {
                    SaveCurrentDraft(false);
                }
            }
            _suggestTimer.Stop();
            _batchCountTimer.Stop();
            CleanupTempAttachments();
            base.OnClosing(e);
        }

        private void CleanupTempAttachments()
        {
            foreach (string path in _tempAttachmentFiles)
            {
                try
                {
                    if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    {
                        File.Delete(path);
                    }
                }
                catch { }
            }
            _tempAttachmentFiles.Clear();
        }

        private void BtnOpenLog_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                MailLog.Info("UI", "Открытие журнала диагностики.");
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(MailLog.CurrentLogPath) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show("Не удалось открыть журнал: " + ex.Message + "\n" + MailLog.CurrentLogPath,
                    "Журнал", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            if (_isBatchSending)
            {
                _cancelBatchRequested = true;
                SetStatus("Остановка после текущего письма...", true, true);
                BtnCancel.IsEnabled = false;
                return;
            }
            Close();
        }
    }
}
