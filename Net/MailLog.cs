using System;
using System.IO;
using System.Text;

namespace Pemail.Net
{
    /// <summary>
    /// Локальный диагностический журнал сетевых операций.
    /// Пароли, OAuth-токены и содержимое писем сюда не записываются.
    /// </summary>
    public static class MailLog
    {
        private static readonly object Sync = new object();

        public static string CurrentLogPath
        {
            get
            {
                string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PemailData", "Logs");
                return Path.Combine(dir, "mail-" + DateTime.Now.ToString("yyyy-MM-dd") + ".log");
            }
        }

        public static void Info(string source, string message)
        {
            Write(source, message);
        }

        public static void Error(string source, string message, Exception error)
        {
            Write(source, message + Environment.NewLine + (error != null ? error.ToString() : "Неизвестная ошибка"));
        }

        private static void Write(string source, string message)
        {
            try
            {
                lock (Sync)
                {
                    string path = CurrentLogPath;
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    string line = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "] ["
                        + (source ?? "MAIL") + "] " + (message ?? string.Empty) + Environment.NewLine;
                    File.AppendAllText(path, line, Encoding.UTF8);
                }
            }
            catch
            {
                // Диагностика не должна прерывать отправку или синхронизацию.
            }
        }
    }
}
