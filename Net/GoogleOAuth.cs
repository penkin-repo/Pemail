using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using System.Web.Script.Serialization;
using Pemail.Models;

namespace Pemail.Net
{
    /// <summary>
    /// Вход в Google по OAuth 2.0 невозможен без повторного согласия пользователя
    /// (токен отозван, истёк или изменился пароль аккаунта).
    /// </summary>
    public class OAuthReauthRequiredException : Exception
    {
        public OAuthReauthRequiredException(string message) : base(message) { }
    }

    /// <summary>
    /// Client ID / Client Secret приложения из Google Cloud Console.
    /// Хранится в PemailData\oauth-client.json, чтобы не пересобирать программу.
    /// </summary>
    public class OAuthClientConfig
    {
        public string ClientId { get; set; }
        public string ClientSecret { get; set; }

        public bool IsComplete
        {
            get { return !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret); }
        }

        public static string ConfigPath
        {
            get
            {
                string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PemailData");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "oauth-client.json");
            }
        }

        public static OAuthClientConfig Load()
        {
            try
            {
                string path = ConfigPath;
                if (!File.Exists(path)) return new OAuthClientConfig();
                JavaScriptSerializer json = new JavaScriptSerializer();
                OAuthClientConfig cfg = json.Deserialize<OAuthClientConfig>(File.ReadAllText(path, Encoding.UTF8));
                return cfg ?? new OAuthClientConfig();
            }
            catch
            {
                return new OAuthClientConfig();
            }
        }

        public void Save()
        {
            JavaScriptSerializer json = new JavaScriptSerializer();
            File.WriteAllText(ConfigPath, json.Serialize(this), Encoding.UTF8);
        }
    }

    /// <summary>
    /// OAuth 2.0 (Authorization Code + PKCE) для IMAP/SMTP Gmail через XOAUTH2.
    /// Браузер открывается системный, код возвращается на loopback 127.0.0.1,
    /// refresh-токен хранится в AccountConfig под DPAPI.
    /// </summary>
    public static class GoogleOAuth
    {
        public const string Scope = "https://mail.google.com/";

        private const string AuthEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
        private const string TokenEndpoint = "https://oauth2.googleapis.com/token";
        private const int LoopbackTimeoutSeconds = 300;
        private const int TokenTimeoutMs = 30000;

        private static readonly object _sync = new object();
        private static readonly Dictionary<string, CachedToken> _cache = new Dictionary<string, CachedToken>();

        private class CachedToken
        {
            public string AccessToken;
            public DateTime ExpiresUtc;
        }

        /// <summary>
        /// Открывает браузер, ждёт код на loopback и возвращает refresh-токен (уже не сохранённый).
        /// Блокирующий вызов: запускать из Task.Run.
        /// </summary>
        public static string AuthorizeInteractive(string emailHint)
        {
            OAuthClientConfig cfg = OAuthClientConfig.Load();
            if (!cfg.IsComplete)
            {
                throw new InvalidOperationException(
                    "Не заданы OAuth Client ID и Client Secret. Заполните их в окне «Аккаунты» в разделе «Вход через Google».");
            }

            string verifier = CreateCodeVerifier();
            string challenge = CreateCodeChallenge(verifier);
            string state = Guid.NewGuid().ToString("N");

            TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                string redirectUri = "http://127.0.0.1:" + port.ToString() + "/";
                string authUrl = BuildAuthUrl(cfg.ClientId, redirectUri, challenge, state, emailHint);

                try
                {
                    Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        "Не удалось открыть браузер для входа в Google (" + ex.Message + "). Откройте вручную:\n" + authUrl);
                }

                string code = WaitForAuthorizationCode(listener, state);
                Dictionary<string, object> tokens = ExchangeCode(code, cfg, redirectUri, verifier);
                string refresh = GetString(tokens, "refresh_token");
                if (string.IsNullOrEmpty(refresh))
                {
                    throw new InvalidOperationException(
                        "Google не вернул refresh-токен. Отзовите доступ приложения в настройках аккаунта Google и повторите вход.");
                }
                return refresh;
            }
            finally
            {
                try { listener.Stop(); }
                catch { }
            }
        }

        /// <summary>
        /// Возвращает актуальный access-токен для аккаунта, обновляя его по refresh-токену при необходимости.
        /// </summary>
        public static string GetAccessToken(AccountConfig account)
        {
            if (account == null) throw new ArgumentNullException("account");

            lock (_sync)
            {
                CachedToken cached;
                if (!string.IsNullOrEmpty(account.Id) && _cache.TryGetValue(account.Id, out cached)
                    && cached.ExpiresUtc > DateTime.UtcNow.AddSeconds(60))
                {
                    return cached.AccessToken;
                }
            }

            string refreshToken = account.GetRefreshToken();
            if (string.IsNullOrEmpty(refreshToken))
            {
                throw new OAuthReauthRequiredException(
                    "Для аккаунта " + account.Email + " не выполнен вход через Google. Откройте «Аккаунты» и нажмите «Войти через Google».");
            }

            OAuthClientConfig cfg = OAuthClientConfig.Load();
            if (!cfg.IsComplete)
            {
                throw new InvalidOperationException(
                    "Не заданы OAuth Client ID и Client Secret. Заполните их в окне «Аккаунты» в разделе «Вход через Google».");
            }

            Dictionary<string, string> form = new Dictionary<string, string>();
            form["client_id"] = cfg.ClientId;
            form["client_secret"] = cfg.ClientSecret;
            form["refresh_token"] = refreshToken;
            form["grant_type"] = "refresh_token";

            Dictionary<string, object> data = PostTokenRequest(form);
            string access = GetString(data, "access_token");
            if (string.IsNullOrEmpty(access))
            {
                throw new IOException("Сервер Google не вернул access-токен.");
            }
            int expiresIn = GetInt(data, "expires_in", 3600);

            lock (_sync)
            {
                CachedToken token = new CachedToken();
                token.AccessToken = access;
                token.ExpiresUtc = DateTime.UtcNow.AddSeconds(expiresIn);
                _cache[account.Id] = token;
            }
            return access;
        }

        public static void ForgetAccessToken(AccountConfig account)
        {
            if (account == null || string.IsNullOrEmpty(account.Id)) return;
            lock (_sync)
            {
                _cache.Remove(account.Id);
            }
        }

        private static string BuildAuthUrl(string clientId, string redirectUri, string challenge, string state, string emailHint)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(AuthEndpoint);
            sb.Append("?client_id=").Append(Uri.EscapeDataString(clientId));
            sb.Append("&redirect_uri=").Append(Uri.EscapeDataString(redirectUri));
            sb.Append("&response_type=code");
            sb.Append("&scope=").Append(Uri.EscapeDataString(Scope));
            sb.Append("&code_challenge=").Append(challenge);
            sb.Append("&code_challenge_method=S256");
            sb.Append("&state=").Append(state);
            sb.Append("&access_type=offline");
            sb.Append("&prompt=consent");
            if (!string.IsNullOrWhiteSpace(emailHint))
            {
                sb.Append("&login_hint=").Append(Uri.EscapeDataString(emailHint.Trim()));
            }
            return sb.ToString();
        }

        private static string WaitForAuthorizationCode(TcpListener listener, string expectedState)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(LoopbackTimeoutSeconds);

            // Браузер может открыть лишние соединения (favicon и т.п.) — обрабатываем несколько.
            for (int attempt = 0; attempt < 5; attempt++)
            {
                int remainMs = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                if (remainMs <= 0) break;

                IAsyncResult ar = listener.BeginAcceptTcpClient(null, null);
                if (!ar.AsyncWaitHandle.WaitOne(remainMs)) break;

                string query = null;
                bool isCallback = false;

                using (TcpClient client = listener.EndAcceptTcpClient(ar))
                {
                    try
                    {
                        client.ReceiveTimeout = 10000;
                        NetworkStream stream = client.GetStream();
                        string requestHead = ReadRequestHead(stream);
                        query = ExtractQuery(requestHead);
                        isCallback = !string.IsNullOrEmpty(query)
                            && (query.IndexOf("code=", StringComparison.Ordinal) >= 0
                                || query.IndexOf("error=", StringComparison.Ordinal) >= 0);
                        WriteHttpResponse(stream, isCallback, isCallback ? CallbackHtml() : null);
                    }
                    catch (IOException)
                    {
                        continue;
                    }
                }

                if (!isCallback) continue;

                NameValueCollection qs = HttpUtility.ParseQueryString(query);
                string error = qs["error"];
                if (!string.IsNullOrEmpty(error))
                {
                    string description = qs["error_description"];
                    throw new InvalidOperationException("Google отклонил вход: " + error
                        + (string.IsNullOrEmpty(description) ? string.Empty : " — " + description));
                }
                string state = qs["state"];
                if (!string.Equals(state, expectedState, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Некорректный ответ OAuth (state не совпадает). Повторите вход.");
                }
                string code = qs["code"];
                if (string.IsNullOrEmpty(code))
                {
                    throw new InvalidOperationException("Google не вернул код авторизации.");
                }
                return code;
            }

            throw new TimeoutException("Вход через Google не был завершён: ожидание ответа браузера истекло. Попробуйте снова.");
        }

        private static string ReadRequestHead(NetworkStream stream)
        {
            MemoryStream ms = new MemoryStream();
            int matched = 0;
            int b;
            while ((b = stream.ReadByte()) >= 0)
            {
                ms.WriteByte((byte)b);
                if ((matched == 0 || matched == 2) && b == '\r') matched++;
                else if ((matched == 1 || matched == 3) && b == '\n') matched++;
                else matched = 0;

                if (matched == 4) break;
                if (ms.Length > 16384) break;
            }
            return Encoding.ASCII.GetString(ms.ToArray());
        }

        private static string ExtractQuery(string requestHead)
        {
            if (string.IsNullOrEmpty(requestHead)) return null;
            int lineEnd = requestHead.IndexOf("\r\n", StringComparison.Ordinal);
            string requestLine = lineEnd > 0 ? requestHead.Substring(0, lineEnd) : requestHead;
            int firstSpace = requestLine.IndexOf(' ');
            if (firstSpace < 0) return null;
            int secondSpace = requestLine.IndexOf(' ', firstSpace + 1);
            string target = secondSpace > 0
                ? requestLine.Substring(firstSpace + 1, secondSpace - firstSpace - 1)
                : requestLine.Substring(firstSpace + 1);
            int q = target.IndexOf('?');
            return q >= 0 ? target.Substring(q + 1) : null;
        }

        private static void WriteHttpResponse(NetworkStream stream, bool ok, string htmlBody)
        {
            byte[] body = Encoding.UTF8.GetBytes(htmlBody ?? string.Empty);
            string head = (ok
                    ? "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\n"
                    : "HTTP/1.1 204 No Content\r\nContent-Type: text/plain; charset=utf-8\r\n")
                + "Content-Length: " + body.Length.ToString() + "\r\n"
                + "Cache-Control: no-store\r\n"
                + "Connection: close\r\n\r\n";
            byte[] headBytes = Encoding.ASCII.GetBytes(head);
            stream.Write(headBytes, 0, headBytes.Length);
            if (body.Length > 0) stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        private static string CallbackHtml()
        {
            return "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>Pemail</title></head>"
                + "<body style=\"font-family:Segoe UI,Arial;margin:48px;color:#111827\">"
                + "<h2>Готово</h2><p>Вход в Google выполнен. Эту вкладку можно закрыть и вернуться в Pemail.</p>"
                + "</body></html>";
        }

        private static Dictionary<string, object> ExchangeCode(string code, OAuthClientConfig cfg, string redirectUri, string verifier)
        {
            Dictionary<string, string> form = new Dictionary<string, string>();
            form["code"] = code;
            form["client_id"] = cfg.ClientId;
            form["client_secret"] = cfg.ClientSecret;
            form["redirect_uri"] = redirectUri;
            form["grant_type"] = "authorization_code";
            form["code_verifier"] = verifier;
            return PostTokenRequest(form);
        }

        private static Dictionary<string, object> PostTokenRequest(Dictionary<string, string> form)
        {
            // Google принимает только TLS 1.2+; на случай старых настроек Windows включаем явно.
            try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; }
            catch { }

            StringBuilder sb = new StringBuilder();
            foreach (KeyValuePair<string, string> kv in form)
            {
                if (sb.Length > 0) sb.Append('&');
                sb.Append(Uri.EscapeDataString(kv.Key));
                sb.Append('=');
                sb.Append(Uri.EscapeDataString(kv.Value ?? string.Empty));
            }
            byte[] payload = Encoding.ASCII.GetBytes(sb.ToString());

            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(TokenEndpoint);
            request.Method = "POST";
            request.ContentType = "application/x-www-form-urlencoded";
            request.Accept = "application/json";
            request.UserAgent = "Pemail/1.0";
            request.Timeout = TokenTimeoutMs;
            request.ReadWriteTimeout = TokenTimeoutMs;
            using (Stream s = request.GetRequestStream())
            {
                s.Write(payload, 0, payload.Length);
            }

            HttpStatusCode status = HttpStatusCode.OK;
            string responseText;
            try
            {
                using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                {
                    status = response.StatusCode;
                    using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                    {
                        responseText = reader.ReadToEnd();
                    }
                }
            }
            catch (WebException ex)
            {
                HttpWebResponse errorResponse = ex.Response as HttpWebResponse;
                if (errorResponse == null)
                {
                    throw new IOException("Не удалось связаться с сервером авторизации Google: " + ex.Message, ex);
                }
                using (errorResponse)
                {
                    status = errorResponse.StatusCode;
                    using (StreamReader reader = new StreamReader(errorResponse.GetResponseStream(), Encoding.UTF8))
                    {
                        responseText = reader.ReadToEnd();
                    }
                }
            }

            Dictionary<string, object> data = null;
            try
            {
                JavaScriptSerializer json = new JavaScriptSerializer();
                data = json.Deserialize<Dictionary<string, object>>(responseText);
            }
            catch
            {
                data = null;
            }

            if (status != HttpStatusCode.OK || data == null)
            {
                string error = data != null ? GetString(data, "error") : null;
                string description = data != null ? GetString(data, "error_description") : null;

                if (string.Equals(error, "invalid_grant", StringComparison.OrdinalIgnoreCase))
                {
                    throw new OAuthReauthRequiredException(
                        "Доступ Google больше не действует (истёк, отозван или изменён пароль). "
                        + "Откройте «Аккаунты» и снова нажмите «Войти через Google».");
                }
                if (string.Equals(error, "invalid_client", StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException("Google не принял Client ID/Secret. Проверьте значения в окне «Аккаунты»"
                        + (string.IsNullOrEmpty(description) ? "." : ": " + description));
                }
                throw new IOException("Ошибка авторизации Google: "
                    + (string.IsNullOrEmpty(error) ? "HTTP " + ((int)status).ToString() : error)
                    + (string.IsNullOrEmpty(description) ? string.Empty : " — " + description));
            }
            return data;
        }

        private static string CreateCodeVerifier()
        {
            byte[] bytes = new byte[32];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }
            return Base64Url(bytes);
        }

        private static string CreateCodeChallenge(string verifier)
        {
            using (SHA256 sha = SHA256.Create())
            {
                return Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));
            }
        }

        private static string Base64Url(byte[] data)
        {
            return Convert.ToBase64String(data).Replace("+", "-").Replace("/", "_").TrimEnd('=');
        }

        private static string GetString(Dictionary<string, object> data, string key)
        {
            if (data == null) return null;
            object value;
            if (!data.TryGetValue(key, out value) || value == null) return null;
            return value as string ?? value.ToString();
        }

        private static int GetInt(Dictionary<string, object> data, string key, int fallback)
        {
            string raw = GetString(data, key);
            int result;
            return int.TryParse(raw, out result) ? result : fallback;
        }
    }
}
