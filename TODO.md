# TODO

## Агент: текущие тайминги памяти и профили SPD через драйвер

Сейчас `memory.timings.*` и `memory.modules[].spd_profiles` всегда `unavailable` с причиной `driver_required`: Windows не отдаёт их без драйвера ядра. Модель данных (`MemoryTimings`, `SpdProfile`), контракт сайта (`web/lib/types.ts`) и интерфейс (`MemoryTimingsView.vue`, формат `profiles`) уже готовы. Остаётся только заполнить поля.

- [ ] Драйвер: PawnIO (подписан, его использует LibreHardwareMonitor). WinRing0 не брать: он в чёрном списке уязвимых драйверов Microsoft (CVE-2020-14979), Defender его блокирует.
- [ ] Только portable-версия и установщик. MSIX (Microsoft Store) драйверы ставить не может, там поля остаются `driver_required`.
- [ ] Только по явному действию пользователя: «Запустить от администратора» / отдельный пункт меню. Без прав и без драйвера агент работает как сейчас, а принцип «без драйверов по умолчанию» сохраняется.
- [ ] Текущие тайминги из регистров контроллера памяти:
  - [ ] AMD Zen 4 (Phoenix, Raphael): UMC через SMN. Начать отсюда, проверка на Ryzen 7 7840HS.
  - [ ] AMD Zen 2 / Zen 3 / Zen 5.
  - [ ] Intel: MCHBAR, раскладка регистров своя у каждого поколения (Alder/Raptor Lake, Meteor/Arrow Lake…).
  - [ ] Поля: CL, tRCD, tRP, tRAS, tRC, tRFC, tRRD_S/L, tFAW, tWR, tCWL, command rate (1T/2T), соотношение частот контроллера и памяти (Gear / UCLK:MEMCLK). Confidence `exact`, source — конкретный регистр.
- [ ] Профили SPD через SMBus: DDR4 (EE1004), DDR5 (SPD5 hub). Разбор JEDEC, XMP 2.0 / 3.0 и EXPO. После этого `memory.profile` можно уточнить с `detected` до `exact` (какой именно профиль активен).
- [ ] Неподдерживаемая платформа → причина `unsupported_platform`, а не `driver_required`.
- [ ] Тесты на фикстурах дампов регистров и SPD для каждой платформы. Реальное железо пока одно (Zen 4, DDR5 SODIMM).
- [ ] Обновить agent/README.md (таблицы «Что не определяется» и «Права») и страницу `/agent` (FAQ про драйвер и права администратора).
