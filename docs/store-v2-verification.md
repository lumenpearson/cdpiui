# Store v2 Windows verification / Проверка Store v2 на Windows

## English

Use a non-elevated Windows test profile with the test-only public bootstrap root and its separately verified SHA-256. Select the primary and mirror for the same rehearsal release. The rehearsal is tracked in [Store #9](https://github.com/lumenpearson/CDPIUI-Store/issues/9).

Build the Go helper from this revision. The module pins the TUF updater and its dependency checksums.

```powershell
Push-Location tools/store-tuf
$storeTufTool = Join-Path $env:TEMP 'CDPIUI.StoreTuf.exe'
go test -mod=readonly ./...
go build -mod=readonly -trimpath -o $storeTufTool .
Pop-Location
dotnet build CDPIUI/CDPIUI.csproj -c Release -p:Platform=x64 "-p:StoreTufProbeExe=$storeTufTool"
```

In the Windows test build, `CDPIUI.StoreTuf.exe` must be next to `CDPIUI.exe`. Run the latter with the following arguments in a non-elevated Windows session. Both base URLs must end in `/`.

```text
--verify-store-v2 C:\StoreTest\trusted-root.json BOOTSTRAP_SHA256 PRIMARY_BASE MIRROR_BASE
```

The command verifies the catalog and its asset lengths and SHA-256 values without extracting or running payloads. Read `last-run.json` in the matching profile under `%LOCALAPPDATA%\CDPIUI\StoreV2Probe`. It records the verified origin, catalog digest and asset count or a rejection. A rejected candidate keeps any previously accepted diagnostic catalog. The normal Store continues to use its existing source and cache. Acceptance of the diagnostic command does not certify the regular Store installation path.

Exit codes are 0 for successful verification and receipt, 1 for rejection, 2 for invalid arguments or elevation, and 3 when verification succeeded but receipt publication failed. For exit code 3, the previous receipt may be stale.

Use a fresh Windows test profile for each clean-origin check. Swapping the two configured origins within one profile keeps the same trusted metadata, so this also supports warm-cache checks.

To exercise the archive path with the initial ByeDPI selection, use the same test build and bootstrap, then request the package explicitly.

```text
--stage-store-v2 C:\StoreTest\trusted-root.json BOOTSTRAP_SHA256 PRIMARY_BASE MIRROR_BASE CSBIHA024
```

The Store downloader checks the exact length and SHA-256 before extracting those same bytes. It publishes the verified catalog and extracted archive under `Archives` in the test profile only while all signed metadata are still valid. The receipt includes the catalog and asset digests, pinned version, serving origin, expiry, and relative output path. The command keeps any existing output. It does not register or start the component, call the tray, or change the normal Store source. Build the Windows executable and helper from the same commit because the command requires the signed metadata expiry in its helper receipt.

## Русский

Используйте обычный профиль Windows без повышения прав, открытый тестовый корень и отдельно подтверждённый SHA‑256 корня. Возьмите основной и резервный адреса одной репетиции из [Store №9](https://github.com/lumenpearson/CDPIUI-Store/issues/9).

Выполните команды сборки выше. В тестовой сборке рядом с `CDPIUI.exe` должен лежать собранный из этой же версии исходников `CDPIUI.StoreTuf.exe`. Запустите клиент с указанными аргументами и двумя HTTPS-адресами, которые заканчиваются на `/`. Если путь к корню содержит пробелы, заключите его в кавычки.

Команда проверяет подпись каталога, размер и SHA‑256 каждого файла без распаковки и запуска. Результат появится в `last-run.json` в профиле под `%LOCALAPPDATA%\CDPIUI\StoreV2Probe`. При отказе прежний проверенный каталог тестового профиля сохраняется. Обычный Store продолжает использовать прежний источник и кеш. Проверку установки через обычный Store проводят отдельно.

Код выхода 0 означает успех, 1 — отказ проверки, 2 — неверные аргументы или запуск с повышением прав. Код 3 означает, что каталог проверен, но обновить отчёт не удалось. При коде 3 старый отчёт может быть неактуален.

Для проверки каждого адреса с пустым кешем берите отдельный чистый профиль Windows. Перестановка основного адреса и зеркала в одном профиле сохраняет доверенные метаданные. Так можно повторить проверку с уже заполненным кешем.

Чтобы проверить распаковку первого утверждённого пакета ByeDPI, запустите ту же тестовую сборку с аргументами `--stage-store-v2` из примера выше и явно укажите `CSBIHA024`.

Загрузчик Store сверяет размер и SHA‑256 до распаковки тех же байтов. Проверенный каталог и файлы появляются в папке `Archives` тестового профиля, если подписанные метаданные ещё действуют. В отчёт записываются контрольные суммы каталога и пакета, версия, адрес, срок действия подписей и относительный путь к файлам. Прежний результат сохраняется. Команда не регистрирует и не запускает компонент, не обращается к трею и не меняет обычный источник Store. Собирайте Windows-приложение и вспомогательную программу из одного коммита, чтобы программа могла передать срок действия подписанных метаданных.
