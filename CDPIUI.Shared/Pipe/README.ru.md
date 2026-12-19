[English](README.md) | **Русский**

Документация проекта: [указатель](../../docs/README.md) · [процесс разработки](../../docs/engineering.md).


# Протокол pipe

Главное окно (GUI) (`CDPIUI.exe`) и трей (`CDPIUI_TrayIcon.exe`) обмениваются сообщениями через один именованный канал (pipe).
Трей — сервер pipe. GUI — клиент pipe.

| Часть | Файл |
|---|---|
| Общий базовый класс, кадрирование, модели сообщений | `CDPIUI.Shared/Pipe/` |
| Сервер (трей) | `CDPIUI.TrayIcon/Helper/Basic/ConnectionHelper.cs` (`PipeServer`), `PipeAccessPolicy.cs` |
| Обработчики и отправители трея | `CDPIUI.TrayIcon/Helper/Basic/CommandsHandler.cs`, `CDPIUI.TrayIcon/Helper/PipeHelper.cs` |
| Клиент (GUI) | `CDPIUI.Core/Communication/PipeClientService.cs` |
| Обработчики и отправители GUI | `CDPIUI.Core/Communication/CoreCommandsHandler.cs`, `CDPIUI.Core/Communication/PipeHelper.cs`, `CDPIUI/Commands/CommandsHandler.cs` |

## Pipe и подключение

- У pipe нет постоянного имени. Трей создаёт новое имя при каждом запуске: `CDPIUI_` и 32 шестнадцатеричных символа в верхнем регистре, то есть 128 случайных бит (`PipeSession.CreatePipeName`).
- Трей создаёт pipe с `PipeOptions.FirstPipeInstance`. Если pipe с таким именем уже существует, создание завершается ошибкой. Поэтому трей никогда не добавляет экземпляр к pipe другой программы.
- Трей записывает имя в файл сеанса только после того, как создал pipe (см. [Файл сеанса](#файл-сеанса)). Поэтому другая программа не может первой создать pipe с этим именем.
- Сервер принимает одного клиента за раз (`_maxServerInstances = 1`).
- Клиент подключается с `TokenImpersonationLevel.Identification`.
- После отключения сервер создаёт новый экземпляр pipe с тем же именем и ждёт следующего клиента.
- Если сервер не может создать pipe или записать файл сеанса, он создаёт новое имя и пытается снова через 2 секунды. Программа пользователя рабочего стола может прочитать имя и создать pipe с ним, пока сервер создаёт следующий экземпляр. Эта программа не знает нового имени, пока сервер снова не создаст pipe.

GUI подключается в `PipeClientService.Start`:

1. GUI пытается подключиться в течение 2 секунд.
2. Если процесс `CDPIUI_TrayIcon` запущен, GUI пытается снова в течение 15 секунд.
3. Если подключения нет, GUI запускает `CDPIUI_ElevatedLauncher.exe tray <arguments>` с `runas` и завершает свой процесс. Программа запуска запускает `CDPIUI_TrayIcon.exe` без переменных .NET из профиля пользователя.
4. Затем трей снова запускает GUI (см. [CDPIUI.TrayIcon/README.ru.md](../../CDPIUI.TrayIcon/README.ru.md)).

На шагах 1 и 2 GUI читает файл сеанса каждые 0,5 секунды и пытается подключиться к pipe, имя которого указано в файле. Поэтому GUI находит трей, который запускается во время ожидания. Если файла нет или он повреждён, GUI работает так, как будто трей не запущен.

На компьютере работает один трей (мьютекс `Global\CDPIUI_TrayInstance`). Случайное имя позволяет существовать второму pipe, но компоненты, системный прокси и файл сеанса общие для всех сеансов Windows. Поэтому трей во втором сеансе Windows по-прежнему завершается при запуске.

## Безопасность

### Доступ к pipe

`PipeAccessPolicy.CreatePipeSecurity` задаёт такой список доступа:

| Учётная запись | Доступ |
|---|---|
| Пользователь трея (владелец) | `FullControl` |
| `LocalSystem` | `FullControl` |
| Пользователь рабочего стола, если это не пользователь трея | `ReadWrite` |
| `Network` | `FullControl`, запрет |

Пользователь рабочего стола — владелец процесса окна оболочки (`GetShellWindow`).
Это правило нужно, когда трей работает с правами администратора под другой учётной записью администратора.

### Проверка исполняемого файла другой стороны

Каждая сторона проверяет исполняемый файл другого процесса (`PipePeerVerifier`):

- Сервер вызывает `IsClientExpected`. Ожидаемый клиент — `CDPIUI.exe` в папке трея.
- Клиент вызывает `IsServerExpected`. Ожидаемый сервер — `CDPIUI_TrayIcon.exe` в папке GUI.
- Сборки Release сравнивают полные пути к образам.
- Сборки `DEBUG` сравнивают только имена файлов, потому что у GUI и трея разные выходные папки.

Сервер отключает клиента, который не прошёл проверку.
Клиент завершает свой процесс, если сервер не прошёл проверку.

### Файл сеанса

Файл сеанса — `<application folder>\.session\pipe.key` (`PipeSessionFile`). Трей записывает его (`PipeSessionWriter`). GUI читает его.

- Строка 1 — имя pipe. Строка 2 — ключ pipe.
- Ключ новый при каждом запуске: 32 случайных байта в шестнадцатеричном виде (`PipeSession.CreateKey`).
- При запуске, до запуска сервера pipe, трей удаляет файл предыдущего запуска.
- Когда трей создал pipe, он записывает файл. Он записывает новый файл со случайным временным именем, затем переименовывает этот файл в `pipe.key`. Поэтому читатель никогда не получает часть файла. Трей заменяет ссылку или файл другого владельца по этому пути. Он не записывает данные через них.
- У файла защищённый список доступа: SYSTEM, Administrators и пользователь трея имеют полный доступ, пользователь рабочего стола может его читать. Другие пользователи не могут прочитать имя или ключ.
- В установке MSI создавать файлы в папке установки могут только администраторы. Поэтому никто не может подложить туда файл до трея.
- GUI читает имя и ключ вместе перед каждой попыткой подключения. Поэтому имя и ключ всегда относятся к одному запуску трея. У перезапущенного трея новое имя и новый ключ. GUI использует их при следующем подключении.
- GUI не принимает файл больше 1 КиБ, файл не из ровно двух строк, а также файл с именем или ключом в другом формате.
- GUI также не принимает однострочный формат предыдущих версий (только ключ). Трей предыдущей версии использует постоянное имя, а обновление завершает GUI и трей до замены их файлов. Поэтому новый GUI и трей предыдущей версии не работают вместе.

Файл трея, который завершился, например после сбоя, остаётся до следующего запуска трея. Другая программа может создать pipe со старым именем. Тогда GUI может подключиться к этому pipe. GUI проверяет образ сервера pipe до отправки ключа (см. [Проверка исполняемого файла другой стороны](#проверка-исполняемого-файла-другой-стороны)). Поэтому другая программа не получает ключ, а GUI завершает свой процесс.

ПРИМЕЧАНИЕ: Имя и ключ разделяют пользователей компьютера, а не программы одного пользователя. Когда пользователь рабочего стола повышает права трея своей же учётной записью (обычный случай), любая его программа может прочитать `pipe.key`, а пользователь трея может также заменить или удалить его. Программа этого пользователя может также занять единственный экземпляр pipe или держать `pipe.key` открытым, чтобы трей не мог его заменить. Это отказ в обслуживании со стороны того же пользователя. Проверку, что подключается только GUI, выполняет проверка пути клиента в `PipePeerVerifier`.

### Авторизация

1. После подключения сервер отправляет `Service/ConnectOK`.
2. Клиент отправляет `Service/RequestAuth` с ключом `GUID`. Значение — ключ из того же чтения файла сеанса, что и имя pipe.
3. Если ключ трея не пуст и значение равно ему, сервер отправляет `Service/AuthOK`. Сравнение занимает одинаковое время для любого неверного значения.
4. Во всех остальных случаях сервер отправляет `Service/AuthFAIL` и отключает клиента.

Правила:

- Пустой ключ не авторизует ни одного клиента.
- Сервер отключает клиента, если клиент не авторизован через 15 секунд после подключения.
- Неудачный `RequestAuth` всегда отключает клиента, даже после более раннего `AuthOK`. Клиент не может повторить попытку в том же подключении.
- До авторизации сервер отправляет только сообщения `Service` (`PipeServer.CanSend`).
- До авторизации сервер обрабатывает только `RequestAuth`. Все остальные сообщения он игнорирует и записывает предупреждение в журнал.
- В записях журнала о полученных, поставленных в очередь и неудачных сообщениях значение `GUID` заменяется на `***` (`PipeServiceBase.RedactSecrets`).

## Кадрирование

`StreamString` записывает каждое сообщение как один кадр:

- Текст — UTF-16 LE (`Encoding.Unicode`).
- Перед текстом сообщения короче 0xFFFF байт стоит длина: 2 байта, big-endian.
- У более длинного сообщения стоит маркер `0xFF 0xFF`, затем длина: 4 байта, big-endian.
- Максимальная длина сообщения — 16 МиБ. Более длинное сообщение вызывает `InvalidDataException`.

`PipeServiceBase.SendMessageAsync` использует блокировку, поэтому за раз записывается только один кадр.

## Модель сообщения

Сообщение — это URI:

```text
cdpiui://<Target>/<MessageType>?<key>=<value>&<key>=<value>&
```

- `<Target>` — имя из `PipeMessageTargetIds`.
- `<MessageType>` — имя из enum сообщений цели, например `CONPTYMessageIds`.
- `MessageBaseModel<T>.ToString` записывает имя значения enum, а не целое число. `IntMessageType` в URI не используется.
- Данные — это `NameValueCollection`. Ключи и значения экранируются через `Uri.EscapeDataString`.
- У сообщения без данных нет части `?`.

`PipeModelConvertor.ConvertBack` читает сообщение:

- Хост и путь разбираются через `Enum.Parse(..., ignoreCase: true)`. `Uri` переводит хост в нижний регистр.
- Строка запроса разбирается через `HttpUtility.ParseQueryString`.
- Неизвестная цель или неизвестный тип вызывают исключение. `PipeServiceBase` записывает его в журнал и игнорирует сообщение.
- Значение `null` отправляется как пустая строка. Получатель получает `""`, а не `null`.

Используйте `PipePayloadCodec` (URL-безопасный Base64 от UTF-8) для двоичных данных и для путей, которые не должны измениться при передаче.
Его используют `CaptureHelpOutput` и сообщения с выводом справки.

## Семейства сообщений

Направление: «GUI → трей» или «трей → GUI». В GUI сообщения обрабатывают `CoreCommandsHandler` и `CDPIUI/Commands/CommandsHandler.cs`.

### Service

| Тип | Направление | Данные |
|---|---|---|
| `ConnectOK` | трей → GUI | нет |
| `RequestAuth` | GUI → трей | `GUID` |
| `AuthOK` | трей → GUI | нет. GUI вызывает событие `Connected`. |
| `AuthFAIL` | трей → GUI | нет. GUI записывает ошибку в журнал. |

### Presentation

| Тип | Направление | Данные |
|---|---|---|
| `ShowWindow` | трей → GUI | `windowName` и необязательные ключи окна, например `page`, `id`, `isUpdateRequested`, `action`, `helpUrl` |

### CONPTY

Процессы компонентов. `componentId` — id компонента, например `CSZTBN012`.

| Тип | Направление | Данные | Действие |
|---|---|---|---|
| `StartProcessId` | GUI → трей | `componentId`, `exePath`, `args` | Запускает компонент через ConPTY. |
| `StopProcessId` | GUI → трей | `componentId` | Останавливает компонент. |
| `RestartProcessId` | GUI → трей | `componentId` | Перезапускает компонент. |
| `StopService` | GUI → трей | нет | Останавливает компоненты WinDivert, затем останавливает и удаляет службу `WinDivert`. |
| `GetProcessIdFullOutput` | GUI → трей | `componentId` | Трей отправляет `ProcessIdFullOutput` для задачи `componentId`. Если `componentId` пуст, трей отправляет его для всех задач. |
| `GetAllProcessStates` | GUI → трей | нет | Трей отправляет состояние и имя процесса всех задач. |
| `ProcessIdStartupArgsChanged` | GUI → трей | `componentId` | При следующем запуске трей запросит у GUI новую строку запуска. |
| `CaptureHelpOutput` | GUI → трей | `componentId`, `requestId`, `exePath` (`PipePayloadCodec`) | Запускает `<exe> --help` с тайм-аутом 10 секунд. |
| `GetProcessIdState` | GUI → трей | `componentId` | Трей отправляет состояние и имя процесса задачи `componentId`. Если `componentId` пуст, трей отправляет их для всех задач. |
| `GetStartupString` | трей → GUI | `componentId` | GUI запускает задачу. |
| `GetAllStartupStrings` | трей → GUI | `componentId` (пустой) | GUI запускает все компоненты автозапуска. |
| `CleanOutputForId` | трей → GUI | `componentId` | GUI очищает вывод. |
| `MarkProcessIdAsStarted` | трей → GUI | `componentId` | |
| `MarkProcessIdAsStopped` | трей → GUI | `componentId`; при ошибке также `errorHappens`, `errorMessage`, `errorObject`, `stateSnapshot` | При `stateSnapshot=true` GUI не открывает окно ошибки. |
| `ChangeProcessIdExecutable` | трей → GUI | `componentId`, `processName` | |
| `ProcessIdNewOutput` | трей → GUI | `componentId`, `output` | |
| `ProcessIdFullOutput` | трей → GUI | `componentId`, `output` | |
| `HelpOutputChunk` | трей → GUI | `requestId`, `chunkIndex`, `output` (`PipePayloadCodec`) | Размер фрагмента — 12 КиБ UTF-8. |
| `HelpOutputCompleted` | трей → GUI | `requestId`, `totalChunks`, `exitCode`, `timedOut`, `error` (`PipePayloadCodec`) | GUI проверяет, что пришли все фрагменты. |

### GoodCheck

| Тип | Направление | Данные |
|---|---|---|
| `Start` | GUI → трей | `operationId`, `exeFileName`, `args` |
| `Stop` | GUI → трей | нет |
| `Running` | трей → GUI | `operationId`, `error` |
| `Died` | трей → GUI | `operationId`, `error` |
| `DiedViaError` | трей → GUI | `operationId`, `error` |

GUI читает `operationId` как целое число.

### Utils

| Тип | Направление | Данные |
|---|---|---|
| `GrantAccessRequest` | GUI → трей | `target`: одно именованное значение `StoreAccessTargetIds` |
| `GrantAccessResponse` | трей → GUI | `result`: `True` или `False` |

Цели доступа указывают Store приложения или профиля пользователя рабочего стола и одну из папок `Store`, `Items`, `LocalCache` или `RepoCache`. Трей не принимает путь для этой операции.

### Settings

| Тип | Направление | Данные |
|---|---|---|
| `AddToAutorun` | GUI → трей | нет |
| `RemoveFromAutorun` | GUI → трей | нет |
| `ReloadSettings` | GUI → трей | нет |
| `ComponentSetupFinished` | GUI → трей | `componentId` |
| `ComponentSetupNotFinished` | GUI → трей | `componentId` |
| `ComponentNotInstalled` | GUI → трей | `componentId`. Трей останавливает и удаляет задачу. |
| `AutorunFalse` | трей → GUI | нет. GUI устанавливает `SYSTEM/autorun` в `false`. |

### Update

| Тип | Направление | Данные |
|---|---|---|
| `BeginApplicationUpdate` | GUI → трей | `filePath`: пакет обновления (`.msi` или ZIP) |
| `UpdatesAreAvailable` | GUI → трей | нет. Трей показывает уведомление. |
| `CheckForUpdates` | трей → GUI | нет |

### MSIInstallation

| Тип | Направление | Данные |
|---|---|---|
| `Begin` | GUI → трей | `operationId`, `fileName` |
| `Kill` | GUI → трей | `operationId` |
| `SetOperationStatus` | трей → GUI | `operationId`, `state`: имя из `MsiState` |
| `RemoveOperationId` | трей → GUI | `operationId`, `state` (пустой) |

Значения `MsiState`: `GettingReady`, `Installing`, `Complete`, `CompleteRestartRequest`, `ExceptionHappens`.
Этот enum есть в `CDPIUI.TrayIcon/Helper/MsiInstallerHelper.cs` и в `CDPIUI.Core/Store/MSI/MsiInstallerService.cs`. Имена должны совпадать.

### Proxy

Все сообщения идут от GUI к трею.

| Тип | Данные |
|---|---|
| `Init` | `componentId`, `proxyFirePath` |
| `Setup` | `componentId`, `proxyType` (`AllSystem` или `ProxiFyre`), `ip`, `port` |
| `Clean` | `componentId` |

### CompatibilityCheck

| Тип | Направление | Данные |
|---|---|---|
| `Begin` | трей → GUI | нет |

### Notifications

Все сообщения идут от GUI к трею. Трей показывает всплывающее уведомление.

| Тип | Данные |
|---|---|
| `ProxySetupRequired` | `componentName` |
| `CompatibilityCheckAssistant` | `componentName` |

### Application

| Тип | Направление | Данные |
|---|---|---|
| `HardRestart` | GUI → трей | нет. Трей закрывает GUI, снова запускает его и завершает работу. |
| `CloseApplicationUI` | трей → GUI | нет. GUI завершает свой процесс. |
| `CloseIdleGuiForUpgrade` | трей → GUI | `deadlineTickCount64` задаёт срок в миллисекундах с момента загрузки Windows. Без срока, по истечении срока или при остатке более 8 секунд запрос отклоняется. После аутентификации GUI запрашивает обычное закрытие, только если открыто одно окно с главной страницей, нет диалогов и всплывающих окон, не идут миграция, операции магазина или проверка GoodCheck. Если GUI занят или закрытие отменено, окно остаётся открытым. |

### ConditionalLaunch

| Тип | Направление | Данные |
|---|---|---|
| `ExecuteAction` | трей → GUI | `operationId`, `actionType` и параметры действия |
| `ActionCompleted` | GUI → трей | `operationId`, `success`, `error` |
| `ReloadTasks` | GUI → трей | `tasksDirectory` |
| `ExecuteTask` | GUI → трей | `taskId` |

Трей ждёт `ActionCompleted` 45 секунд.

<a id="messages-when-the-gui-is-not-connected"></a>
## Сообщения, когда GUI не подключён

Если отправка не удалась, `PipeHelper.TrySendMessage` в трее запускает GUI от имени пользователя рабочего стола.
Для всех целей сообщение передаётся в аргументе `--direct:<message>`.

- Для фоновых сообщений (`CONPTY`, `ConditionalLaunch`, `CompatibilityCheck` и `Update`) трей также добавляет `--create-no-window`.
- Для `ShowWindow` (`Presentation`) трей не добавляет `--create-no-window`, потому что это сообщение открывает окно.

GUI обрабатывает `--direct:` через `CoreCommandsHandler`, затем через `CommandsHandler.HandleCommand`.
Трей не использует `----ms-protocol:`. GUI обрабатывает `----ms-protocol:` через `CommandUriMapper`, который принимает только публичные маршруты. Поэтому сообщение pipe в `----ms-protocol:`, например `ShowWindow`, не действует.

## Добавление сообщения

1. Добавьте значение в конец enum в `Pipe/Models/PipeMessageIds.cs`.
2. Для новой цели добавьте модель в `PipeMessageModels.cs` и ветку `case` в `PipeModelConvertor.ConvertBack`.
3. Добавьте отправитель в `PipeHelper` отправляющей стороны.
4. Добавьте обработчик в `CommandsHandler` (трей) или в `CoreCommandsHandler` / `CDPIUI/Commands/CommandsHandler.cs` (GUI).
5. В трее проверяйте каждый путь от GUI через `TrustedPaths`, прежде чем его использовать.

Тесты: `CDPIUI.Tests/Shared/PipeMessageModelTests.cs`, `StreamStringTests.cs`, `PipePayloadCodecTests.cs`, `PipeSessionFileTests.cs`.
