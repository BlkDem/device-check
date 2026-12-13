# TODO

## Агент: текущие тайминги памяти и профили SPD через драйвер

Сделано в 0.6.0: тайминги из контроллера памяти через [PawnIO](https://pawnio.eu/) по кнопке на дашборде, с правами администратора через UAC, для AMD Zen 4 + DDR5 (подробности в agent/README.md).

- [x] Драйвер: PawnIO (подписан, его использует LibreHardwareMonitor). WinRing0 не брать: он в чёрном списке уязвимых драйверов Microsoft (CVE-2020-14979), Defender его блокирует.
- [x] Только portable-версия и установщик. В MSIX (Microsoft Store) функция выключена, поля остаются `driver_required`.
- [x] Только по явному действию пользователя: кнопка на дашборде → UAC → короткоживущий вспомогательный процесс. Сам агент работает без прав и драйверов.
- [x] Неподдерживаемая платформа → `unsupported_platform`, без запроса UAC.
- [ ] Текущие тайминги из регистров контроллера памяти:
  - [x] AMD Zen 4 + DDR5 (Raphael, Phoenix): UMC через SMN. Проверено на Ryzen 7 7840HS, совпадает с AIDA64.
  - [ ] AMD Zen 2 / Zen 3 с DDR4: раскладка известна (DDR4-словарь ZenStates-Core), но нужна машина для проверки и формула частоты DDR4.
  - [ ] AMD Zen 5 (семейство 1Ah), LPDDR5 / LPDDR5X (WCK, другие тайминги).
  - [ ] Соотношение UCLK:MEMCLK (сейчас `not_decoded`).
  - [ ] Intel: MCHBAR, раскладка регистров своя у каждого поколения (Alder/Raptor Lake, Meteor/Arrow Lake…). Модуль PawnIO `IntelMCHBAR`.
- [ ] Профили SPD через SMBus: DDR4 (EE1004), DDR5 (SPD5 hub, страницы через MR11). Модули PawnIO `SmbusPIIX4` (AMD) и `SmbusI801` (Intel), мьютекс `Access_SMBUS.HTP.Method`. Разбор JEDEC, XMP 2.0 / 3.0 и EXPO. После этого `memory.profile` можно уточнить с `detected` до `exact`.
- [ ] Тесты на фикстурах дампов регистров и SPD для каждой новой платформы (снимать `memory-timings --dump`).
- [x] Обновить agent/README.md.
