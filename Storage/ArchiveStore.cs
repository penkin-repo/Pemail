using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Pemail.Mime;
using Pemail.Models;
using Pemail.Net;

namespace Pemail.Storage
{
    public class ArchiveStore
    {
        private readonly string _rootDir;
        private readonly string _archiveDir;
        private readonly string _accountsFile;
        private readonly string _indexFile;
        private readonly string _indexBinFile;
        private const int IndexBinaryVersion = 1;
        private static readonly byte[] IndexBinaryMagic = new byte[] { 0x50, 0x4D, 0x49, 0x58 }; // "PMIX"
        private readonly string _contactsFile;
        private readonly string _listsFile;
        private readonly string _draftsFile;
        private readonly string _draftFilesDir;
        private readonly object _sync = new object();
        private readonly JavaScriptSerializer _json;
        private List<ContactEntry> _cachedAllContacts;

        public List<AccountConfig> Accounts { get; private set; }
        public List<MailIndexEntry> Entries { get; private set; }
        public List<ContactEntry> Contacts { get; private set; }
        public List<MailingListEntry> MailingLists { get; private set; }
        public List<DraftEntry> Drafts { get; private set; }
        public bool CompressArchive { get; set; }

        public string RootDirectory { get { return _rootDir; } }

        public ArchiveStore(string rootDir)
        {
            _rootDir = rootDir;
            _archiveDir = Path.Combine(_rootDir, "Archive");
            _accountsFile = Path.Combine(_rootDir, "accounts.json");
            _indexFile = Path.Combine(_rootDir, "index.json");
            _indexBinFile = Path.Combine(_rootDir, "index.bin");
            _contactsFile = Path.Combine(_rootDir, "contacts.json");
            _listsFile = Path.Combine(_rootDir, "lists.json");
            _draftsFile = Path.Combine(_rootDir, "drafts.json");
            _draftFilesDir = Path.Combine(_rootDir, "DraftFiles");
            _json = new JavaScriptSerializer();
            _json.MaxJsonLength = int.MaxValue;
            CompressArchive = true;
            Accounts = new List<AccountConfig>();
            Entries = new List<MailIndexEntry>();
            Contacts = new List<ContactEntry>();
            MailingLists = new List<MailingListEntry>();
            Drafts = new List<DraftEntry>();

            Directory.CreateDirectory(_rootDir);
            Directory.CreateDirectory(_archiveDir);
            LoadAll();
        }

        public void LoadAll()
        {
            bool indexMigrated = false;
            List<MailIndexEntry> removedLabelEntries = new List<MailIndexEntry>();
            lock (_sync)
            {
                if (File.Exists(_accountsFile))
                {
                    try
                    {
                        string text = File.ReadAllText(_accountsFile, Encoding.UTF8);
                        List<AccountConfig> loaded = _json.Deserialize<List<AccountConfig>>(text);
                        if (loaded != null) Accounts = loaded;
                    }
                    catch { Accounts = new List<AccountConfig>(); }
                }

                bool indexLoaded = false;
                if (File.Exists(_indexBinFile))
                {
                    try
                    {
                        Entries = LoadIndexBinary(_indexBinFile);
                        indexLoaded = true;
                    }
                    catch (Exception ex)
                    {
                        MailLog.Error("INDEX", "Не удалось прочитать index.bin, пробуем index.json.", ex);
                        Entries = new List<MailIndexEntry>();
                    }
                }

                if (!indexLoaded && File.Exists(_indexFile))
                {
                    try
                    {
                        string text = File.ReadAllText(_indexFile, Encoding.UTF8);
                        List<MailIndexEntry> loaded = _json.Deserialize<List<MailIndexEntry>>(text);
                        if (loaded != null)
                        {
                            Entries = loaded;
                            // Поиск сравнивает нормализованные строки, поэтому тело письма
                            // приводим к нижнему регистру один раз при миграции, а не на каждый запрос.
                            foreach (MailIndexEntry e in Entries)
                            {
                                e.SearchText = SmartSearch.Normalize(e.SearchText);
                            }
                            indexMigrated = true;
                        }
                    }
                    catch { Entries = new List<MailIndexEntry>(); }
                }

                // Миграция записей из предыдущей версии:
                // 1) если письма уже нет на сервере, считаем его архивным
                // 2) если из-за старого бага у аккаунта с папкой "Sent" появились записи с FolderRaw="Sent" и FolderDisplay="Отправленные", объединяем их в "Sent"
                HashSet<string> accountsWithSent = new HashSet<string>();
                foreach (MailIndexEntry e in Entries)
                {
                    if (!e.OnServer) e.IsArchived = true;
                    if (string.Equals(e.FolderRaw, "Sent", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(e.FolderDisplay, "Sent", StringComparison.OrdinalIgnoreCase))
                    {
                        accountsWithSent.Add(e.AccountId);
                    }
                }
                foreach (MailIndexEntry e in Entries)
                {
                    if (accountsWithSent.Contains(e.AccountId) &&
                        string.Equals(e.FolderRaw, "Sent", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(e.FolderDisplay, "Отправленные", StringComparison.OrdinalIgnoreCase))
                    {
                        e.FolderDisplay = "Sent";
                        indexMigrated = true;
                    }
                }

                // 3) у Gmail метки «Важное» и «Помеченные» отдаются как папки и дублируют обычные письма:
                //    такие записи убираем из индекса вместе с локальными копиями
                HashSet<string> gmailAccountIds = new HashSet<string>(
                    Accounts.Where(a => a.Provider == MailProvider.Gmail).Select(a => a.Id));
                if (gmailAccountIds.Count > 0)
                {
                    int removedNow = Entries.RemoveAll(e =>
                    {
                        if (!gmailAccountIds.Contains(e.AccountId)) return false;
                        if (!MailFolderInfo.IsIgnoredGmailLabelName(e.FolderDisplay)) return false;
                        removedLabelEntries.Add(e);
                        return true;
                    });
                    if (removedNow > 0) indexMigrated = true;
                }

                if (File.Exists(_contactsFile))
                {
                    try
                    {
                        string text = File.ReadAllText(_contactsFile, Encoding.UTF8);
                        List<ContactEntry> loaded = _json.Deserialize<List<ContactEntry>>(text);
                        if (loaded != null) Contacts = loaded;
                    }
                    catch { Contacts = new List<ContactEntry>(); }
                }

                if (File.Exists(_listsFile))
                {
                    try
                    {
                        string text = File.ReadAllText(_listsFile, Encoding.UTF8);
                        List<MailingListEntry> loaded = _json.Deserialize<List<MailingListEntry>>(text);
                        if (loaded != null) MailingLists = loaded;
                    }
                    catch { MailingLists = new List<MailingListEntry>(); }
                }

                if (File.Exists(_draftsFile))
                {
                    try
                    {
                        string text = File.ReadAllText(_draftsFile, Encoding.UTF8);
                        List<DraftEntry> loaded = _json.Deserialize<List<DraftEntry>>(text);
                        if (loaded != null) Drafts = loaded;
                    }
                    catch { Drafts = new List<DraftEntry>(); }
                }

                _cachedAllContacts = null;
            }
            if (indexMigrated)
            {
                SaveIndex();
                MailLog.Info("INDEX", string.Format("Индекс переведён в бинарный формат: {0} писем.", Entries.Count));
            }
            if (removedLabelEntries.Count > 0)
            {
                foreach (MailIndexEntry rem in removedLabelEntries)
                {
                    TryDeleteLocalFile(rem);
                }

                // Удаляем и сами каталоги папок-меток — вместе с файлами, оставшимися
                // от прежних версий без записи в индексе.
                List<string> labelDirs = new List<string>();
                foreach (MailIndexEntry rem in removedLabelEntries)
                {
                    string dir = Path.Combine(_archiveDir, rem.AccountId, SanitizePathPart(rem.FolderDisplay));
                    if (!labelDirs.Contains(dir)) labelDirs.Add(dir);
                }
                foreach (string dir in labelDirs)
                {
                    try
                    {
                        if (Directory.Exists(dir)) Directory.Delete(dir, true);
                    }
                    catch { }
                }
            }
        }

        public void SaveAccounts()
        {
            lock (_sync)
            {
                string tmp = _accountsFile + ".tmp";
                File.WriteAllText(tmp, _json.Serialize(Accounts), Encoding.UTF8);
                ReplaceFile(tmp, _accountsFile);
            }
        }

        public void SaveIndex()
        {
            lock (_sync)
            {
                string tmp = _indexBinFile + ".tmp";
                SaveIndexBinary(tmp);
                ReplaceFile(tmp, _indexBinFile);
                // Старый JSON-индекс больше не нужен: он занимает сотни мегабайт
                // и читается в разы медленнее.
                try
                {
                    if (File.Exists(_indexFile)) File.Delete(_indexFile);
                }
                catch { }
            }
        }

        private void SaveIndexBinary(string path)
        {
            using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            using (BinaryWriter w = new BinaryWriter(fs))
            {
                w.Write(IndexBinaryMagic);
                w.Write(IndexBinaryVersion);
                w.Write(Entries.Count);
                foreach (MailIndexEntry e in Entries)
                {
                    WriteIndexString(w, e.Id);
                    WriteIndexString(w, e.AccountId);
                    WriteIndexString(w, e.FolderRaw);
                    WriteIndexString(w, e.FolderDisplay);
                    w.Write(e.Uid);
                    w.Write(e.UidValidity);
                    WriteIndexString(w, e.MessageId);
                    WriteIndexString(w, e.From);
                    WriteIndexString(w, e.To);
                    WriteIndexString(w, e.Subject);
                    w.Write(e.DateUtc.Ticks);
                    w.Write(e.SizeBytes);
                    w.Write(e.IsRead);
                    w.Write(e.OnServer);
                    w.Write(e.IsArchived);
                    WriteIndexString(w, e.RelativePath);
                    WriteIndexString(w, e.Snippet);
                    WriteIndexString(w, e.SearchText);

                    int attCount = e.Attachments == null ? 0 : e.Attachments.Count;
                    w.Write(attCount);
                    for (int i = 0; i < attCount; i++)
                    {
                        AttachmentBadge att = e.Attachments[i];
                        WriteIndexString(w, att == null ? null : att.FileName);
                        WriteIndexString(w, att == null ? null : att.ShortName);
                        WriteIndexString(w, att == null ? null : att.Extension);
                        w.Write(att == null ? 0L : att.SizeBytes);
                    }
                }
            }
        }

        private static List<MailIndexEntry> LoadIndexBinary(string path)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
            using (BinaryReader r = new BinaryReader(fs))
            {
                byte[] magic = r.ReadBytes(IndexBinaryMagic.Length);
                if (magic.Length != IndexBinaryMagic.Length)
                {
                    throw new InvalidDataException("Пустой файл индекса.");
                }
                for (int i = 0; i < IndexBinaryMagic.Length; i++)
                {
                    if (magic[i] != IndexBinaryMagic[i]) throw new InvalidDataException("Неверная сигнатура индекса.");
                }

                int version = r.ReadInt32();
                if (version != IndexBinaryVersion)
                {
                    throw new InvalidDataException("Неподдерживаемая версия индекса: " + version);
                }

                int count = r.ReadInt32();
                if (count < 0 || count > 5000000) throw new InvalidDataException("Некорректное число записей индекса.");

                List<MailIndexEntry> list = new List<MailIndexEntry>(count);
                for (int i = 0; i < count; i++)
                {
                    MailIndexEntry e = new MailIndexEntry();
                    e.Id = ReadIndexString(r);
                    e.AccountId = ReadIndexString(r);
                    e.FolderRaw = ReadIndexString(r);
                    e.FolderDisplay = ReadIndexString(r);
                    e.Uid = r.ReadInt64();
                    e.UidValidity = r.ReadInt64();
                    e.MessageId = ReadIndexString(r);
                    e.From = ReadIndexString(r);
                    e.To = ReadIndexString(r);
                    e.Subject = ReadIndexString(r);
                    e.DateUtc = new DateTime(r.ReadInt64(), DateTimeKind.Utc);
                    e.SizeBytes = r.ReadInt64();
                    e.IsRead = r.ReadBoolean();
                    e.OnServer = r.ReadBoolean();
                    e.IsArchived = r.ReadBoolean();
                    e.RelativePath = ReadIndexString(r);
                    e.Snippet = ReadIndexString(r);
                    e.SearchText = ReadIndexString(r);

                    int attCount = r.ReadInt32();
                    if (attCount < 0 || attCount > 100000) throw new InvalidDataException("Некорректное число вложений в индексе.");
                    e.Attachments = new List<AttachmentBadge>(attCount);
                    for (int a = 0; a < attCount; a++)
                    {
                        AttachmentBadge att = new AttachmentBadge();
                        att.FileName = ReadIndexString(r);
                        att.ShortName = ReadIndexString(r);
                        att.Extension = ReadIndexString(r);
                        att.SizeBytes = r.ReadInt64();
                        e.Attachments.Add(att);
                    }
                    list.Add(e);
                }
                return list;
            }
        }

        private static void WriteIndexString(BinaryWriter writer, string value)
        {
            if (value == null)
            {
                writer.Write(-1);
                return;
            }
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }

        private static string ReadIndexString(BinaryReader reader)
        {
            int length = reader.ReadInt32();
            if (length < 0) return null;
            if (length == 0) return string.Empty;
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length) throw new EndOfStreamException("Индекс обрывается на строке.");
            return Encoding.UTF8.GetString(bytes);
        }

        public void SaveContacts()
        {
            lock (_sync)
            {
                string tmp = _contactsFile + ".tmp";
                File.WriteAllText(tmp, _json.Serialize(Contacts), Encoding.UTF8);
                ReplaceFile(tmp, _contactsFile);
            }
        }

        public void SaveMailingLists()
        {
            lock (_sync)
            {
                string tmp = _listsFile + ".tmp";
                File.WriteAllText(tmp, _json.Serialize(MailingLists), Encoding.UTF8);
                ReplaceFile(tmp, _listsFile);
            }
        }

        public MailingListEntry UpsertMailingList(string name, List<string> recipients)
        {
            string cleanName = (name ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(cleanName)) return null;
            List<string> cleanList = recipients != null ? new List<string>(recipients) : new List<string>();

            MailingListEntry target;
            lock (_sync)
            {
                target = MailingLists.FirstOrDefault(x => string.Equals(x.Name, cleanName, StringComparison.OrdinalIgnoreCase));
                if (target == null)
                {
                    target = new MailingListEntry
                    {
                        Id = Guid.NewGuid().ToString("N").Substring(0, 10),
                        Name = cleanName,
                        Recipients = cleanList,
                        UpdatedUtc = DateTime.UtcNow
                    };
                    MailingLists.Add(target);
                }
                else
                {
                    target.Name = cleanName;
                    target.Recipients = cleanList;
                    target.UpdatedUtc = DateTime.UtcNow;
                }
                MailingLists = MailingLists.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            }
            SaveMailingLists();
            return target;
        }

        public void DeleteMailingList(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            lock (_sync)
            {
                MailingLists.RemoveAll(x => x.Id == id);
            }
            SaveMailingLists();
        }

        public void SaveDrafts()
        {
            lock (_sync)
            {
                string tmp = _draftsFile + ".tmp";
                File.WriteAllText(tmp, _json.Serialize(Drafts), Encoding.UTF8);
                ReplaceFile(tmp, _draftsFile);
            }
        }

        public DraftEntry GetDraftById(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            lock (_sync)
            {
                return Drafts.FirstOrDefault(d => d.Id == id);
            }
        }

        public DraftEntry UpsertDraft(DraftEntry draft)
        {
            if (draft == null) return null;
            if (string.IsNullOrEmpty(draft.Id))
            {
                draft.Id = Guid.NewGuid().ToString("N").Substring(0, 12);
            }
            draft.UpdatedUtc = DateTime.UtcNow;

            // Сохраняем временные вложения (например, из пересылаемых писем) в постоянную папку DraftFiles/{id}
            string tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            string draftDir = Path.Combine(_draftFilesDir, draft.Id);
            List<string> persistedAttachments = new List<string>();
            if (draft.Attachments != null && draft.Attachments.Count > 0)
            {
                foreach (string srcPath in draft.Attachments)
                {
                    if (string.IsNullOrWhiteSpace(srcPath) || !File.Exists(srcPath)) continue;
                    string fullSrc = Path.GetFullPath(srcPath);
                    bool isInTemp = fullSrc.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase);
                    if (isInTemp)
                    {
                        try
                        {
                            Directory.CreateDirectory(draftDir);
                            string fileName = Path.GetFileName(fullSrc);
                            string targetPath = Path.Combine(draftDir, fileName);
                            int suffix = 1;
                            while (File.Exists(targetPath) && !string.Equals(Path.GetFullPath(targetPath), fullSrc, StringComparison.OrdinalIgnoreCase))
                            {
                                targetPath = Path.Combine(draftDir, Path.GetFileNameWithoutExtension(fileName) + "_" + suffix + Path.GetExtension(fileName));
                                suffix++;
                            }
                            if (!string.Equals(Path.GetFullPath(targetPath), fullSrc, StringComparison.OrdinalIgnoreCase))
                            {
                                File.Copy(fullSrc, targetPath, true);
                            }
                            persistedAttachments.Add(targetPath);
                        }
                        catch
                        {
                            persistedAttachments.Add(fullSrc);
                        }
                    }
                    else
                    {
                        persistedAttachments.Add(fullSrc);
                    }
                }
            }
            draft.Attachments = persistedAttachments;

            // Удаляем осиротевшие копии в DraftFiles/{id}, если пользователь убрал вложение из черновика
            if (Directory.Exists(draftDir))
            {
                try
                {
                    HashSet<string> keepSet = new HashSet<string>(persistedAttachments, StringComparer.OrdinalIgnoreCase);
                    foreach (string f in Directory.GetFiles(draftDir))
                    {
                        if (!keepSet.Contains(Path.GetFullPath(f)))
                        {
                            try { File.Delete(f); } catch { }
                        }
                    }
                    if (Directory.GetFiles(draftDir).Length == 0)
                    {
                        try { Directory.Delete(draftDir, false); } catch { }
                    }
                }
                catch { }
            }

            lock (_sync)
            {
                int idx = Drafts.FindIndex(d => d.Id == draft.Id);
                if (idx >= 0) Drafts[idx] = draft;
                else Drafts.Add(draft);
                Drafts = Drafts.OrderByDescending(d => d.UpdatedUtc).ToList();
            }
            SaveDrafts();
            return draft;
        }

        public void DeleteDraft(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            lock (_sync)
            {
                Drafts.RemoveAll(d => d.Id == id);
            }
            SaveDrafts();

            string draftDir = Path.Combine(_draftFilesDir, id);
            if (Directory.Exists(draftDir))
            {
                try { Directory.Delete(draftDir, true); } catch { }
            }
        }

        public List<MailIndexEntry> QueryDrafts(string search, bool onlyWithAttachments, bool onlyLarge)
        {
            return QueryDrafts(search, onlyWithAttachments, onlyLarge, CancellationToken.None);
        }

        public List<MailIndexEntry> QueryDrafts(string search, bool onlyWithAttachments, bool onlyLarge, CancellationToken token)
        {
            // Копируем ссылки под блокировкой, а фильтрацию делаем без неё:
            // иначе фоновый поиск надолго блокировал бы сохранение писем.
            List<DraftEntry> drafts;
            lock (_sync)
            {
                drafts = new List<DraftEntry>(Drafts);
            }

            List<MailIndexEntry> list = new List<MailIndexEntry>();
            for (int i = 0; i < drafts.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                MailIndexEntry item = DraftToIndexEntry(drafts[i]);
                if (onlyWithAttachments && !item.HasAttachments) continue;
                if (onlyLarge && item.SizeBytes < 1024 * 1024) continue;
                list.Add(item);
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                List<SearchToken> tokens = SmartSearch.ParseQuery(search);
                if (tokens.Count > 0)
                {
                    List<MailIndexEntry> exactMatches = new List<MailIndexEntry>();
                    List<MailIndexEntry> fuzzyMatches = new List<MailIndexEntry>();
                    for (int i = 0; i < list.Count; i++)
                    {
                        if ((i & 0x3F) == 0) token.ThrowIfCancellationRequested();
                        MailIndexEntry entry = list[i];
                        bool allExact;
                        if (SmartSearch.MatchEntry(entry, tokens, out allExact))
                        {
                            if (allExact) exactMatches.Add(entry);
                            else fuzzyMatches.Add(entry);
                        }
                    }
                    exactMatches.Sort(CompareByDateDesc);
                    if (fuzzyMatches.Count > 0)
                    {
                        fuzzyMatches.Sort(CompareByDateDesc);
                        exactMatches.AddRange(fuzzyMatches);
                    }
                    return exactMatches;
                }
            }

            list.Sort(CompareByDateDesc);
            return list;
        }

        public static MailIndexEntry DraftToIndexEntry(DraftEntry d)
        {
            MailIndexEntry e = new MailIndexEntry();
            e.Id = "draft:" + d.Id;
            e.DraftId = d.Id;
            e.IsDraft = true;
            e.AccountId = d.AccountId;
            e.FolderRaw = "Drafts";
            e.FolderDisplay = "Черновики";
            e.OnServer = false;
            e.IsArchived = true;
            e.IsRead = true;
            e.DateUtc = d.UpdatedUtc;

            string recipientPreview;
            if (d.IsBatchMode)
            {
                int lineCount = 0;
                if (!string.IsNullOrWhiteSpace(d.BatchTo))
                {
                    string[] lines = d.BatchTo.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                    foreach (string l in lines)
                    {
                        if (!string.IsNullOrWhiteSpace(l)) lineCount++;
                    }
                }
                recipientPreview = lineCount > 0
                    ? string.Format("Рассылка ({0} строк)", lineCount)
                    : "Рассылка (пустой список)";
            }
            else
            {
                recipientPreview = !string.IsNullOrWhiteSpace(d.To)
                    ? "Кому: " + d.To.Trim()
                    : "(без получателя)";
            }

            e.From = recipientPreview;
            e.To = d.IsBatchMode ? (d.BatchTo ?? string.Empty) : (d.To ?? string.Empty);
            e.Subject = string.IsNullOrWhiteSpace(d.Subject) ? "(без темы)" : d.Subject.Trim();

            long totalSize = 0;
            if (!string.IsNullOrEmpty(d.BodyPlain)) totalSize += Encoding.UTF8.GetByteCount(d.BodyPlain);
            if (!string.IsNullOrEmpty(d.ForwardedHtml)) totalSize += Encoding.UTF8.GetByteCount(d.ForwardedHtml);

            e.Attachments = new List<AttachmentBadge>();
            if (d.Attachments != null)
            {
                foreach (string path in d.Attachments)
                {
                    if (string.IsNullOrWhiteSpace(path)) continue;
                    long fSize = 0;
                    try
                    {
                        if (File.Exists(path)) fSize = new FileInfo(path).Length;
                    }
                    catch { }
                    totalSize += fSize;
                    e.Attachments.Add(AttachmentBadge.From(Path.GetFileName(path), fSize));
                }
            }
            e.SizeBytes = totalSize;

            string bodySearch = (d.BodyPlain ?? string.Empty) + "\n" + (d.ForwardedPlain ?? string.Empty);
            e.SearchText = SmartSearch.Normalize(bodySearch);
            e.Snippet = bodySearch.Length > 140 ? bodySearch.Substring(0, 140) + "…" : bodySearch;
            return e;
        }

        public void RecordSentContacts(string toHeader, string ccHeader)
        {
            List<KeyValuePair<string, string>> parsed = new List<KeyValuePair<string, string>>();
            parsed.AddRange(ParseAddressPairs(toHeader));
            parsed.AddRange(ParseAddressPairs(ccHeader));
            if (parsed.Count == 0) return;

            lock (_sync)
            {
                foreach (KeyValuePair<string, string> pair in parsed)
                {
                    string email = pair.Key;
                    string name = pair.Value;
                    ContactEntry existing = Contacts.FirstOrDefault(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase));
                    if (existing == null)
                    {
                        existing = new ContactEntry
                        {
                            Email = email,
                            DisplayName = name,
                            UseCount = 1,
                            LastUsedUtc = DateTime.UtcNow
                        };
                        Contacts.Add(existing);
                    }
                    else
                    {
                        existing.UseCount++;
                        existing.LastUsedUtc = DateTime.UtcNow;
                        if (!string.IsNullOrWhiteSpace(name)) existing.DisplayName = name;
                    }
                }
                _cachedAllContacts = null;
            }
            SaveContacts();
        }

        private List<ContactEntry> GetAllMergedContactsLocked()
        {
            if (_cachedAllContacts != null) return _cachedAllContacts;

            Dictionary<string, ContactEntry> map = new Dictionary<string, ContactEntry>(StringComparer.OrdinalIgnoreCase);

            foreach (ContactEntry c in Contacts)
            {
                if (string.IsNullOrWhiteSpace(c.Email)) continue;
                map[c.Email] = new ContactEntry
                {
                    Email = c.Email,
                    DisplayName = c.DisplayName,
                    UseCount = c.UseCount + 1000, // Приоритет тем, кому уже отправляли
                    LastUsedUtc = c.LastUsedUtc
                };
            }

            // Дополняем адресами из истории писем (кому отправляли и от кого получали)
            foreach (MailIndexEntry e in Entries)
            {
                AddHistoryAddresses(map, e.To, e.DateUtc, 2);
                AddHistoryAddresses(map, e.From, e.DateUtc, 1);
            }

            _cachedAllContacts = map.Values
                .OrderByDescending(c => c.UseCount)
                .ThenByDescending(c => c.LastUsedUtc)
                .ToList();
            return _cachedAllContacts;
        }

        public List<ContactEntry> SuggestContacts(string prefix, int maxCount)
        {
            string qNorm = SmartSearch.Normalize((prefix ?? string.Empty).Trim());
            string qSwapped = SmartSearch.SwapKeyboardLayout(qNorm);

            List<ContactEntry> allContacts;
            lock (_sync)
            {
                allContacts = GetAllMergedContactsLocked();
            }

            if (string.IsNullOrEmpty(qNorm))
            {
                return allContacts.Take(maxCount).ToList();
            }

            List<KeyValuePair<int, ContactEntry>> matched = new List<KeyValuePair<int, ContactEntry>>();
            for (int i = 0; i < allContacts.Count; i++)
            {
                ContactEntry c = allContacts[i];
                int prio;
                if (SmartSearch.MatchesContact(c, qNorm, qSwapped, out prio))
                {
                    matched.Add(new KeyValuePair<int, ContactEntry>(prio, c));
                }
            }

            return matched
                .OrderByDescending(p => p.Key)
                .ThenByDescending(p => p.Value.UseCount)
                .ThenByDescending(p => p.Value.LastUsedUtc)
                .Select(p => p.Value)
                .Take(maxCount)
                .ToList();
        }

        private static void AddHistoryAddresses(Dictionary<string, ContactEntry> map, string rawHeader, DateTime dtUtc, int weight)
        {
            if (string.IsNullOrWhiteSpace(rawHeader)) return;
            foreach (KeyValuePair<string, string> pair in ParseAddressPairs(rawHeader))
            {
                ContactEntry existing;
                if (!map.TryGetValue(pair.Key, out existing))
                {
                    map[pair.Key] = new ContactEntry
                    {
                        Email = pair.Key,
                        DisplayName = pair.Value,
                        UseCount = weight,
                        LastUsedUtc = dtUtc
                    };
                }
                else
                {
                    existing.UseCount += weight;
                    if (dtUtc > existing.LastUsedUtc) existing.LastUsedUtc = dtUtc;
                    if (string.IsNullOrWhiteSpace(existing.DisplayName) && !string.IsNullOrWhiteSpace(pair.Value))
                    {
                        existing.DisplayName = pair.Value;
                    }
                }
            }
        }

        private static List<KeyValuePair<string, string>> ParseAddressPairs(string input)
        {
            List<KeyValuePair<string, string>> list = new List<KeyValuePair<string, string>>();
            if (string.IsNullOrWhiteSpace(input)) return list;
            string[] parts = input.Split(new char[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string raw in parts)
            {
                string trimmed = raw.Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;
                int lt = trimmed.IndexOf('<');
                int gt = trimmed.IndexOf('>');
                string email;
                string name = string.Empty;
                if (lt >= 0 && gt > lt)
                {
                    email = trimmed.Substring(lt + 1, gt - lt - 1).Trim();
                    name = trimmed.Substring(0, lt).Trim(' ', '"', '\'');
                }
                else
                {
                    email = trimmed;
                }
                if (email.Contains("@"))
                {
                    list.Add(new KeyValuePair<string, string>(email, name));
                }
            }
            return list;
        }

        public HashSet<long> GetFolderLocalUids(string accountId, string folderRaw, long uidValidity)
        {
            lock (_sync)
            {
                HashSet<long> set = new HashSet<long>();
                foreach (MailIndexEntry e in Entries)
                {
                    if (e.AccountId == accountId &&
                        e.UidValidity == uidValidity &&
                        string.Equals(e.FolderRaw, folderRaw, StringComparison.OrdinalIgnoreCase))
                    {
                        set.Add(e.Uid);
                    }
                }
                return set;
            }
        }

        /// <summary>
        /// Наибольший известный UID папки для указанной UIDVALIDITY.
        /// Ноль означает, что локальных писем этой папки ещё нет и нужен полный поиск.
        /// </summary>
        public long GetFolderMaxUid(string accountId, string folderRaw, long uidValidity)
        {
            lock (_sync)
            {
                long maxUid = 0;
                foreach (MailIndexEntry e in Entries)
                {
                    if (e.AccountId != accountId) continue;
                    if (e.UidValidity != uidValidity) continue;
                    if (!string.Equals(e.FolderRaw, folderRaw, StringComparison.OrdinalIgnoreCase)) continue;
                    if (e.Uid > maxUid) maxUid = e.Uid;
                }
                return maxUid;
            }
        }

        /// <summary>
        /// Количество локальных писем папки, которые, по данным индекса, есть на сервере.
        /// Позволяет пропустить фоновую догрузку папки, которая уже скачана целиком.
        /// </summary>
        public int CountFolderOnServer(string accountId, string folderRaw, long uidValidity)
        {
            lock (_sync)
            {
                int count = 0;
                foreach (MailIndexEntry e in Entries)
                {
                    if (e.AccountId != accountId) continue;
                    if (e.UidValidity != uidValidity) continue;
                    if (!e.OnServer) continue;
                    if (!string.Equals(e.FolderRaw, folderRaw, StringComparison.OrdinalIgnoreCase)) continue;
                    count++;
                }
                return count;
            }
        }

        public bool HasMessage(string accountId, string folderRaw, long uidValidity, long uid)
        {
            lock (_sync)
            {
                return Entries.Any(e =>
                    e.AccountId == accountId &&
                    string.Equals(e.FolderRaw, folderRaw, StringComparison.OrdinalIgnoreCase) &&
                    e.UidValidity == uidValidity &&
                    e.Uid == uid);
            }
        }

        /// <summary>
        /// Сверка локальной папки с актуальными UID на сервере:
        /// - Если письмо было явно заархивировано (IsArchived=true), просто снимаем флаг OnServer=false, локальная копия сохраняется.
        /// - Если письмо НЕ было заархивировано, но удалено на сервере (например, в веб-интерфейсе Яндекса/Gmail), удаляем его и локально.
        /// </summary>
        public int ReconcileFolderServerUids(string accountId, string folderRaw, long uidValidity, HashSet<long> serverUids)
        {
            List<MailIndexEntry> toRemove = new List<MailIndexEntry>();
            int changed = 0;

            lock (_sync)
            {
                foreach (MailIndexEntry e in Entries)
                {
                    if (e.AccountId != accountId) continue;
                    if (!string.Equals(e.FolderRaw, folderRaw, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!e.OnServer || e.Uid <= 0) continue;

                    bool missingOnServer = (e.UidValidity != uidValidity) || !serverUids.Contains(e.Uid);
                    if (!missingOnServer) continue;

                    if (e.IsArchived)
                    {
                        e.OnServer = false;
                        changed++;
                    }
                    else
                    {
                        toRemove.Add(e);
                        changed++;
                    }
                }

                foreach (MailIndexEntry rem in toRemove)
                {
                    Entries.Remove(rem);
                }
                if (toRemove.Count > 0) _cachedAllContacts = null;
            }

            foreach (MailIndexEntry rem in toRemove)
            {
                TryDeleteLocalFile(rem);
            }

            return changed;
        }

        public void DeleteLocalEntry(MailIndexEntry entry)
        {
            if (entry == null) return;
            lock (_sync)
            {
                Entries.Remove(entry);
                _cachedAllContacts = null;
            }
            TryDeleteLocalFile(entry);
            SaveIndex();
        }

        private void TryDeleteLocalFile(MailIndexEntry entry)
        {
            try
            {
                if (entry == null || string.IsNullOrEmpty(entry.RelativePath)) return;
                string fullPath = Path.Combine(_archiveDir, entry.RelativePath);
                if (File.Exists(fullPath)) File.Delete(fullPath);
            }
            catch { }
        }

        public MailIndexEntry SaveMessage(string accountId, string folderRaw, string folderDisplay, long uidValidity, long uid, byte[] rawEml, bool isRead, bool onServer, bool isArchived = false)
        {
            ParsedEmail parsed = MimeParser.Parse(rawEml);
            DateTime dt = parsed.DateUtc == default(DateTime) ? DateTime.UtcNow : parsed.DateUtc;

            string safeFolder = SanitizePathPart(folderDisplay);
            string relDir = Path.Combine(accountId, safeFolder, dt.Year.ToString("D4"), dt.Month.ToString("D2"));
            string fullDir = Path.Combine(_archiveDir, relDir);
            Directory.CreateDirectory(fullDir);

            string ext = CompressArchive ? ".eml.gz" : ".eml";
            string fileName = uid > 0 ? (uid + ext) : (Guid.NewGuid().ToString("N").Substring(0, 12) + ext);
            string relPath = Path.Combine(relDir, fileName);
            string fullPath = Path.Combine(_archiveDir, relPath);

            string searchBody = MimeParser.ExtractPlainTextForSearch(parsed);
            string snippet = searchBody.Length > 140 ? searchBody.Substring(0, 140) + "…" : searchBody;

            MailIndexEntry entry = new MailIndexEntry();
            entry.Id = Guid.NewGuid().ToString("N").Substring(0, 12);
            entry.AccountId = accountId;
            entry.FolderRaw = folderRaw;
            entry.FolderDisplay = folderDisplay;
            entry.Uid = uid;
            entry.UidValidity = uidValidity;
            entry.MessageId = parsed.MessageId;
            entry.From = parsed.From;
            entry.To = parsed.To;
            entry.Subject = string.IsNullOrWhiteSpace(parsed.Subject) ? "(без темы)" : parsed.Subject;
            entry.DateUtc = dt;
            entry.SizeBytes = rawEml.Length;
            entry.IsRead = isRead;
            entry.OnServer = onServer;
            entry.IsArchived = isArchived || !onServer;
            entry.RelativePath = relPath;
            entry.Snippet = snippet;
            entry.SearchText = SmartSearch.Normalize(searchBody);
            entry.Attachments = new List<AttachmentBadge>();

            foreach (ParsedAttachment att in parsed.Attachments)
            {
                if (!att.IsInline)
                {
                    entry.Attachments.Add(AttachmentBadge.From(att.FileName, att.Data != null ? att.Data.Length : 0));
                }
            }

            List<MailIndexEntry> replacedPending = null;
            lock (_sync)
            {
                // Одно и то же письмо может прийти одновременно из фоновой догрузки
                // и из ручной синхронизации — второй раз файл и запись не создаём.
                if (uid > 0)
                {
                    foreach (MailIndexEntry e in Entries)
                    {
                        if (e.Uid == uid &&
                            e.AccountId == accountId &&
                            e.UidValidity == uidValidity &&
                            string.Equals(e.FolderRaw, folderRaw, StringComparison.OrdinalIgnoreCase))
                        {
                            return e;
                        }
                    }
                }

                if (CompressArchive)
                {
                    using (FileStream fs = File.Create(fullPath))
                    using (GZipStream gz = new GZipStream(fs, CompressionLevel.Fastest))
                    {
                        gz.Write(rawEml, 0, rawEml.Length);
                    }
                }
                else
                {
                    File.WriteAllBytes(fullPath, rawEml);
                }

                if (uid > 0 && !string.IsNullOrWhiteSpace(parsed.MessageId))
                {
                    replacedPending = Entries.Where(e =>
                        e.AccountId == accountId &&
                        e.Uid == 0 &&
                        string.Equals(e.FolderRaw, folderRaw, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(e.MessageId, parsed.MessageId, StringComparison.OrdinalIgnoreCase)).ToList();
                    foreach (MailIndexEntry dup in replacedPending)
                    {
                        Entries.Remove(dup);
                    }
                }
                Entries.Add(entry);
                _cachedAllContacts = null;
            }
            if (replacedPending != null)
            {
                foreach (MailIndexEntry dup in replacedPending)
                {
                    if (!string.Equals(dup.RelativePath, entry.RelativePath, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDeleteLocalFile(dup);
                    }
                }
            }
            return entry;
        }

        public bool VerifyLocalCopy(MailIndexEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.RelativePath)) return false;
            string fullPath = Path.Combine(_archiveDir, entry.RelativePath);
            if (!File.Exists(fullPath)) return false;
            FileInfo fi = new FileInfo(fullPath);
            return fi.Length > 0;
        }

        public byte[] ReadRawEml(MailIndexEntry entry)
        {
            if (entry == null || string.IsNullOrEmpty(entry.RelativePath)) return null;
            string fullPath = Path.Combine(_archiveDir, entry.RelativePath);
            if (!File.Exists(fullPath)) return null;

            if (fullPath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
            {
                using (FileStream fs = File.OpenRead(fullPath))
                using (GZipStream gz = new GZipStream(fs, CompressionMode.Decompress))
                using (MemoryStream ms = new MemoryStream())
                {
                    gz.CopyTo(ms);
                    return ms.ToArray();
                }
            }
            return File.ReadAllBytes(fullPath);
        }

        public void ExportAsEml(MailIndexEntry entry, string targetFilePath)
        {
            byte[] raw = ReadRawEml(entry);
            if (raw == null) throw new FileNotFoundException("Локальный файл письма не найден.");
            File.WriteAllBytes(targetFilePath, raw);
        }

        public List<MailIndexEntry> Query(string accountId, string folderDisplay, string search, bool onlyWithAttachments, bool onlyLocal, bool onlyOnServer, bool onlyLarge)
        {
            return Query(accountId, folderDisplay, search, onlyWithAttachments, onlyLocal, onlyOnServer, onlyLarge, CancellationToken.None);
        }

        public List<MailIndexEntry> Query(string accountId, string folderDisplay, string search, bool onlyWithAttachments, bool onlyLocal, bool onlyOnServer, bool onlyLarge, CancellationToken token)
        {
            // Снимок ссылок под блокировкой, чтобы фильтрация в фоне не мешала
            // сохранению и удалению писем и не держала блокировку на всё время поиска.
            List<MailIndexEntry> snapshot;
            lock (_sync)
            {
                snapshot = new List<MailIndexEntry>(Entries);
            }

            List<MailIndexEntry> filtered = new List<MailIndexEntry>();
            for (int i = 0; i < snapshot.Count; i++)
            {
                if ((i & 0x3FF) == 0) token.ThrowIfCancellationRequested();
                MailIndexEntry e = snapshot[i];
                if (!string.IsNullOrEmpty(accountId) && e.AccountId != accountId) continue;
                if (!string.IsNullOrEmpty(folderDisplay) &&
                    !string.Equals(e.FolderDisplay, folderDisplay, StringComparison.OrdinalIgnoreCase)) continue;
                if (onlyWithAttachments && !e.HasAttachments) continue;
                if (onlyLocal && !(e.IsArchived || !e.OnServer)) continue;
                if (onlyOnServer && !e.OnServer) continue;
                if (onlyLarge && e.SizeBytes < 1024 * 1024) continue;
                filtered.Add(e);
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                List<SearchToken> tokens = SmartSearch.ParseQuery(search);
                if (tokens.Count > 0)
                {
                    // Первый проход — только точные совпадения (быстро). Если их достаточно,
                    // нечёткий проход по телам писем пропускаем: он нужен для редких слов с опечатками.
                    const int fuzzyThreshold = 200;
                    List<MailIndexEntry> exactMatches = new List<MailIndexEntry>();
                    for (int i = 0; i < filtered.Count; i++)
                    {
                        if ((i & 0x3F) == 0) token.ThrowIfCancellationRequested();
                        if (SmartSearch.MatchEntryExact(filtered[i], tokens)) exactMatches.Add(filtered[i]);
                    }
                    if (exactMatches.Count >= fuzzyThreshold)
                    {
                        exactMatches.Sort(CompareByDateDesc);
                        return exactMatches;
                    }

                    HashSet<MailIndexEntry> exactSet = new HashSet<MailIndexEntry>(exactMatches);
                    List<MailIndexEntry> fuzzyMatches = new List<MailIndexEntry>();
                    for (int i = 0; i < filtered.Count; i++)
                    {
                        if ((i & 0x3F) == 0) token.ThrowIfCancellationRequested();
                        MailIndexEntry entry = filtered[i];
                        if (exactSet.Contains(entry)) continue;
                        bool allExact;
                        if (SmartSearch.MatchEntry(entry, tokens, out allExact) && !allExact)
                        {
                            fuzzyMatches.Add(entry);
                        }
                    }
                    exactMatches.Sort(CompareByDateDesc);
                    if (fuzzyMatches.Count > 0)
                    {
                        fuzzyMatches.Sort(CompareByDateDesc);
                        exactMatches.AddRange(fuzzyMatches);
                    }
                    return exactMatches;
                }
            }

            filtered.Sort(CompareByDateDesc);
            return filtered;
        }

        private static int CompareByDateDesc(MailIndexEntry a, MailIndexEntry b)
        {
            return b.DateUtc.CompareTo(a.DateUtc);
        }

        private static string SanitizePathPart(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "Other";
            char[] invalid = Path.GetInvalidFileNameChars();
            string clean = name.Replace('/', '_').Replace('\\', '_');
            foreach (char c in invalid) clean = clean.Replace(c, '_');
            return clean.Trim();
        }

        private static void ReplaceFile(string tmpPath, string targetPath)
        {
            if (File.Exists(targetPath)) File.Delete(targetPath);
            File.Move(tmpPath, targetPath);
        }
    }
}
