using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Pemail.Models;

namespace Pemail.Net
{
    public class ImapSelectResult
    {
        public long UidValidity { get; set; }
        public int Exists { get; set; }
    }

    public class ImapFetchedMessage
    {
        public long Uid { get; set; }
        public bool IsRead { get; set; }
        public byte[] RawBytes { get; set; }
    }

    public class ImapDeleteResult
    {
        public long UidValidity { get; set; }
        public List<long> DeletedUids { get; private set; }
        public List<long> MissingUids { get; private set; }
        public List<long> FailedUids { get; private set; }

        public ImapDeleteResult()
        {
            DeletedUids = new List<long>();
            MissingUids = new List<long>();
            FailedUids = new List<long>();
        }
    }

    public class ImapClient : IDisposable
    {
        private TcpClient _tcp;
        private SslStream _ssl;
        private int _tagCounter;

        /// <summary>
        /// Подключается, выбирая способ входа по настройкам аккаунта:
        /// пароль приложения или Google OAuth 2.0 (XOAUTH2).
        /// </summary>
        public void Connect(AccountConfig account)
        {
            if (account == null) throw new ArgumentNullException("account");
            if (account.UsesOAuth)
            {
                ConnectAndLoginOAuth(account.ImapHost, account.ImapPort, account.Email, GoogleOAuth.GetAccessToken(account));
            }
            else
            {
                ConnectAndLogin(account.ImapHost, account.ImapPort, account.Email, account.GetPassword());
            }
        }

        public void ConnectAndLogin(string host, int port, string email, string password)
        {
            ConnectTls(host, port);

            List<string> loginResp = SendCommand("LOGIN " + QuoteImap(email) + " " + QuoteImap(password));
            EnsureOk(loginResp, "Ошибка входа IMAP (проверьте логин и пароль приложения)");
        }

        public void ConnectAndLoginOAuth(string host, int port, string email, string accessToken)
        {
            ConnectTls(host, port);

            string payload = "user=" + (email ?? string.Empty)
                + "\u0001auth=Bearer " + (accessToken ?? string.Empty) + "\u0001\u0001";
            string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));

            string tag = NextTag();
            WriteLineAscii(tag + " AUTHENTICATE XOAUTH2");
            string cont = ReadLineAscii();
            if (cont == null || !cont.StartsWith("+", StringComparison.Ordinal))
            {
                throw new IOException("Сервер IMAP не принял XOAUTH2: " + cont);
            }
            WriteLineAscii(b64);

            List<string> lines = new List<string>();
            while (true)
            {
                string line = ReadLineAscii();
                if (line == null) throw new IOException("Соединение IMAP закрыто сервером.");
                lines.Add(line);
                if (line.StartsWith("+", StringComparison.Ordinal))
                {
                    // Сервер вернул SASL-ошибку — пустая строка обязательна, иначе сессия повиснет.
                    WriteLineAscii(string.Empty);
                    continue;
                }
                if (line.StartsWith(tag + " ", StringComparison.OrdinalIgnoreCase)) break;
            }
            EnsureOk(lines, "Ошибка входа через Google (OAuth). Откройте «Аккаунты» и нажмите «Войти через Google»");
        }

        private void ConnectTls(string host, int port)
        {
            _tcp = new TcpClient();
            _tcp.ReceiveTimeout = 60000;
            _tcp.SendTimeout = 60000;
            _tcp.Connect(host, port);
            _ssl = new SslStream(_tcp.GetStream(), false);
            _ssl.AuthenticateAsClient(host);

            string greeting = ReadLineAscii();
            if (greeting == null || (!greeting.StartsWith("* OK", StringComparison.OrdinalIgnoreCase) && !greeting.StartsWith("* PREAUTH", StringComparison.OrdinalIgnoreCase)))
            {
                throw new IOException("Неожиданное приветствие IMAP: " + greeting);
            }
        }

        public List<MailFolderInfo> ListFolders()
        {
            List<string> lines = SendCommand("LIST \"\" \"*\"");
            EnsureOk(lines, "Не удалось получить список папок");
            List<MailFolderInfo> result = new List<MailFolderInfo>();
            Regex rx = new Regex(@"^\*\s+LIST\s+\(([^)]*)\)\s+(?:""([^""]*)""|NIL)\s+(.*)$", RegexOptions.IgnoreCase);

            foreach (string line in lines)
            {
                Match m = rx.Match(line);
                if (!m.Success) continue;
                string attrs = m.Groups[1].Value;
                string rawName = m.Groups[3].Value.Trim();
                if (rawName.StartsWith("\"") && rawName.EndsWith("\"") && rawName.Length >= 2)
                {
                    rawName = rawName.Substring(1, rawName.Length - 2).Replace("\\\"", "\"").Replace("\\\\", "\\");
                }

                bool noSelect = attrs.IndexOf("\\Noselect", StringComparison.OrdinalIgnoreCase) >= 0;
                MailFolderInfo info = new MailFolderInfo();
                info.RawName = rawName;
                info.DisplayName = DecodeModifiedUtf7(rawName);
                info.Attributes = attrs;
                info.IsSelectable = !noSelect;
                result.Add(info);
            }
            return result;
        }

        public bool TryGetQuota(out long usedKb, out long limitKb)
        {
            usedKb = 0;
            limitKb = 0;
            try
            {
                List<string> lines = SendCommand("GETQUOTAROOT \"INBOX\"");
                Regex rx = new Regex(@"STORAGE\s+(\d+)\s+(\d+)", RegexOptions.IgnoreCase);
                foreach (string line in lines)
                {
                    Match m = rx.Match(line);
                    if (m.Success)
                    {
                        long.TryParse(m.Groups[1].Value, out usedKb);
                        long.TryParse(m.Groups[2].Value, out limitKb);
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        public ImapSelectResult SelectFolder(string rawFolderName, bool readOnly)
        {
            string cmd = (readOnly ? "EXAMINE " : "SELECT ") + QuoteImap(rawFolderName);
            List<string> lines = SendCommand(cmd);
            EnsureOk(lines, "Не удалось открыть папку " + rawFolderName);

            ImapSelectResult res = new ImapSelectResult();
            foreach (string line in lines)
            {
                Match mv = Regex.Match(line, @"UIDVALIDITY\s+(\d+)", RegexOptions.IgnoreCase);
                if (mv.Success)
                {
                    long uv;
                    if (long.TryParse(mv.Groups[1].Value, out uv)) res.UidValidity = uv;
                }
                Match me = Regex.Match(line, @"^\*\s+(\d+)\s+EXISTS", RegexOptions.IgnoreCase);
                if (me.Success)
                {
                    int ex;
                    if (int.TryParse(me.Groups[1].Value, out ex)) res.Exists = ex;
                }
            }
            return res;
        }

        public List<long> SearchAllUids()
        {
            return SendSearch("UID SEARCH ALL");
        }

        /// <summary>
        /// UID писем, начиная с minUid включительно. Используется для быстрой
        /// проверки почты: сервер перечисляет только новые письма, а не всю папку.
        /// </summary>
        public List<long> SearchUidsSince(long minUid)
        {
            if (minUid <= 1) return SearchAllUids();

            List<long> all = SendSearch("UID SEARCH UID " + minUid + ":*");
            // По RFC 3501 диапазон "n:*" при n больше максимального UID всё равно
            // возвращает письмо с наибольшим UID, поэтому такие ответы отбрасываем.
            List<long> result = new List<long>();
            foreach (long uid in all)
            {
                if (uid >= minUid) result.Add(uid);
            }
            return result;
        }

        private List<long> SendSearch(string command)
        {
            List<string> lines = SendCommand(command);
            EnsureOk(lines, "Не удалось получить список UID");
            List<long> uids = new List<long>();
            foreach (string line in lines)
            {
                if (!line.StartsWith("* SEARCH", StringComparison.OrdinalIgnoreCase)) continue;
                string rest = line.Substring(8).Trim();
                if (string.IsNullOrEmpty(rest)) continue;
                string[] parts = rest.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (string p in parts)
                {
                    long u;
                    if (long.TryParse(p, out u)) uids.Add(u);
                }
            }
            return uids;
        }

        public ImapFetchedMessage FetchMessageByUid(long uid, bool markAsRead)
        {
            string tag = NextTag();
            string bodyItem = markAsRead ? "BODY[]" : "BODY.PEEK[]";
            WriteLineAscii(tag + " UID FETCH " + uid + " (UID FLAGS " + bodyItem + ")");

            ImapFetchedMessage msg = new ImapFetchedMessage();
            msg.Uid = uid;

            while (true)
            {
                string line = ReadLineAscii();
                if (line == null) throw new IOException("Соединение IMAP разорвано.");

                if (line.StartsWith(tag + " ", StringComparison.OrdinalIgnoreCase))
                {
                    if (!line.StartsWith(tag + " OK", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new IOException("Ошибка FETCH UID " + uid + ": " + line);
                    }
                    break;
                }

                if (line.IndexOf("\\Seen", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    msg.IsRead = true;
                }

                Match lit = Regex.Match(line, @"\{(\d+)\}$" );
                if (lit.Success)
                {
                    int len = int.Parse(lit.Groups[1].Value);
                    msg.RawBytes = ReadExactBytes(len);
                    ReadLineAscii(); // trailing line after literal
                }
            }
            return msg;
        }

        /// <summary>
        /// Переносит письма в Корзину и удаляет их из исходной папки.
        /// Gmail на COPY пачки, в которой есть несуществующий UID, отвечает
        /// "NO System Error (Failure)" и срывает всю пачку. Поэтому сначала
        /// проверяем, какие UID реально есть в папке, а при ошибке COPY дробим
        /// пачку пополам вплоть до одного письма — проблемное не блокирует остальные.
        /// </summary>
        public ImapDeleteResult DeleteMessagesFromServer(string rawFolderName, List<long> uids, string trashFolderRaw, long expectedUidValidity)
        {
            ImapDeleteResult result = new ImapDeleteResult();
            if (uids == null || uids.Count == 0) return result;

            ImapSelectResult sel = SelectFolder(rawFolderName, false);
            result.UidValidity = sel.UidValidity;

            if (expectedUidValidity > 0 && sel.UidValidity > 0 && sel.UidValidity != expectedUidValidity)
            {
                throw new IOException("UIDVALIDITY папки " + rawFolderName + " изменился (" +
                    expectedUidValidity + " -> " + sel.UidValidity +
                    "). Локальный индекс устарел: выполните полную синхронизацию (Ctrl+Shift+R) и повторите очистку.");
            }

            List<long> existing = FilterExistingUids(uids, result.MissingUids);
            bool isAlreadyTrash = !string.IsNullOrEmpty(trashFolderRaw) &&
                string.Equals(rawFolderName, trashFolderRaw, StringComparison.OrdinalIgnoreCase);

            if (!string.IsNullOrEmpty(trashFolderRaw) && !isAlreadyTrash)
            {
                CopyToTrashRecursive(existing, trashFolderRaw, result);
            }
            else
            {
                result.DeletedUids.AddRange(existing);
            }

            if (result.DeletedUids.Count > 0)
            {
                string deletedSet = string.Join(",", result.DeletedUids);
                List<string> storeResp = SendCommand("UID STORE " + deletedSet + " +FLAGS.SILENT (\\Deleted)");
                EnsureOk(storeResp, "Не удалось пометить письма на удаление");

                List<string> expResp = SendCommand("EXPUNGE");
                EnsureOk(expResp, "Не удалось выполнить EXPUNGE");
            }

            return result;
        }

        /// <summary>
        /// Оставляет только UID, которые есть в открытой папке; отсутствующие
        /// складывает в missing. Gmail валит COPY из-за любого "мёртвого" UID.
        /// </summary>
        private List<long> FilterExistingUids(List<long> uids, List<long> missing)
        {
            List<long> unique = new List<long>();
            HashSet<long> seen = new HashSet<long>();
            foreach (long uid in uids)
            {
                if (uid > 0 && seen.Add(uid)) unique.Add(uid);
            }

            const int BatchSize = 200;
            HashSet<long> found = new HashSet<long>();
            for (int i = 0; i < unique.Count; i += BatchSize)
            {
                int count = Math.Min(BatchSize, unique.Count - i);
                List<long> part = unique.GetRange(i, count);
                List<long> hits = SendSearch("UID SEARCH UID " + string.Join(",", part));
                foreach (long hit in hits) found.Add(hit);
            }

            List<long> existing = new List<long>();
            foreach (long uid in unique)
            {
                if (found.Contains(uid)) existing.Add(uid);
                else missing.Add(uid);
            }
            return existing;
        }

        /// <summary>
        /// Копирует пачку в Корзину. При NO от сервера рекурсивно делит пачку,
        /// чтобы один проблемный UID не мешал удалить остальные.
        /// </summary>
        private void CopyToTrashRecursive(List<long> uids, string trashFolderRaw, ImapDeleteResult result)
        {
            if (uids.Count == 0) return;

            string uidSet = string.Join(",", uids);
            try
            {
                List<string> copyResp = SendCommand("UID COPY " + uidSet + " " + QuoteImap(trashFolderRaw));
                EnsureOk(copyResp, "Не удалось перенести письма в корзину");
                result.DeletedUids.AddRange(uids);
            }
            catch (IOException)
            {
                if (uids.Count == 1)
                {
                    result.FailedUids.Add(uids[0]);
                    return;
                }

                int mid = uids.Count / 2;
                CopyToTrashRecursive(uids.GetRange(0, mid), trashFolderRaw, result);
                CopyToTrashRecursive(uids.GetRange(mid, uids.Count - mid), trashFolderRaw, result);
            }
        }

        public void EmptyTrash(string trashFolderRaw)
        {
            if (string.IsNullOrEmpty(trashFolderRaw)) return;
            SelectFolder(trashFolderRaw, false);
            List<long> uids = SearchAllUids();
            if (uids.Count == 0) return;

            const int BatchSize = 500;
            for (int i = 0; i < uids.Count; i += BatchSize)
            {
                int count = Math.Min(BatchSize, uids.Count - i);
                string uidSet = string.Join(",", uids.GetRange(i, count));
                List<string> storeResp = SendCommand("UID STORE " + uidSet + " +FLAGS.SILENT (\\Deleted)");
                EnsureOk(storeResp, "Не удалось пометить письма в Корзине на удаление");
            }

            List<string> expResp = SendCommand("EXPUNGE");
            EnsureOk(expResp, "Не удалось очистить Корзину");
        }

        public void AppendMessage(string rawFolderName, byte[] rawEml)
        {
            string tag = NextTag();
            WriteLineAscii(tag + " APPEND " + QuoteImap(rawFolderName) + " (\\Seen) {" + rawEml.Length + "}");
            string cont = ReadLineAscii();
            if (cont == null || !cont.StartsWith("+"))
            {
                throw new IOException("Сервер отклонил APPEND: " + cont);
            }
            _ssl.Write(rawEml, 0, rawEml.Length);
            byte[] crlf = Encoding.ASCII.GetBytes("\r\n");
            _ssl.Write(crlf, 0, crlf.Length);
            _ssl.Flush();

            List<string> resp = ReadUntilTag(tag);
            EnsureOk(resp, "Ошибка APPEND в папку " + rawFolderName);
        }

        private List<string> SendCommand(string command)
        {
            string tag = NextTag();
            WriteLineAscii(tag + " " + command);
            return ReadUntilTag(tag);
        }

        private List<string> ReadUntilTag(string tag)
        {
            List<string> lines = new List<string>();
            while (true)
            {
                string line = ReadLineAscii();
                if (line == null) throw new IOException("Соединение IMAP закрыто сервером.");
                lines.Add(line);
                if (line.StartsWith(tag + " ", StringComparison.OrdinalIgnoreCase)) break;
            }
            return lines;
        }

        private void EnsureOk(List<string> lines, string errorPrefix)
        {
            if (lines.Count == 0) throw new IOException(errorPrefix);
            string last = lines[lines.Count - 1];
            int sp = last.IndexOf(' ');
            if (sp < 0 || !last.Substring(sp + 1).StartsWith("OK", StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException(errorPrefix + ": " + last);
            }
        }

        private string NextTag()
        {
            _tagCounter++;
            return "A" + _tagCounter.ToString("D4");
        }

        private void WriteLineAscii(string line)
        {
            byte[] data = Encoding.ASCII.GetBytes(line + "\r\n");
            _ssl.Write(data, 0, data.Length);
            _ssl.Flush();
        }

        private string ReadLineAscii()
        {
            using (MemoryStream ms = new MemoryStream())
            {
                while (true)
                {
                    int b = _ssl.ReadByte();
                    if (b < 0)
                    {
                        if (ms.Length == 0) return null;
                        break;
                    }
                    if (b == '\n') break;
                    if (b != '\r') ms.WriteByte((byte)b);
                }
                return Encoding.ASCII.GetString(ms.ToArray());
            }
        }

        private byte[] ReadExactBytes(int count)
        {
            byte[] buffer = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                int read = _ssl.Read(buffer, offset, count - offset);
                if (read <= 0) throw new IOException("Неожиданный конец потока при чтении письма.");
                offset += read;
            }
            return buffer;
        }

        private static string QuoteImap(string s)
        {
            if (s == null) s = string.Empty;
            return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }

        public static string DecodeModifiedUtf7(string input)
        {
            if (string.IsNullOrEmpty(input) || input.IndexOf('&') < 0) return input;
            StringBuilder sb = new StringBuilder();
            int i = 0;
            while (i < input.Length)
            {
                if (input[i] == '&')
                {
                    int dash = input.IndexOf('-', i + 1);
                    if (dash < 0)
                    {
                        sb.Append(input.Substring(i));
                        break;
                    }
                    if (dash == i + 1)
                    {
                        sb.Append('&');
                    }
                    else
                    {
                        string b64 = input.Substring(i + 1, dash - i - 1).Replace(',', '/');
                        int mod = b64.Length % 4;
                        if (mod > 0) b64 += new string('=', 4 - mod);
                        try
                        {
                            byte[] bytes = Convert.FromBase64String(b64);
                            sb.Append(Encoding.BigEndianUnicode.GetString(bytes));
                        }
                        catch
                        {
                            sb.Append(input.Substring(i, dash - i + 1));
                        }
                    }
                    i = dash + 1;
                }
                else
                {
                    sb.Append(input[i]);
                    i++;
                }
            }
            return sb.ToString();
        }

        public void Dispose()
        {
            try
            {
                if (_ssl != null)
                {
                    WriteLineAscii(NextTag() + " LOGOUT");
                    _ssl.Dispose();
                }
            }
            catch { }
            try { if (_tcp != null) _tcp.Close(); } catch { }
        }
    }
}
