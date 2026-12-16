# Device Check Agent (Windows)

Портативный сборщик данных об оборудовании для Device Check. Читает конфигурацию ПК через Windows API, WMI/CIM, SMBIOS, DXGI/D3D12 и EDID и формирует отчёт **HardwareReport v1.0** в том же формате, что и сайт ([web/lib/types.ts](../web/lib/types.ts)).

**Статус:** сборщик и JSON (этап 1), трей-приложение с локальным API, интерфейсом служит сайт Device Check. Загрузка отчёта на сервер появится вместе с бэкендом.

- Не требует установки и прав администратора (манифест `asInvoker`).
- В сеть обращается только за проверкой обновлений: раз в сутки GET общедоступного `latest.json` и его подписи, без идентификаторов и данных о компьютере. Отключается настройкой `"check_updates": false` или ключом `--no-update-check`. Отчёты никуда не отправляет, на диски не пишет (кроме JSON по явной команде `--out` и скачанного по кнопке «Обновить» установщика во временной папке), драйверы и службы не ставит, телеметрии нет.
- Серийные номера, имя компьютера, Processor ID, MAC-адреса не собираются. Экспорт дополнительно вычищает такие ключи, даже если сборщик их заполнил.

## Как это работает

1. Пользователь ставит агента из Microsoft Store, установщиком или из ZIP и запускает `DeviceCheck.Agent.exe`. Окна нет: агент прячется в область уведомлений и сразу начинает сканирование.
2. Агент открывает **встроенный дашборд** `http://127.0.0.1:47615/#agent=<порт>&token=<токен>`. Это та же статическая сборка сайта, только раздаёт её сам агент. Страница и API на одном адресе, поэтому:
   - браузер не обращается к localhost с публичного сайта, и Chrome не спрашивает разрешения на доступ к локальной сети;
   - режим «Windows Agent» (7 категорий и здоровье накопителей) работает в любом браузере;
   - повторный скан тоже идёт через агента.

   Токен передаётся во фрагменте `#…` и сразу убирается из адресной строки.
3. Меню трея (правая кнопка):
   - **Открыть Device Check** — то же делают левый клик и повторный запуск EXE;
   - **Обновить до версии X.Y.Z** — появляется, когда вышла новая версия (portable: «Скачать версию X.Y.Z…»);
   - **Сканировать заново**;
   - **Сохранить отчёт JSON…**;
   - **Копировать JSON**;
   - **Выход**.

   В шапке меню — версия, статус последнего скана и краткая сводка (CPU · RAM · GPU).
4. **Выход** закрывает порт и завершает процесс. Агент не ставит службы и автозапуск, после выхода ничего не остаётся.

Одновременно работает только один экземпляр, второй запуск лишь открывает дашборд. Отчёты хранятся только в памяти процесса, на диск они попадают лишь через «Сохранить».

Дашборд встраивается в агента при сборке (`build/publish.ps1` собирает `web/` и кладёт `site.zip` в ресурсы). В сборке разработчика без `site.zip`, а также с `--site <url>` или `"dashboard": "site"` открывается публичный сайт по прежней схеме.

### Настройки (необязательно)

`DeviceCheck.Agent.json` рядом с EXE:

```json
{ "dashboard": "local", "site_url": "https://device-check.umolab.ru", "allowed_origins": [], "port": 47615, "open_site_on_start": true, "check_updates": true, "health_notifications": true }
```

Аргументы командной строки: `--site <url>` (открывать сайт вместо встроенного дашборда), `--port <n>`, `--no-open`, `--no-update-check`, `--no-health-notifications`, `--update` (проверить и сразу установить обновление, без открытия сайта). По умолчанию порт — `47615`. Если он занят, агент берёт случайный свободный, и он попадает в ссылку.

### Локальный API

Модуль `DeviceCheck.Agent.LocalApi` (Kestrel):

| Метод | Путь | Токен | Ответ |
|---|---|---|---|
| GET | `/api/status` | нет | `status` (idle/scanning/ready), версии, `last_scan`, `features`, `update` (найденная новая версия или `null`) |
| GET | `/api/version` | нет | `agent_version`, `schema_version`, `api_version` |
| POST | `/api/scan` | да | запускает скан или присоединяется к идущему → `{ id, created_at }` |
| GET | `/api/report` | да | последний HardwareReport |
| GET | `/api/report/{id}` | да | отчёт текущего запуска по id |
| GET | `/api/storage` | да | StorageHealthReport с оценкой Health Engine (кэш 60 с) |
| GET | `/api/battery` | да | BatteryHealthReport: износ, циклы, заряд (кэш 10 с) |
| POST | `/api/memory/benchmark` | да | запускает тест памяти (≈ 5–10 с) или присоединяется к идущему → MemoryBenchmarkReport |
| POST | `/api/memory/timings` | да | текущие тайминги из контроллера памяти: агент запускает себя с правами администратора (запрос UAC на рабочем столе) → MemoryTimingsResult (`status`: `ok`, `pawnio_not_installed`, `unsupported_platform`, `elevation_cancelled`, `inconsistent`, `failed`) |
| POST | `/api/update/install` | да | скачивает и проверяет обновление, отвечает `{ "status": "installing" }` и перезапускает агента через установщик; ошибки: `409 no_update`, `422 not_installable` / `not_verified`, `502 download_failed` / `hash_mismatch` / `size_mismatch` |
| GET | `/api/memory/benchmark` | да | последний результат теста этого запуска; `404 no_result`, если теста ещё не было |
| GET | `/`, `/agent`, `/_nuxt/…` | нет | встроенный дашборд: только чтение из ZIP в памяти, без доступа к файлам; CSP `default-src 'self'`, `frame-ancestors 'none'` |

Защита:
- сокет слушает только `127.0.0.1`;
- проверяется заголовок `Host` (защита от DNS rebinding);
- `Origin` сверяется с белым списком (встроенный дашборд, сайт), CORS только для него, включая `Access-Control-Allow-Private-Network` для Chrome;
- токен — 256 бит, свой на каждый запуск, сравнивается за постоянное время;
- набор эндпоинтов фиксирован: нет команд и доступа к файлам. Тест памяти нагружает процессор, но работает только со своими буферами в памяти процесса; одновременно идёт не больше одного теста;
- тело запроса ограничено 1 КБ, заголовки — 16 КБ;
- ответы с `Cache-Control: no-store`.

Страница, открытая не по ссылке из трея, токена не знает и отчёт не получит.

### Обновления

Раз в сутки (первый раз — через 5 секунд после запуска) агент скачивает `https://device-check.umolab.ru/downloads/agent/latest.json` и `latest.json.sig`. Запрос анонимный: в `User-Agent` только `DeviceCheckAgent/<версия>`. Найденная версия появляется в меню трея, во всплывающем уведомлении и баннером на дашборде.

| Как установлен | Что происходит |
|---|---|
| установщик (и winget, который ставит тот же установщик) | «Обновить» в трее или на дашборде: агент скачивает установщик во `%TEMP%\DeviceCheckAgentUpdate`, проверяет размер и SHA-256, закрывает порт и mutex, запускает установщик с `/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /RELAUNCH=1` и завершается. Установщик ставит новую версию в ту же папку и запускает её (`/RELAUNCH=1`) |
| portable ZIP | только ссылка на страницу скачивания: заменять свои файлы на ходу ненадёжно |
| Microsoft Store | проверки нет совсем, обновляет Store |

Защита от подмены. Хэш файла из того же `latest.json` защищает только от битой загрузки. Поэтому сам `latest.json` подписан ECDSA P-256 (SHA-256, подпись r‖s в base64 в `latest.json.sig`) ключом из секрета GitHub `MANIFEST_SIGNING_KEY`. Публичный ключ зашит в агента (`build/manifest-public-key.txt`, встраивается ресурсом). Агент устанавливает обновление, только если подпись сходится, имя установщика имеет вид `device-check-agent-<версия>-setup.exe`, файл лежит на том же сервере, что и манифест, а размер и SHA-256 совпадают с подписанными. Взломанный сервер загрузок может лишь не показать обновление, но не может подсунуть чужой файл. Без валидной подписи агент только сообщает о новой версии и ведёт на страницу скачивания.

Подписывает релиз `build/ManifestSign.cs` (`publish.ps1 -SignManifest`). Сразу после подписи он проверяет её публичным ключом агента, так что релиз с неподходящим ключом не соберётся. Смена ключа: в `manifest-public-key.txt` можно держать несколько ключей (по одному в строке), агент примет подпись любым из них. Новый ключ сначала выпускается в агенте, и только потом им начинают подписывать.

Для зеркала или локальной проверки адрес манифеста задаётся в `"update_url"`: https, или http только на 127.0.0.1. Подпись проверяется всё тем же встроенным ключом.

Обновлять сами себя умеют версии начиная с 0.5.0. С 0.4.0 и ниже нужно один раз обновиться вручную.

### Microsoft Store

Store-версия — пакет MSIX, который подписывает Microsoft: SmartScreen его не предупреждает. Сборка и порядок публикации описаны в [msix/README.md](msix/README.md).

### Консольный сборщик

```powershell
DeviceCheck.Agent.Cli.exe                     # сводка в консоли
DeviceCheck.Agent.Cli.exe --out .             # + сохранить device-check-report-YYYY-MM-DD-HH-mm.json
DeviceCheck.Agent.Cli.exe --json --quiet      # JSON в stdout
DeviceCheck.Agent.Cli.exe --timeout 30        # таймаут на категорию, с (по умолчанию 20)
```

Текущие тайминги (нужны «Запуск от имени администратора» и драйвер PawnIO):

```powershell
DeviceCheck.Agent.Cli.exe memory-timings             # CL-tRCD-tRP-tRAS, command rate, вторичные тайминги
DeviceCheck.Agent.Cli.exe memory-timings --json      # MemoryTimingsResult
DeviceCheck.Agent.Cli.exe memory-timings --dump      # сырые регистры UMC0 по всем P-state, для разбора новых платформ
```

Аккумулятор:

```powershell
DeviceCheck.Agent.Cli.exe battery                    # ёмкость к паспортной, износ, циклы, заряд, статус
DeviceCheck.Agent.Cli.exe battery --json             # BatteryHealthReport
```

Тест памяти:

```powershell
DeviceCheck.Agent.Cli.exe memory-bench               # чтение / запись / копирование / задержка, ≈ 5–10 с
DeviceCheck.Agent.Cli.exe memory-bench --json        # MemoryBenchmarkReport в stdout
DeviceCheck.Agent.Cli.exe memory-bench --out .       # device-check-memory-benchmark-YYYY-MM-DD-HH-mm.json
DeviceCheck.Agent.Cli.exe memory-bench --threads 8 --buffer-mib 512 --seconds 3
```

Коды выхода: `0` — успех, `1` — какой-то сборщик упал или превысил таймаут (отчёт всё равно сформирован), `2` — неверные аргументы, `3` — отчёт не прошёл валидацию, `130` — отмена (Ctrl+C).

## Сборка

Нужен .NET SDK 10.

```powershell
cd agent
dotnet build DeviceCheck.Agent.slnx
dotnet test  tests/DeviceCheck.Agent.Tests
dotnet run --project src/DeviceCheck.Agent.Cli -- --out .

# Portable ZIP (тесты → publish → zip в agent/dist)
powershell -ExecutionPolicy Bypass -File build/publish.ps1                 # win-x64
powershell -ExecutionPolicy Bypass -File build/publish.ps1 -Runtime win-arm64
```

Получаются три архива:

| Архив | Что внутри | Размер | Требования |
|---|---|---|---|
| `device-check-agent-<ver>-win-x64-self-contained.zip` | `DeviceCheck.Agent.exe` (трей) со встроенным .NET | ≈ 56 МБ | ничего |
| `device-check-agent-<ver>-win-x64-framework.zip` | `DeviceCheck.Agent.exe` + `DeviceCheck.Agent.Cli.exe` | ≈ 0,7 МБ | .NET 10 Desktop Runtime + ASP.NET Core Runtime |
| `device-check-agent-cli-<ver>-win-x64-self-contained.zip` | консольный `DeviceCheck.Agent.Cli.exe` | ≈ 31 МБ | ничего |

Trimming и Native AOT выключены: System.Text.Json работает через reflection, WMI — через COM, а WinForms trimming не поддерживает. Иконка генерируется из геометрии логотипа сайта скриптом `build/make-icon.ps1`.

## Структура

```
agent/
├── src/
│   ├── DeviceCheck.Agent.Core         модель HardwareReport и Field<T>, IHardwareCollector, оркестратор,
│   │                                  интерфейсы источников, парсеры SMBIOS/EDID/CIM-дат, справочники
│   ├── DeviceCheck.Agent.Collectors   сборщики: system, cpu, motherboard, memory, gpu, storage, display
│   ├── DeviceCheck.Agent.Windows      реализации источников: WMI (с таймаутами), SMBIOS, CPUID и топология,
│   │                                  DXGI/D3D12, QueryDisplayConfig + EDID, реестр и системные API
│   ├── DeviceCheck.Agent.Monitoring   System Health Monitor: Core / Storage / Smart / Filesystems / Battery / Health (см. ниже)
│   ├── DeviceCheck.Agent.Benchmarks   тест памяти: пропускная способность и задержка (SIMD-ядра .NET, без зависимостей от ОС)
│   ├── DeviceCheck.Agent.Export       сериализация (snake_case, UTF-8 без BOM), очистка идентификаторов, валидатор
│   ├── DeviceCheck.Agent.LocalApi     локальный HTTP API для сайта (Kestrel, только 127.0.0.1)
│   ├── DeviceCheck.Agent.UI           трей-приложение DeviceCheck.Agent.exe (WinForms NotifyIcon), настройки
│   └── DeviceCheck.Agent.Cli          консольный сборщик
├── tests/DeviceCheck.Agent.Tests      xUnit: фикстуры источников, нормализация, сборщики, JSON, контракт, API, настройки
└── build/                             publish.ps1 (portable ZIP), make-icon.ps1
```

Сборщики зависят только от интерфейсов (`IWmiClient`, `ISmbiosSource`, `IProcessorSource`, `IGraphicsSource`, `IDisplaySource`, `IPlatformSource`). Поэтому их можно тестировать на фикстурах без реального железа, а для поддержки другой ОС достаточно новых реализаций источников. Фикстуры есть только в тестах, в реальном сканировании они не используются.

Оркестратор запускает категории параллельно (по умолчанию до 3 одновременно), у каждой свой таймаут. Ошибка или зависание одного сборщика не мешает остальным: он получает статус `partial`, `failed` или `timeout`, а причина попадает в `diagnostics`. WMI-запросы тоже ограничены по времени.

## System Health Monitor — накопители

```powershell
DeviceCheck.Agent.Cli.exe storage                    # сводка в консоли
DeviceCheck.Agent.Cli.exe storage --json             # StorageHealthReport в stdout
DeviceCheck.Agent.Cli.exe storage --out .            # device-check-storage-health-YYYY-MM-DD-HH-mm.json
DeviceCheck.Agent.Cli.exe storage --quick            # только место и температура, без SMART (для частого опроса)
```

Модуль `DeviceCheck.Agent.Monitoring`:

| Папка | Что внутри |
|---|---|
| `Core` | `StorageHealthReport` (те же `Field<T>`, `ScanInfo`, `Limitation`, diagnostics, что у HardwareReport), `IHealthMonitor<T>`, `IStorageHealthCollector`, `IStorageDeviceSource` |
| `Smart` | разбор NVMe Health Log (02h) и Identify Controller, ATA SMART (данные + пороги), каталог атрибутов, маппинг в поля |
| `Storage` | инвентаризация дисков, сборщики `temperature` / `nvme` / `ata_smart` / `reliability`, `StorageHealthMonitor` |
| `Filesystems` | тома и свободное место, привязка томов к физическим дискам |

Низкоуровневые запросы — `DeviceCheck.Agent.Windows/StorageDeviceSource.cs`. Это `IOCTL_STORAGE_QUERY_PROPERTY` на `\\.\PhysicalDriveN`: дескриптор открывается с нулевыми правами доступа, поэтому возможны только запросы, без чтения и записи данных диска.

Источники и права:

| Данные | Источник | Без админа |
|---|---|---|
| диски, модель, шина, тип, объём, статус здоровья Windows | `MSFT_PhysicalDisk`, `MSFT_Disk`, `Win32_DiskDrive` | да |
| NVMe Health Information (износ, резерв, наработка, ошибки, объёмы чтения и записи, температура и сенсоры) | `StorageDeviceProtocolSpecificProperty`, log 02h | да (проверено на Crucial P3 / stornvme) |
| пороги температуры NVMe (WCTEMP / CCTEMP) | Identify Controller | да |
| температура от драйвера (любые диски) | `StorageDeviceTemperatureProperty`, затем `StorageAdapterTemperatureProperty` | да, если драйвер поддерживает |
| SATA SMART: атрибуты, пороги, PredictFailure | `root\wmi MSStorageDriver_ATAPISmartData / FailurePredictThresholds / FailurePredictStatus` | **нет**, нужен администратор |
| счётчики надёжности Windows (износ, ошибки, max температура) | `MSFT_StorageReliabilityCounter` | **нет**, нужен администратор |
| тома, метки, ФС, свободное место, связь с дисками | `MSFT_Volume`, `MSFT_Partition`, `System.IO.DriveInfo` | да |

Правила:
- `Win32_DiskDrive` не считается источником SMART.
- У атрибутов ATA общепринятый смысл получают только те, что одинаковы у всех производителей: 4, 5, 9, 10, 12, 193, 194, 196–199. Значение помечается `detected`. Для остальных (износ SSD, объёмы записи 241/242, …) — raw, normalized и threshold без интерпретации, причина `vendor_specific`. Неизвестные id попадают в отчёт без названия.
- NVMe `Percentage Used` — это доля израсходованного ресурса, а не остаток; может быть больше 100. Объёмы считаются по спецификации: Data Units × 512 000 байт. 128-битные счётчики, не помещающиеся в 64 бита, помечаются `value_out_of_range`, а не обрезаются.
- Пороги температуры в отчёте — только от производителя. Общие ориентиры использует лишь Health Engine (см. ниже), и предупреждение тогда помечается `generic_threshold`.
- Идентификатор диска — хэш его UniqueId или серийного номера. Сам серийный номер в отчёт не попадает.
- Модуль только читает данные: SMART-команды, меняющие состояние, самотесты, запись на диск, очистка и исправление ФС не используются.

Ограничения Windows:
- SATA SMART и счётчики надёжности доступны только администратору.
- USB-мосты обычно не пропускают SMART: причина `usb_bridge_no_passthrough`.
- RAID-контроллеры скрывают физические диски.
- Виртуальные диски SMART не имеют.
- Температура от драйвера поддерживается не везде: на этой машине stornvme отвечает Win32 1117, и температура берётся из NVMe-лога.

## Health Engine: оценка состояния и предупреждения

`Monitoring/Health/HealthEngine.cs` — чистая функция без ввода-вывода: по собранным показателям выставляет статус устройства и список предупреждений (`storage_health.alerts`, `battery_health.alerts`). Каждое правило покрыто тестом.

**Статус диска** (`devices[].health.status`): `healthy` / `good` / `warning` / `critical`. Он зависит только от состояния самого диска:

| Признак | Предупреждение | Статус |
|---|---|---|
| NVMe Critical Warning: резерв ниже порога, надёжность снижена, только чтение | `smart_critical` | critical |
| резерв NVMe ≤ порога производителя | `smart_critical` | critical |
| ATA SMART PredictFailure, Windows: `unhealthy` | `smart_critical` | critical |
| атрибут ATA ≤ порога производителя (pre-failure / old-age) | `smart_critical` / `smart_warning` | critical / warning |
| переназначенные, ожидающие, нечитаемые сектора > 0; Windows: `warning` | `smart_warning` | warning |
| ошибки носителя NVMe > 0 | `media_errors` | warning |
| NVMe Percentage Used ≥ 100 / ≥ 90 / ≥ 50 | `ssd_wear` critical / warning / info | critical / warning / good |
| ошибки CRC (кабель, порт) | `interface_errors` info | good |

Если SMART недоступен (SATA без прав администратора), статус выставляется только по статусу Windows: confidence `approximate`, пометка `os_status_only`. Если не по чему судить — `unavailable` с причиной `no_health_data`, у виртуальных дисков `not_applicable`. Отсутствие SMART никогда не даёт плохого статуса. При быстром опросе (`--quick`) статус не выставляется (`not_evaluated`), а предупреждения о месте и температуре — да.

**Температура** на статус не влияет, это условие работы: предупреждение `high_temperature` warning / critical по порогам производителя (WCTEMP / CCTEMP, `manufacturer_threshold`). Если порогов нет, используется общий ориентир (`generic_threshold`): HDD 55 / 60 °C, SSD 70 / 80 °C. Флаг температуры NVMe без превышения порогов даёт `nvme_temperature_flag`.

**Свободное место** — только для локальных томов с буквой и объёмом от 1 ГиБ. Тома без физического диска (subst, облачные диски вроде Google Drive) не проверяются: их цифры повторяют другой том или квоту. Уровень срабатывает, только если ниже порога и доля, и объём. Поэтому большой диск с 8 % (45 ГБ) свободного места не считается критичным:

| Уровень | Свободно | Предупреждение |
|---|---|---|
| emergency | < 5 % и < 10 ГиБ | `critical_disk_space` |
| critical | < 10 % и < 25 ГиБ | `critical_disk_space` |
| warning | ≤ 20 % и < 50 ГиБ, либо < 5 % при любом объёме | `low_disk_space` |

Те же уровни задают цвет полос на дашборде (`web/lib/storage.ts`).

**Аккумулятор** (`battery_health`). Данные читаются у драйвера батареи (`IOCTL_BATTERY_QUERY_INFORMATION` / `_STATUS`, как в `powercfg /batteryreport`) без прав администратора. WMI `BatteryStaticData` (паспортная ёмкость) без администратора отвечает ошибкой. Поля: паспортная и полная ёмкость (мВт·ч), `capacity_percent` = полная / паспортная, `wear_percent`, циклы (0 означает, что счётчика нет: `not_reported`), заряд, режим питания, мощность, напряжение. Серийный номер не читается. Статус: ≥ 90 % — healthy, ≥ 80 % — good, ≥ 50 % — warning (`battery_wear`), ниже — critical. Если батарея отдаёт ёмкость в условных единицах, мВт·ч не показываются (`relative_capacity_units`), а проценты считаются. На настольном ПК список пуст, ограничение `no_battery`.

**Предупреждение** содержит только коды: `type`, `severity` (`info` / `warning` / `critical` / `emergency`), `reason`, `value` / `threshold` / `unit`, `device_id` / `volume_id`, `source`. Текст на нужном языке строят сайт и трей, поэтому отчёт не зависит от языка.

**Уведомления в трее.** Через 2 минуты после запуска и затем раз в 30 минут агент проверяет накопители (тот же кэш, что у API) и аккумулятор. Всплывающее уведомление показывается только о том, что требует действия: всё уровня critical и emergency и warning о самом диске (`smart_warning`, `media_errors`, `ssd_wear`). Нехватка места и нагрев уровня warning, износ аккумулятора уровня warning остаются на дашборде: постоянные напоминания приучают их не замечать. Каждое предупреждение показывается один раз за сеанс и повторно только при ухудшении. Щелчок по уведомлению открывает вкладку «Здоровье». Отключение: `"health_notifications": false` или `--no-health-notifications`.

## Память: профиль, тайминги, тест пропускной способности

**Профиль** (`memory.profile`, `detected`) определяется без SPD, по Configured Voltage и Configured Memory Speed из SMBIOS:

| Признак | Результат |
|---|---|
| напряжение выше JEDEC (DDR3 1,5 В, DDR4 1,2 В, DDR5 1,1 В; допуск 25 мВ) | `xmp_expo`, `voltage_above_jedec` |
| частота выше старшей ступени JEDEC (DDR3 2133, DDR4 3200, DDR5 8800) | `xmp_expo`, `speed_above_jedec` |
| частота выше паспортной частоты модуля (SMBIOS Speed) | `xmp_expo`, `speed_above_rated` |
| стандартные напряжение и частота | `jedec`, а если модуль рассчитан на большую частоту — пометка `jedec_below_rated` |
| LPDDR | `jedec`, `lpddr_no_oc_profiles` |
| напряжение не сообщается и пределы не превышены | `unavailable`, `voltage_not_reported` |

Отличить XMP от EXPO и распознать XMP-профиль со стандартным напряжением без чтения SPD нельзя: значение `xmp_expo` означает «XMP, EXPO или ручная настройка».

**Паспортные тайминги** (`modules[].part_speed_mts`, `part_timings`, `detected`) берутся из Part Number, если схема кодирования у производителя известна: Corsair, G.Skill, Kingston FURY / HyperX / ValueRAM, Crucial / Crucial Pro / Ballistix, ADATA XPG DDR5, TeamGroup, коды скорости Samsung, SK hynix DDR4 и Micron DDR4. Это рейтинг комплекта, а не текущие настройки. Незнакомый формат даёт `part_number_not_decoded`: похожие строки не угадываются.

**Текущие тайминги** (`memory.timings`: CL, tRCD чтения и записи, tRP, tRAS, command rate, tRC, tRFC, tRRD_S/L, tFAW, tWR, tCWL, tRTP, tREFI, gear-down) ни один системный интерфейс Windows не отдаёт: они хранятся в регистрах контроллера памяти. По умолчанию эти поля `unavailable` с причиной `driver_required`. По кнопке «Прочитать текущие тайминги» на дашборде (или `memory-timings` в консоли) агент читает их через драйвер [PawnIO](https://pawnio.eu/):

- агент драйвер **не ставит** и сам **не работает с правами администратора**. Если PawnIO нет, ответ `pawnio_not_installed` с подсказкой `winget install namazso.PawnIO`; запрос UAC в этом случае не появляется;
- платформа и наличие драйвера проверяются без прав. Если чтение возможно, трей запускает самого себя (`DeviceCheck.Agent.exe --read-memory-timings <файл>`) через UAC. Повышенный процесс только читает регистры, пишет результат лишь в `%TEMP%\DeviceCheckAgent\timings-*.json` (другой путь он отклоняет) и завершается. Результат действует до конца работы агента и подставляется во все отчёты;
- регистры читаются подписанным модулем PawnIO `AMDFamily17` (`ioctl_read_smn`, встроен в агента, LGPL 2.1, см. `third_party/pawnio-modules`) под общим мьютексом `Access_PCI`, как у HWiNFO и LibreHardwareMonitor. Запись не используется;
- поддерживается **AMD Zen 4 с DDR5** (семейство 19h: Raphael, Phoenix). Раскладка UMC взята из открытых материалов сообщества (ZenStates-Core / ZenTimings): канал i — база SMN i × 0x100000, занятость — 0x50DF0 бит 19 и 0x50000/0x50008 бит 0, тайминги — 0x50200–0x50230 и tRFC в 0x50260. Регистры таймингов есть для каждого P-state памяти (шаг 0x100). Регистр активного P-state (0x50D6C) на Phoenix читается как 0xFFFFFFFF, поэтому берётся набор, чья частота (0x50200, биты 15:0) совпадает с частотой из SMBIOS;
- защита от неверных цифр: значения проверяются на правдоподобие, частота контроллера должна совпасть с SMBIOS, а расхождение каналов помечается `channels_differ`. Если проверка не пройдена, возвращается `inconsistent`, и не показывается ничего;
- остальные платформы (Intel, Zen 2/3 с DDR4, Zen 5, LPDDR5) — `unsupported_platform`, см. [TODO.md](../TODO.md).

Проверено на Ryzen 7 7840HS с DDR5-5600: 46-45-45-90 1T, как в AIDA64. Плюс вторичные: tRC 135, tRFC 447 (160 нс), tRRD_S/L 8/14, tFAW 32, tWR 84, tCWL 44.

**Профили SPD** (`modules[].spd_profiles`) — следующий этап: чтение SPD по SMBus. Пока `driver_required`.

**Теоретическая пропускная способность** (`memory.theoretical_bandwidth_bytes_per_sec`, `detected`) = MT/s × ширина шины / 8. Считается, только если режим каналов определён.

**Тест** (`DeviceCheck.Agent.Benchmarks`, отчёт MemoryBenchmarkReport v1.0, все значения `approximate`):

- запись, чтение, копирование: по потоку на каждый логический процессор, у каждого свой буфер, выделенный и впервые затронутый этим же потоком. Общий объём — 1/8 ОЗУ, от 256 МиБ до 1 ГиБ, то есть намного больше кэша. Ядра на AVX2 (SSE2 / NEON как запасной путь); запись и копирование потоковыми (non-temporal) инструкциями. Время прохода засекают сами рабочие потоки, от самого раннего старта до самого позднего финиша: так вытеснение управляющего потока не завышает результат. Сообщается лучший из проходов за ≈ 1,5 с на тест;
- копирование считает прочитанные + записанные байты (как STREAM и AIDA64);
- задержка: один поток идёт по случайной цепочке указателей в буфере 256 МиБ. Порядок случайный внутри окон по 1 МиБ, сами окна тоже перемешаны: это мешает предвыборке и почти не даёт промахов TLB на обычных страницах 4 КБ. Задержка включает трансляцию адресов, поэтому немного выше, чем у тестов с large pages;
- единицы — десятичные байты в секунду (1 ГБ/с = 10⁹ Б/с);
- от батареи добавляется ограничение `on_battery`.

Сравнение с AIDA64 8.50 на той же машине: AMD Ryzen 7 7840HS, DDR5-5600 2 × 32 ГиБ (JEDEC, 46-45-45-90 CR1), от сети. Теоретический максимум — 89,6 ГБ/с.

| | Device Check 0.5.0 | AIDA64 8.50 |
|---|---|---|
| чтение | 55,1 ГБ/с | 57,3 ГБ/с |
| запись | 55,6 ГБ/с | — (скрыто в пробной версии) |
| копирование | 59,2 ГБ/с | — (скрыто в пробной версии) |
| задержка | 118,6 нс | 113,9 нс |

От батареи чтение на этой машине падает примерно до 38,5 ГБ/с, запись до 47 ГБ/с. Чтение упирается в предел уже на 4 потоках: это ограничение платформы в энергосберегающем режиме, поэтому в отчёт добавляется `on_battery`.

AIDA64 показывает те же тайминги 46-45-45-90, что и парт-номер модулей (`CT32G56C46S5`, CL46), а агент определил профиль как JEDEC.

## Правила достоверности

- `exact` — значение прочитано из ОС, прошивки или оборудования.
- `detected` — значение выведено: по справочнику CPUID, из названия, из префикса парт-номера или вычислено (например, частота шины памяти = MT/s / 2).
- `approximate` — значение измерено или усреднено: текущая частота CPU.
- `unavailable` — `value: null` и код причины в `reason`: `not_reported`, `privacy`, `no_reliable_source`, `firmware_placeholder`…

Память:
- скорость указывается в MT/s, тактовая частота вынесена в отдельное производное поле;
- текущая (configured) скорость не смешивается с максимальной (`rated_speed_mts`);
- распаянная память не считается слотами;
- режим каналов определяется только по явным меткам каналов в SMBIOS, иначе ставится `unknown`;
- данные SMBIOS о слотах лежат отдельно, в `memory.smbios_slots`.

CPU: `MaxClockSpeed` из WMI — это номинальная (базовая) частота, а не boost. Поэтому `max_clock_mhz` и `tdp_w` честно помечены как `unavailable`.

## Что не определяется

| Параметр | Причина |
|---|---|
| `cpu.max_clock_mhz`, `cpu.tdp_w` | в Windows нет надёжного источника без драйвера |
| `motherboard.chipset` | определяется только у Intel по имени LPC/eSPI-контроллера; у AMD — `unavailable` |
| `memory.max_speed_mts`, `memory.modules[].model` | прошивка такие данные не отдаёт |
| `memory.timings.*` | без драйвера — `driver_required`; через PawnIO и права администратора читаются на AMD Zen 4 + DDR5 |
| `memory.modules[].spd_profiles` | SPD читается только через драйвер по SMBus: следующий этап (`driver_required`) |
| `gpu[].architecture` | нет системного источника (в браузерном режиме берётся из WebGPU) |
| `storage[].form_factor`, сырые SMART-атрибуты | Storage API не отдаёт форм-фактор; SMART требует прав администратора, а агент показывает только `HealthStatus` |
| слоты памяти | SMBIOS может описывать несуществующие слоты, поэтому значение помечено как `detected` |
| USB / сеть / аудио / PCI | отдельные сборщики, следующий этап |

## Тесты

`dotnet test tests/DeviceCheck.Agent.Tests` — 384 теста:
- нормализация CPU: вендор, бренд, поколение, микроархитектура;
- RAM: DDR3/DDR4/DDR5/LPDDR, MT/s ↔ МГц, слоты, распаянная память, ECC, каналы, смешанные модули, фолбэк SMBIOS → WMI;
- несколько GPU, несколько дисков и мониторов, ошибки и таймауты WMI, зависшие сборщики, отмена;
- JSON: сериализация и десериализация без потерь, валидатор, UTF-8 без BOM, удаление идентификаторов, единицы измерения в именах полей;
- контракт: тест читает `web/lib/types.ts` и проверяет, что в JSON агента есть каждый ключ сайта. Исключение — явный список полей, которые бывают только в браузере;
- переводы: у каждого кода причины, пометки и ограничения из отчёта агента есть перевод в `web/i18n/en.ts` и `ru.ts`;
- память: расшифровка Part Number разных производителей (и отказ угадывать незнакомые форматы), профиль JEDEC / XMP-EXPO, теоретический максимум, тайминги без драйвера помечены `driver_required`;
- тест памяти: все замеры заполнены, JSON проходит валидацию, отмена, запуск без отчёта об оборудовании;
- тайминги: разбор регистров UMC на настоящем дампе Ryzen 7 7840HS (совпадает с AIDA64), выбор P-state, несовпадение с SMBIOS, мусорные регистры, отключённые каналы, расхождение каналов, вспомогательный процесс пишет только в свою папку;
- обновления: сравнение версий, подпись манифеста (подделка, чужой ключ, смена ключа), встроенный ключ совпадает с `build/manifest-public-key.txt`, загрузка с проверкой размера и SHA-256, небезопасные имена установщика, portable и Store, офлайн, настройки `check_updates` / `update_url` / `--update`;
- локальный API: эндпоинты теста памяти и обновления, токен, чужой Origin, DNS rebinding, preflight/PNA, лимит тела запроса, неизвестные пути, занятый порт, освобождение порта при выходе, недоступность из локальной сети, общий скан для одновременных запросов;
- настройки трея: файл, аргументы, битый файл, токен передаётся только во фрагменте ссылки;
- мониторинг накопителей:
  - разбор NVMe-лога (смещения, 128-битные счётчики, Data Units → байты, Percentage Used > 100) и Identify;
  - ATA SMART: пороги, 48-битный raw, пустые и повторяющиеся слоты, интерпретируются только стандартные атрибуты;
  - NVMe, SATA SSD, HDD, USB, виртуальный диск;
  - несколько разделов на одном диске, том на двух дисках, subst;
  - без прав администратора, отказ в доступе к NVMe, битые SMART-данные, недоступный WMI, зависший сборщик, быстрый режим;
  - расчёт свободного места, JSON без серийных номеров, стабильные id;
- Health Engine: статусы по NVMe Critical Warning, резерву, износу, атрибутам ATA, секторам, PredictFailure и статусу Windows; оценка без прав администратора; температура по порогам производителя и общим ориентирам; уровни свободного места (доля и объём); тома без диска и съёмные не проверяются; аккумулятор (износ, условные единицы, нет паспортной ёмкости, нет батареи, сбой источника); уведомления трея (что показывать, один раз, повтор при ухудшении); у каждого кода предупреждения, причины и статуса есть перевод на сайте и текст в трее;

Сквозная проверка: настоящий API агента и сайт в headless Chrome (1366 и 375 px, RU и EN). Режим агента, 7 шагов, повторный скан — без ошибок в консоли, без непереведённых ключей, без горизонтального переполнения.

На реальном железе проверено на одной машине: AMD Ryzen 7 7840HS, DDR5 2 × 32 GiB SODIMM, Radeon 780M, NVMe, встроенная панель BOE 165 Гц, Windows 11. Intel, DDR4, дискретная GPU, две GPU и распаянная RAM пока покрыты только фикстурами.
