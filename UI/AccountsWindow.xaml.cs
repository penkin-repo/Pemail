using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Pemail.Models;
using Pemail.Net;
using Pemail.Storage;

namespace Pemail.UI
{
    public partial class AccountsWindow : Window
    {
        private readonly ArchiveStore _store;
        private AccountConfig _editing;
        private bool _suppressPreset;

        public bool Changed { get; private set; }

        public AccountsWindow(ArchiveStore store)
        {
            InitializeComponent();
            _store = store;
            RefreshList();
            if (_store.Accounts.Count > 0)
            {
                LstAccounts.SelectedIndex = 0;
            }
            else
            {
                StartNew();
            }
        }

        private void RefreshList()
        {
            LstAccounts.ItemsSource = null;
            LstAccounts.ItemsSource = _store.Accounts;
        }

        private void StartNew()
        {
            _editing = new AccountConfig();
            LstAccounts.SelectedIndex = -1;
            _suppressPreset = false;
            CmbProvider.SelectedIndex = 0;
            TxtDisplayName.Text = string.Empty;
            TxtEmail.Text = string.Empty;
            PwdBox.Password = string.Empty;
            ApplyProviderPreset(MailProvider.Gmail);
            ChkMarkRead.IsChecked = false;
            ChkOAuth.IsChecked = false;
            LoadOAuthClientFields();
            ApplyAuthModeAvailability(MailProvider.Gmail);
            TxtStatus.Text = string.Empty;
        }

        private void ApplyProviderPreset(MailProvider provider)
        {
            if (provider == MailProvider.Gmail)
            {
                TxtImapHost.Text = "imap.gmail.com";
                TxtImapPort.Text = "993";
                TxtSmtpHost.Text = "smtp.gmail.com";
                TxtSmtpPort.Text = "465";
                ChkImplicitTls.IsChecked = true;
            }
            else if (provider == MailProvider.Yandex)
            {
                TxtImapHost.Text = "imap.yandex.ru";
                TxtImapPort.Text = "993";
                TxtSmtpHost.Text = "smtp.yandex.ru";
                TxtSmtpPort.Text = "465";
                ChkImplicitTls.IsChecked = true;
            }
        }

        private void CmbProvider_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressPreset || !IsLoaded) return;
            MailProvider provider = (MailProvider)Math.Max(0, CmbProvider.SelectedIndex);
            ApplyProviderPreset(provider);
            ApplyAuthModeAvailability(provider);
        }

        /// <summary>OAuth 2.0 реализован только для Gmail — прочие остаются на пароле приложения.</summary>
        private void ApplyAuthModeAvailability(MailProvider provider)
        {
            bool supported = provider == MailProvider.Gmail;
            ChkOAuth.IsEnabled = supported;
            ChkOAuth.ToolTip = supported
                ? null
                : "Вход через Google доступен только для провайдера Gmail.";
            if (!supported) ChkOAuth.IsChecked = false;
            UpdateAuthModeUi();
        }

        private void LstAccounts_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            AccountConfig acc = LstAccounts.SelectedItem as AccountConfig;
            if (acc == null) return;
            _editing = acc;
            _suppressPreset = true;
            CmbProvider.SelectedIndex = (int)acc.Provider;
            TxtDisplayName.Text = acc.DisplayName;
            TxtEmail.Text = acc.Email;
            PwdBox.Password = string.Empty;
            TxtImapHost.Text = acc.ImapHost;
            TxtImapPort.Text = acc.ImapPort.ToString();
            TxtSmtpHost.Text = acc.SmtpHost;
            TxtSmtpPort.Text = acc.SmtpPort.ToString();
            ChkImplicitTls.IsChecked = acc.SmtpImplicitTls;
            ChkMarkRead.IsChecked = acc.MarkReadOnServer;
            ChkOAuth.IsChecked = acc.UsesOAuth;
            LoadOAuthClientFields();
            ApplyAuthModeAvailability(acc.Provider);
            TxtStatus.Text = string.Empty;
            _suppressPreset = false;
        }

        private void BtnNew_Click(object sender, RoutedEventArgs e)
        {
            StartNew();
        }

        private void BtnDelete_Click(object sender, RoutedEventArgs e)
        {
            AccountConfig acc = LstAccounts.SelectedItem as AccountConfig;
            if (acc == null) return;
            if (MessageBox.Show("Удалить аккаунт \"" + acc.DisplayName + "\" из настроек? Локальный архив на диске останется нетронутым.",
                "Удаление аккаунта", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }
            _store.Accounts.Remove(acc);
            _store.SaveAccounts();
            Changed = true;
            RefreshList();
            StartNew();
        }

        private AccountConfig BuildFromForm(out string error)
        {
            return BuildFromForm(true, out error);
        }

        private AccountConfig BuildFromForm(bool requireCredentials, out string error)
        {
            error = null;
            string email = TxtEmail.Text.Trim();
            if (string.IsNullOrEmpty(email) || !email.Contains("@"))
            {
                error = "Укажите корректный Email.";
                return null;
            }

            int imapPort;
            int smtpPort;
            if (!int.TryParse(TxtImapPort.Text.Trim(), out imapPort) || imapPort <= 0)
            {
                error = "Некорректный IMAP порт.";
                return null;
            }
            if (!int.TryParse(TxtSmtpPort.Text.Trim(), out smtpPort) || smtpPort <= 0)
            {
                error = "Некорректный SMTP порт.";
                return null;
            }

            AccountConfig target = _editing ?? new AccountConfig();
            target.Provider = (MailProvider)Math.Max(0, CmbProvider.SelectedIndex);
            target.Email = email;
            target.DisplayName = string.IsNullOrWhiteSpace(TxtDisplayName.Text) ? email : TxtDisplayName.Text.Trim();
            target.ImapHost = TxtImapHost.Text.Trim();
            target.ImapPort = imapPort;
            target.SmtpHost = TxtSmtpHost.Text.Trim();
            target.SmtpPort = smtpPort;
            target.SmtpImplicitTls = ChkImplicitTls.IsChecked == true;
            target.MarkReadOnServer = ChkMarkRead.IsChecked == true;
            target.AuthMode = ChkOAuth.IsChecked == true ? MailAuthMode.GoogleOAuth : MailAuthMode.Password;

            if (!requireCredentials) return target;

            if (target.UsesOAuth)
            {
                if (string.IsNullOrEmpty(target.EncryptedRefreshToken))
                {
                    error = "Сначала нажмите «Войти через Google» — без этого подключение невозможно.";
                    return null;
                }
                return target;
            }

            string pwd = PwdBox.Password;
            if (string.IsNullOrEmpty(pwd) && string.IsNullOrEmpty(target.EncryptedPassword))
            {
                error = "Введите пароль приложения.";
                return null;
            }
            if (!string.IsNullOrEmpty(pwd))
            {
                target.SetPassword(pwd);
            }
            return target;
        }

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            string err;
            AccountConfig cfg = BuildFromForm(out err);
            if (cfg == null)
            {
                TxtStatus.Text = err;
                return;
            }

            if (!_store.Accounts.Contains(cfg))
            {
                _store.Accounts.Add(cfg);
            }
            _editing = cfg;
            SaveOAuthClientFields();

            _store.SaveAccounts();
            Changed = true;
            RefreshList();
            LstAccounts.SelectedItem = _editing;
            TxtStatus.Text = "Сохранено.";
        }

        private async void BtnTest_Click(object sender, RoutedEventArgs e)
        {
            string err;
            AccountConfig cfg = BuildFromForm(out err);
            if (cfg == null)
            {
                TxtStatus.Text = err;
                return;
            }

            BtnTest.IsEnabled = false;
            TxtStatus.Text = "Подключение к " + cfg.ImapHost + "...";
            try
            {
                string summary = await Task.Run(() =>
                {
                    using (ImapClient imap = new ImapClient())
                    {
                        imap.Connect(cfg);
                        var folders = imap.ListFolders();
                        long usedKb, limitKb;
                        bool hasQ = imap.TryGetQuota(out usedKb, out limitKb);
                        string qText = hasQ
                            ? string.Format(", квота: {0:0.00} / {1:0.0} ГБ", usedKb / 1048576.0, limitKb / 1048576.0)
                            : string.Empty;
                        return "Успешно! Найдено папок: " + folders.Count + qText;
                    }
                });
                TxtStatus.Text = summary;
            }
            catch (Exception ex)
            {
                TxtStatus.Text = "Ошибка: " + ex.Message;
            }
            finally
            {
                BtnTest.IsEnabled = true;
            }
        }

        private void ChkOAuth_Click(object sender, RoutedEventArgs e)
        {
            UpdateAuthModeUi();
        }

        private void UpdateAuthModeUi()
        {
            bool oauth = ChkOAuth.IsChecked == true;
            PnlOAuth.Visibility = oauth ? Visibility.Visible : Visibility.Collapsed;
            PwdBox.IsEnabled = !oauth;
            TxtHint.Text = oauth
                ? "Пароль приложения не нужен: доступ выдаётся через браузер, refresh-токен хранится в зашифрованном виде."
                : "Для Gmail и Яндекса нужен пароль приложения (не основной пароль). Оставьте поле пустым при редактировании, чтобы не менять сохранённый пароль.";
            UpdateOAuthStatus();
        }

        private void UpdateOAuthStatus()
        {
            if (ChkOAuth.IsChecked != true)
            {
                TxtOAuthStatus.Text = string.Empty;
                BtnOAuthConnect.Content = "Войти через Google";
                BtnOAuthSignOut.IsEnabled = false;
                return;
            }

            bool connected = _editing != null && !string.IsNullOrEmpty(_editing.EncryptedRefreshToken);
            BtnOAuthSignOut.IsEnabled = connected;
            BtnOAuthConnect.Content = connected ? "Переподключить Google" : "Войти через Google";
            TxtOAuthStatus.Text = connected
                ? "Google подключён: вход на сервер идёт по OAuth, пароль не используется."
                : "Вход через Google ещё не выполнен.";
        }

        private void LoadOAuthClientFields()
        {
            OAuthClientConfig client = OAuthClientConfig.Load();
            TxtClientId.Text = client.ClientId ?? string.Empty;
            PwdClientSecret.Password = client.ClientSecret ?? string.Empty;
        }

        private void SaveOAuthClientFields()
        {
            if (string.IsNullOrWhiteSpace(TxtClientId.Text) && string.IsNullOrEmpty(PwdClientSecret.Password))
            {
                return;
            }
            OAuthClientConfig client = new OAuthClientConfig();
            client.ClientId = TxtClientId.Text.Trim();
            client.ClientSecret = PwdClientSecret.Password;
            client.Save();
        }

        private async void BtnOAuthConnect_Click(object sender, RoutedEventArgs e)
        {
            string err;
            AccountConfig cfg = BuildFromForm(false, out err);
            if (cfg == null)
            {
                TxtStatus.Text = err;
                return;
            }

            SaveOAuthClientFields();
            if (!OAuthClientConfig.Load().IsComplete)
            {
                TxtStatus.Text = "Заполните Client ID и Client Secret из Google Cloud Console.";
                return;
            }

            BtnOAuthConnect.IsEnabled = false;
            TxtStatus.Text = "Ожидаем подтверждения в браузере...";
            try
            {
                string email = cfg.Email;
                string refreshToken = await Task.Run(() => GoogleOAuth.AuthorizeInteractive(email));

                cfg.SetRefreshToken(refreshToken);
                cfg.SetPassword(string.Empty);
                cfg.AuthMode = MailAuthMode.GoogleOAuth;
                PwdBox.Password = string.Empty;
                GoogleOAuth.ForgetAccessToken(cfg);
                _editing = cfg;

                if (!_store.Accounts.Contains(cfg))
                {
                    _store.Accounts.Add(cfg);
                }
                _store.SaveAccounts();

                Changed = true;
                RefreshList();
                LstAccounts.SelectedItem = cfg;
                ChkOAuth.IsChecked = true;
                UpdateAuthModeUi();
                TxtStatus.Text = "Вход через Google выполнен.";
            }
            catch (Exception ex)
            {
                TxtStatus.Text = "Ошибка: " + ex.Message;
            }
            finally
            {
                BtnOAuthConnect.IsEnabled = true;
            }
        }

        private void BtnOAuthSignOut_Click(object sender, RoutedEventArgs e)
        {
            if (_editing == null) return;
            if (MessageBox.Show("Отключить вход через Google для аккаунта \"" + _editing.DisplayName + "\"?\nПароль приложения при этом не меняется.",
                "Вход через Google", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }

            _editing.EncryptedRefreshToken = string.Empty;
            GoogleOAuth.ForgetAccessToken(_editing);
            if (_store.Accounts.Contains(_editing))
            {
                _store.SaveAccounts();
            }
            Changed = true;
            UpdateOAuthStatus();
            TxtStatus.Text = "Вход через Google отключён.";
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
