using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using Pemail.Models;

namespace Pemail.Net
{
    public class SmtpClientEx
    {
        public static byte[] BuildMimeMessage(string fromDisplay, string fromEmail, string toList, string ccList, string subject, string textBody, string inReplyTo, string references, List<string> attachmentPaths, string htmlBody = null)
        {
            string mixedBoundary = "----Pemail_Mix_" + Guid.NewGuid().ToString("N");
            string altBoundary = "----Pemail_Alt_" + Guid.NewGuid().ToString("N");
            string senderDomain = ExtractDomain(fromEmail);
            string msgId = "<" + Guid.NewGuid().ToString("N") + "@" + senderDomain + ">";
            StringBuilder sb = new StringBuilder();
            sb.AppendFormat("From: {0}\r\n", FormatSingleAddressHeader(fromDisplay, fromEmail));
            sb.AppendFormat("To: {0}\r\n", FormatAddressListHeader(toList));
            if (!string.IsNullOrWhiteSpace(ccList)) sb.AppendFormat("Cc: {0}\r\n", FormatAddressListHeader(ccList));
            sb.AppendFormat("Subject: {0}\r\n", EncodeHeader(subject ?? string.Empty));
            DateTimeOffset now = DateTimeOffset.Now;
            string tzSign = now.Offset < TimeSpan.Zero ? "-" : "+";
            TimeSpan tzAbs = now.Offset.Duration();
            string rfcDate = now.ToString("ddd, dd MMM yyyy HH:mm:ss ", System.Globalization.CultureInfo.InvariantCulture)
                + tzSign + tzAbs.Hours.ToString("D2") + tzAbs.Minutes.ToString("D2");
            sb.AppendFormat("Date: {0}\r\n", rfcDate);
            sb.AppendFormat("Message-ID: {0}\r\n", msgId);
            if (!string.IsNullOrWhiteSpace(inReplyTo)) sb.AppendFormat("In-Reply-To: {0}\r\n", inReplyTo.Replace("\r", " ").Replace("\n", " ").Trim());
            if (!string.IsNullOrWhiteSpace(references)) sb.AppendFormat("References: {0}\r\n", references.Replace("\r", " ").Replace("\n", " ").Trim());
            sb.Append("MIME-Version: 1.0\r\n");

            bool hasHtml = !string.IsNullOrWhiteSpace(htmlBody);
            bool hasAtt = attachmentPaths != null && attachmentPaths.Count > 0;

            if (!hasAtt && !hasHtml)
            {
                sb.Append("Content-Type: text/plain; charset=utf-8\r\n");
                sb.Append("Content-Transfer-Encoding: base64\r\n\r\n");
                sb.Append(WrapBase64(Encoding.UTF8.GetBytes(textBody ?? string.Empty)));
                return Encoding.ASCII.GetBytes(sb.ToString());
            }

            if (!hasAtt && hasHtml)
            {
                AppendAlternativeBody(sb, altBoundary, textBody, htmlBody);
                return Encoding.ASCII.GetBytes(sb.ToString());
            }

            sb.AppendFormat("Content-Type: multipart/mixed; boundary=\"{0}\"\r\n\r\n", mixedBoundary);
            sb.AppendFormat("--{0}\r\n", mixedBoundary);
            if (hasHtml)
            {
                AppendAlternativeBody(sb, altBoundary, textBody, htmlBody);
            }
            else
            {
                sb.Append("Content-Type: text/plain; charset=utf-8\r\n");
                sb.Append("Content-Transfer-Encoding: base64\r\n\r\n");
                sb.Append(WrapBase64(Encoding.UTF8.GetBytes(textBody ?? string.Empty)));
            }
            sb.Append("\r\n");

            foreach (string path in attachmentPaths)
            {
                if (!File.Exists(path)) continue;
                string fileName = Path.GetFileName(path);
                byte[] fileBytes = File.ReadAllBytes(path);
                sb.AppendFormat("--{0}\r\n", mixedBoundary);
                sb.AppendFormat("Content-Type: application/octet-stream; name=\"{0}\"\r\n", EncodeHeader(fileName));
                sb.AppendFormat("Content-Disposition: attachment; filename=\"{0}\"\r\n", EncodeHeader(fileName));
                sb.Append("Content-Transfer-Encoding: base64\r\n\r\n");
                sb.Append(WrapBase64(fileBytes));
                sb.Append("\r\n");
            }

            sb.AppendFormat("--{0}--\r\n", mixedBoundary);
            return Encoding.ASCII.GetBytes(sb.ToString());
        }

        private static void AppendAlternativeBody(StringBuilder sb, string altBoundary, string textBody, string htmlBody)
        {
            sb.AppendFormat("Content-Type: multipart/alternative; boundary=\"{0}\"\r\n\r\n", altBoundary);
            sb.AppendFormat("--{0}\r\n", altBoundary);
            sb.Append("Content-Type: text/plain; charset=utf-8\r\n");
            sb.Append("Content-Transfer-Encoding: base64\r\n\r\n");
            sb.Append(WrapBase64(Encoding.UTF8.GetBytes(textBody ?? string.Empty)));
            sb.Append("\r\n");
            sb.AppendFormat("--{0}\r\n", altBoundary);
            sb.Append("Content-Type: text/html; charset=utf-8\r\n");
            sb.Append("Content-Transfer-Encoding: base64\r\n\r\n");
            sb.Append(WrapBase64(Encoding.UTF8.GetBytes(htmlBody ?? string.Empty)));
            sb.Append("\r\n");
            sb.AppendFormat("--{0}--\r\n", altBoundary);
        }

        public sealed class SmtpSession : IDisposable
        {
            private TcpClient _tcp;
            private Stream _stream;
            private StreamReader _reader;
            private StreamWriter _writer;
            private bool _connected;

            public void ConnectAndAuth(AccountConfig account, Action<string> stage = null)
            {
                Dispose();
                _tcp = new TcpClient();
                _tcp.ReceiveTimeout = 60000;
                _tcp.SendTimeout = 60000;
                ReportStage(stage, "Подключение к SMTP " + account.SmtpHost + ":" + account.SmtpPort + "...");
                _tcp.Connect(account.SmtpHost, account.SmtpPort);
                ReportStage(stage, "TCP-соединение установлено.");

                _stream = _tcp.GetStream();
                if (account.SmtpImplicitTls)
                {
                    ReportStage(stage, "Установка защищённого TLS-соединения...");
                    SslStream ssl = new SslStream(_stream, false);
                    ssl.AuthenticateAsClient(account.SmtpHost);
                    _stream = ssl;
                    ReportStage(stage, "TLS-соединение установлено.");
                }

                _reader = new StreamReader(_stream, Encoding.ASCII);
                _writer = new StreamWriter(_stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };

                string ehloDomain = ExtractDomain(account.Email);
                ReportStage(stage, "Ожидание приветствия SMTP-сервера...");
                ExpectCode(_reader, 220);
                _writer.WriteLine("EHLO " + ehloDomain);
                ExpectCode(_reader, 250);

                if (!account.SmtpImplicitTls)
                {
                    ReportStage(stage, "Переключение SMTP-соединения на STARTTLS...");
                    _writer.WriteLine("STARTTLS");
                    ExpectCode(_reader, 220);
                    SslStream ssl = new SslStream(_tcp.GetStream(), false);
                    ssl.AuthenticateAsClient(account.SmtpHost);
                    _stream = ssl;
                    _reader = new StreamReader(_stream, Encoding.ASCII);
                    _writer = new StreamWriter(_stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
                    _writer.WriteLine("EHLO " + ehloDomain);
                    ExpectCode(_reader, 250);
                    ReportStage(stage, "STARTTLS установлен.");
                }

                if (account.UsesOAuth)
                {
                    ReportStage(stage, "Получение access-токена Google...");
                    string accessToken = GoogleOAuth.GetAccessToken(account);
                    ReportStage(stage, "Авторизация SMTP через XOAUTH2...");
                    AuthenticateXoauth2(account.Email, accessToken);
                }
                else
                {
                    ReportStage(stage, "Авторизация SMTP через AUTH LOGIN...");
                    _writer.WriteLine("AUTH LOGIN");
                    ExpectCode(_reader, 334);
                    _writer.WriteLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(account.Email)));
                    ExpectCode(_reader, 334);
                    _writer.WriteLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(account.GetPassword())));
                    ExpectCode(_reader, 235);
                }
                _connected = true;
                ReportStage(stage, "SMTP-авторизация выполнена.");
            }

            private void AuthenticateXoauth2(string email, string accessToken)
            {
                string payload = "user=" + (email ?? string.Empty)
                    + "\u0001auth=Bearer " + (accessToken ?? string.Empty) + "\u0001\u0001";
                string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));

                _writer.WriteLine("AUTH XOAUTH2 " + b64);
                string line = ReadSmtpLine();
                if (line == null) throw new IOException("SMTP сервер закрыл соединение.");

                if (line.StartsWith("334", StringComparison.Ordinal))
                {
                    // Сервер вернул SASL-ошибку — обмен нужно завершить пустой строкой.
                    _writer.WriteLine(string.Empty);
                    line = ReadSmtpLine();
                }
                if (line == null) throw new IOException("SMTP сервер закрыл соединение.");
                if (!line.StartsWith("235", StringComparison.Ordinal))
                {
                    throw new IOException("Ошибка входа через Google (SMTP): " + line
                        + ". Откройте «Аккаунты» и нажмите «Войти через Google».");
                }
            }

            private string ReadSmtpLine()
            {
                string line = _reader.ReadLine();
                while (line != null && line.Length >= 4 && line[3] == '-')
                {
                    line = _reader.ReadLine();
                }
                return line;
            }

            private static void ReportStage(Action<string> callback, string message)
            {
                MailLog.Info("SMTP", message);
                if (callback != null) callback(message);
            }

            public bool IsConnected
            {
                get { return _connected && _tcp != null && _tcp.Connected; }
            }

            public void SendMessage(string fromEmail, List<string> recipients, byte[] rawMime, Action<string> stage = null)
            {
                if (!IsConnected) throw new IOException("Нет активного SMTP-соединения.");
                if (recipients == null || recipients.Count == 0)
                {
                    throw new IOException("Не указан ни один получатель письма.");
                }

                List<string> validRecipients = new List<string>();
                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string rcpt in recipients)
                {
                    string addr = ExtractEmailAddress(rcpt);
                    if (IsValidEmailAddress(addr) && seen.Add(addr))
                    {
                        validRecipients.Add(addr);
                    }
                }
                if (validRecipients.Count == 0)
                {
                    throw new IOException("Не найдено ни одного корректного email-адреса получателя.");
                }

                ReportStage(stage, "SMTP: проверка адреса отправителя...");
                _writer.WriteLine("MAIL FROM:<" + ExtractEmailAddress(fromEmail) + ">");
                ExpectCode(_reader, 250);

                ReportStage(stage, "SMTP: проверка получателей (" + validRecipients.Count + ")...");
                foreach (string addr in validRecipients)
                {
                    _writer.WriteLine("RCPT TO:<" + addr + ">");
                    ExpectCode(_reader, 250);
                }

                _writer.WriteLine("DATA");
                ExpectCode(_reader, 354);

                ReportStage(stage, "Передача письма на SMTP-сервер (" + rawMime.Length + " байт)...");
                string mimeText = Encoding.ASCII.GetString(rawMime);
                string dotStuffed = mimeText.Replace("\r\n.", "\r\n..");
                if (dotStuffed.StartsWith(".")) dotStuffed = "." + dotStuffed;
                _writer.Write(dotStuffed);
                if (!dotStuffed.EndsWith("\r\n")) _writer.Write("\r\n");
                _writer.WriteLine(".");
                ExpectCode(_reader, 250);
                ReportStage(stage, "SMTP-сервер принял письмо.");
            }

            public void TryReset()
            {
                if (!IsConnected) return;
                try
                {
                    _writer.WriteLine("RSET");
                    ExpectCode(_reader, 250);
                }
                catch
                {
                    _connected = false;
                }
            }

            public void Dispose()
            {
                if (_connected && _writer != null)
                {
                    try { _writer.WriteLine("QUIT"); }
                    catch { }
                }
                _connected = false;
                if (_writer != null) { try { _writer.Dispose(); } catch { } _writer = null; }
                if (_reader != null) { try { _reader.Dispose(); } catch { } _reader = null; }
                if (_stream != null) { try { _stream.Dispose(); } catch { } _stream = null; }
                if (_tcp != null) { try { _tcp.Close(); } catch { } _tcp = null; }
            }
        }

        public static void Send(AccountConfig account, List<string> recipients, byte[] rawMime, Action<string> stage = null)
        {
            using (SmtpSession session = new SmtpSession())
            {
                session.ConnectAndAuth(account, stage);
                session.SendMessage(account.Email, recipients, rawMime, stage);
            }
        }

        public static List<string> ParseRecipients(string input)
        {
            List<string> list = new List<string>();
            if (string.IsNullOrWhiteSpace(input)) return list;
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string[] parts = input.Split(new char[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string p in parts)
            {
                string addr = ExtractEmailAddress(p);
                if (IsValidEmailAddress(addr) && seen.Add(addr))
                {
                    list.Add(addr);
                }
            }
            return list;
        }

        public static string ExtractEmailAddress(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            int lt = raw.IndexOf('<');
            int gt = raw.IndexOf('>');
            if (lt >= 0 && gt > lt) return raw.Substring(lt + 1, gt - lt - 1).Trim();
            string trimmed = raw.Trim();
            if (IsValidEmailAddress(trimmed)) return trimmed;
            string[] tokens = trimmed.Split(new char[] { ' ', '\t', '"', '\'', '(', ')' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string tok in tokens)
            {
                string clean = tok.Trim('.', ',', ';', ':');
                if (IsValidEmailAddress(clean)) return clean;
            }
            return trimmed;
        }

        public static bool IsValidEmailAddress(string addr)
        {
            if (string.IsNullOrWhiteSpace(addr)) return false;
            if (addr.IndexOfAny(new char[] { ' ', '\t', '\r', '\n', '<', '>', ',', ';' }) >= 0) return false;
            int at = addr.IndexOf('@');
            if (at <= 0 || at != addr.LastIndexOf('@') || at >= addr.Length - 3) return false;
            string domain = addr.Substring(at + 1);
            int dot = domain.IndexOf('.');
            if (dot <= 0 || dot >= domain.Length - 1) return false;
            if (domain.EndsWith(".")) return false;
            for (int i = 0; i < addr.Length; i++)
            {
                if (addr[i] < 33 || addr[i] > 126) return false;
            }
            return true;
        }

        private static string ExtractDomain(string email)
        {
            string addr = ExtractEmailAddress(email);
            int at = addr.IndexOf('@');
            if (at > 0 && at < addr.Length - 1)
            {
                string d = addr.Substring(at + 1).Trim();
                if (!string.IsNullOrEmpty(d) && d.IndexOf('.') > 0) return d;
            }
            return "localhost.localdomain";
        }

        private static string FormatSingleAddressHeader(string displayName, string email)
        {
            string cleanEmail = ExtractEmailAddress(email);
            string cleanName = (displayName ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            if (string.IsNullOrEmpty(cleanName) || cleanName.Equals(cleanEmail, StringComparison.OrdinalIgnoreCase))
            {
                return cleanEmail;
            }
            return EncodeDisplayName(cleanName) + " <" + cleanEmail + ">";
        }

        private static string FormatAddressListHeader(string rawList)
        {
            if (string.IsNullOrWhiteSpace(rawList)) return string.Empty;
            string[] parts = rawList.Split(new char[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            List<string> formatted = new List<string>();
            foreach (string part in parts)
            {
                string trimmed = part.Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;

                string email;
                string name = string.Empty;
                int lt = trimmed.IndexOf('<');
                int gt = trimmed.IndexOf('>');
                if (lt >= 0 && gt > lt)
                {
                    email = trimmed.Substring(lt + 1, gt - lt - 1).Trim();
                    name = trimmed.Substring(0, lt).Trim(' ', '"', '\'');
                }
                else
                {
                    email = ExtractEmailAddress(trimmed);
                }

                if (!IsValidEmailAddress(email)) continue;
                if (string.IsNullOrWhiteSpace(name) || name.Equals(email, StringComparison.OrdinalIgnoreCase))
                {
                    formatted.Add(email);
                }
                else
                {
                    formatted.Add(EncodeDisplayName(name) + " <" + email + ">");
                }
            }
            return string.Join(", ", formatted);
        }

        private static string EncodeDisplayName(string name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;
            bool asciiOnly = true;
            bool needsQuotes = false;
            foreach (char c in name)
            {
                if (c > 127)
                {
                    asciiOnly = false;
                    break;
                }
                if (c == ',' || c == ';' || c == ':' || c == '(' || c == ')' || c == '<' || c == '>' || c == '@' || c == '.' || c == '\\' || c == '"')
                {
                    needsQuotes = true;
                }
            }
            if (!asciiOnly)
            {
                return "=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(name)) + "?=";
            }
            if (needsQuotes)
            {
                return "\"" + name.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
            }
            return name;
        }

        private static void ExpectCode(StreamReader reader, int expectedCode)
        {
            string lastLine = null;
            while (true)
            {
                string line = reader.ReadLine();
                if (line == null) throw new IOException("SMTP сервер закрыл соединение.");
                lastLine = line;
                if (line.Length < 4 || line[3] != '-') break;
            }
            int code;
            if (lastLine.Length < 3 || !int.TryParse(lastLine.Substring(0, 3), out code) || code != expectedCode)
            {
                throw new IOException("Ошибка SMTP (ожидался " + expectedCode + "): " + lastLine);
            }
        }

        private static string EncodeHeader(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            bool asciiOnly = true;
            foreach (char c in text)
            {
                if (c > 127) { asciiOnly = false; break; }
            }
            if (asciiOnly) return text;
            return "=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) + "?=";
        }

        private static string WrapBase64(byte[] data)
        {
            string b64 = Convert.ToBase64String(data);
            StringBuilder sb = new StringBuilder(b64.Length + b64.Length / 30);
            for (int i = 0; i < b64.Length; i += 76)
            {
                int len = Math.Min(76, b64.Length - i);
                sb.Append(b64, i, len);
                sb.Append("\r\n");
            }
            return sb.ToString();
        }
    }
}
