# AGENTS.md — Pemail

Инструкции для AI-агентов, работающих с кодовой базой **Pemail**.

## Стек и жёсткие ограничения

- **Платформа:** чистый `.NET Framework 4.8` + `WPF`, C# 5/6-совместимый синтаксис (компилируется системным `MSBuild.exe` из `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\MSBuild.exe`).
- **Ноль внешних зависимостей:** не добавлять NuGet-пакеты и сторонние DLL. Используются только системные сборки (`System.Security`, `System.Web.Extensions`, `PresentationFramework` и др.).
- **Язык C#:** не использовать фичи C# 7+ (кортежи, pattern matching `is var`, switch expressions, `using var`, интерполяцию `$""` в некоторых сборках старого компилятора лучше тоже избегать — проект собирается системным `csc.exe` 4.8).
- **Платформа сборки:** `PlatformTarget = x64`, `ApplicationIcon = app.ico`.

## Команда сборки

Из корня `Pemail` (в `sh` передавать ключи с `-`, а не `/`):

```sh
"/c/Windows/Microsoft.NET/Framework64/v4.0.30319/MSBuild.exe" Pemail.csproj -p:Configuration=Release -nologo -v:minimal
```

> Если `bin/Release/Pemail.exe` заблокирован (MSB3021/MSB3027), значит приложение запущено у пользователя — не завершать процесс принудительно, попросить пользователя закрыть окно.

## Архитектура и инварианты

1. **Безопасность данных пользователя:**
   - Пароли приложений и OAuth refresh-токены шифруются через `ProtectedData` (`DataProtectionScope.CurrentUser`) в `Models/AccountConfig.cs`.
   - Никогда не коммитить `PemailData/`, `bin/`, `obj/`, `*.eml`, `*.eml.gz`, `accounts.json`, `oauth-client.json`, `client_secret_*.json`, `index.bin`, `index.json`, `contacts.json`, `lists.json`, `drafts.json`, `DraftFiles/`.
   - Перед удалением писем с сервера в режиме архивации (`CleanupWindow`, `BtnArchiveSingle_Click`) **обязательно** проверять `ArchiveStore.VerifyLocalCopy(entry)`.
   - `Net/MailLog.cs` предназначен только для диагностики этапов и ошибок. Не записывать в журнал пароли, OAuth access/refresh-токены, Client Secret, AUTH-команды с учётными данными или содержимое писем.

2. **Логика синхронизации и архива (`Storage/ArchiveStore.cs`, `UI/MainWindow.xaml.cs`):**
   - `OnServer = true, IsArchived = false` — обычное синхронизированное письмо. Если его удалили на сервере (Яндекс/Gmail), `ReconcileFolderServerUids` удаляет его и локально при синхронизации.
   - `OnServer = true, IsArchived = true` — письмо закреплено в локальном архиве, но пока остаётся на сервере. `BtnArchiveKeepServer_Click` проверяет локальную копию и только устанавливает `IsArchived`; никаких IMAP-команд удаления в этом режиме быть не должно.
   - `OnServer = false, IsArchived = true` — письмо находится только в локальном архиве. «В архив (убрать с сервера)» и «Очистка ГБ» устанавливают этот режим после успешного удаления письма на сервере.
   - Синхронизация никогда не удаляет архивные письма (`IsArchived = true`) с диска: если письмо исчезло на сервере, она лишь снимает флаг `OnServer`.
   - Локальные черновики (`IsDraft = true`, `drafts.json`, `DraftFiles/`) не участвуют в серверной сверке и не должны удаляться синхронизацией.
   - `RebuildFolderTree()` обязан сохранять текущую выбранную папку пользователя и не сбрасывать выделение на «Все письма».
   - Быстрая проверка (`F5`) спрашивает только UID новее локального максимума (`ArchiveStore.GetFolderMaxUid` + `ImapClient.SearchUidsSince`) и не выполняет сверку удалений; полная синхронизация (`Ctrl+Shift+R`) перебирает все UID и сверяет удаления. Фоновая догрузка не должна идти параллельно с ручной синхронизацией.
   - Индекс писем хранится в `PemailData/index.bin` в двоичном формате с версией (`IndexBinaryVersion`). При изменении набора полей записи нужно увеличивать версию и предусматривать миграцию; старый `index.json` автоматически читается один раз и заменяется бинарным индексом.
   - `MailIndexEntry.SearchText` хранится в нижнем регистре (см. `SmartSearch.Normalize`) — поиск не должен создавать нормализованные копии тела на каждый запрос. Поиск/фильтрация списка выполняются в фоне (`RefreshMessageList`), чтобы не блокировать ввод.

3. **Сетевые протоколы (`Net/ImapClient.cs`, `Net/SmtpClientEx.cs`, `Net/GoogleOAuth.cs`):**
   - Gmail OAuth использует Authorization Code + PKCE с loopback-redirect и XOAUTH2 для IMAP/SMTP; Client ID / Client Secret загружаются из `PemailData/oauth-client.json`, а не встраиваются в исходники.
   - Скачивание по умолчанию идёт через `BODY.PEEK[]`, чтобы не сбивать статус «непрочитано» на сервере (если не включено `MarkReadOnServer`).
   - Для реального освобождения квоты на Gmail и Яндексе удаление выполняется через `UID COPY` в Корзину (`\Trash`) + `+FLAGS.SILENT (\Deleted)` + `EXPUNGE` (и опционально `EmptyTrash`).
   - Перед удалением `ImapClient.DeleteMessagesFromServer` сверяет `UIDVALIDITY` папки с индексом и отсеивает уже отсутствующие на сервере UID: Gmail на `UID COPY` с «мёртвым» UID отвечает `NO System Error (Failure)` и срывает всю пачку. При ошибке COPY пачка рекурсивно дробится до одного письма, а `EmptyTrash` помечает письма порциями. Неудавшиеся UID не помечаются удалёнными и остаются в списке.
   - В `ImapClient.ListFolders()` папки-метки Gmail `[Gmail]/All Mail` (`\All`), «Важное» и «Помеченные» (`MailFolderInfo.IsIgnoredGmailLabelName`) исключаются из скачивания в `MainWindow` во избежание дублирования писем. Корзина (`MailFolderInfo.IsTrash`) также не скачивается ни при синхронизации, ни в фоновой догрузке: после «Очистки ГБ» письма уже лежат в локальном архиве, и повторная загрузка из Trash дублировала бы их. Уже скачанные записи Корзины при полной синхронизации только сверяются с сервером (без догрузки), чтобы после очистки Trash локальные дубли удалялись.
   - При отправке через Gmail `IMAP APPEND` в `Sent` не делается (Gmail сам сохраняет отправленные письма в `Sent`).

4. **UI и темы (`App.xaml`, `UI/ThemeManager.cs`):**
   - Все цвета интерфейса должны ссылаться на `{DynamicResource ...}`, чтобы переключение светлой и мягкой тёмной темы работало мгновенно во всех окнах.
   - Для `TreeViewItem` не задавать жёсткие цвета выделения в `Style.Resources` — они управляются через `SystemColors.HighlightBrushKey` / `InactiveSelectionHighlightBrushKey` в `ThemeManager`.
   - Все иконки в интерфейсе — векторные `Geometry` (`Path`) в `App.xaml`, без юникод-эмодзи.
   - В списке писем используется `SelectionMode="Extended"` (`Shift`/`Ctrl`), без чекбоксов.
   - В `ComposeWindow` поддерживается отправка по `Ctrl+Enter` и автоподсказки адресов из `ArchiveStore.SuggestContacts`.
   - При открытии `ComposeWindow` фокус ставится в «Кому» (`ComposeWindow_Loaded`); `Tab` ведёт в «Тему», затем в тело письма. Переход реализован обработчиками `PreviewKeyDown` (`RecipientBox_PreviewKeyDown`, `TxtSubject_PreviewKeyDown`), а не только `TabIndex`, чтобы пропускать кнопки и «Копию». При открытом попапе подсказок `Tab` сначала выбирает адрес.
   - Окна `ComposeWindow` — немодальные и **без `Owner`**: иначе сворачивание письма утягивает за собой главное окно. `WM_SYSCOMMAND` / `SC_MINIMIZE` перехватывается в `HwndSource`, письмо прячется и показывается вкладкой в `PanelComposeTabs` главного окна, а не сворачивает всё приложение.
   - Перетаскивание файлов в `ComposeWindow` добавляет вложения; обрабатывать только `DataFormats.FileDrop` через `PreviewDragOver` / `PreviewDrop`, чтобы не ломать перетаскивание текста внутри письма.
   - Горячие клавиши главного окна: `Ctrl+N` — новое письмо, `Ctrl+R` — ответ на выбранное (кроме случая, когда фокус в поле ввода), `F5` — быстрая проверка, `Ctrl+Shift+R` — полная синхронизация.

5. **Версионирование (`AppInfo.cs`, `Properties/AssemblyInfo.cs`):**
   - Номер версии задаётся только в `AppInfo.Version` (major.minor.patch) и `AppInfo.VersionFull` (четыре компонента); `Properties/AssemblyInfo.cs` ссылается на эти константы для `AssemblyVersion` / `AssemblyFileVersion` / `AssemblyInformationalVersion`.
   - Короткая подпись `vX.Y.Z` выводится мелким шрифтом в правом нижнем углу строки состояния главного окна через `{x:Static app:AppInfo.DisplayVersion}`; не дублировать номер версии в других окнах.
   - При выпуске новой версии обновлять обе константы в `AppInfo.cs` и пересобирать проект.
