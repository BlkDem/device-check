using System.Globalization;

namespace DeviceCheck.Agent.UI;

/// <summary>Tray UI texts, RU/EN by the Windows UI language (same rule as the site).</summary>
internal static class Strings
{
    private static readonly bool Ru = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName is "ru" or "uk" or "be" or "kk";

    private static string L(string ru, string en) => Ru ? ru : en;

    public static string Open => L("Открыть Device Check", "Open Device Check");
    public static string Rescan => L("Сканировать заново", "Scan again");
    public static string SaveJson => L("Сохранить отчёт JSON…", "Save JSON report…");
    public static string CopyJson => L("Копировать JSON", "Copy JSON");
    public static string Exit => L("Выход", "Exit");
    public static string Scanning => L("Сканирование…", "Scanning…");
    public static string ScanningStep(int done, int total) => L($"Сканирование… {done}/{total}", $"Scanning… {done}/{total}");
    public static string NoReport => L("Отчёта пока нет", "No report yet");
    public static string ReportAt(DateTimeOffset t, int ok, int total) =>
        L($"Отчёт {t.ToLocalTime():HH:mm} · категорий {ok}/{total}", $"Report {t.ToLocalTime():HH:mm} · {ok}/{total} categories");
    public static string ScanFailed => L("Сканирование не удалось", "Scan failed");
    public static string Copied => L("JSON скопирован в буфер обмена", "JSON copied to the clipboard");
    public static string Saved(string path) => L($"Сохранено: {path}", $"Saved: {path}");
    public static string RunningInTray => L("Агент работает в области уведомлений. Меню — правой кнопкой по значку.",
        "The agent is running in the notification area. Right-click the icon for the menu.");
    public static string ApiFailed(string msg) => L($"Локальный API не запущен: {msg}. Сайт не сможет получить отчёт.",
        $"Local API did not start: {msg}. The site cannot fetch the report.");
    public static string SaveFilter => L("Отчёт Device Check (*.json)|*.json", "Device Check report (*.json)|*.json");
    public static string UpdateTo(string v) => L($"Обновить до версии {v}", $"Update to version {v}");
    public static string DownloadUpdate(string v) => L($"Скачать версию {v}…", $"Download version {v}…");
    public static string UpdateAvailable(string v) => L($"Доступна версия {v}. Обновление — в меню значка.", $"Version {v} is available. Update from the icon menu.");
    public static string UpdateAvailablePortable(string v) => L($"Доступна версия {v}. Скачать — в меню значка.", $"Version {v} is available. Download it from the icon menu.");
    public static string UpToDate(string v) => L($"Установлена последняя версия ({v})", $"You have the latest version ({v})");
    public static string Updating => L("Загрузка обновления…", "Downloading the update…");
    public static string UpdateFailed(string msg) => L($"Обновление не удалось: {msg}", $"Update failed: {msg}");
    public static string StopCpuTest => L("Остановить тест процессора", "Stop the CPU test");
    public static string CpuTestRunning => L("идёт тест процессора", "CPU test running");
    public static string StopDiskTest => L("Остановить тест накопителя", "Stop the drive test");
    public static string DiskTestRunning => L("идёт тест накопителя", "drive test running");
    public static string HealthTitle => L("Device Check: нужно внимание", "Device Check: attention needed");
    public static string MoreAlerts(int n) => L($"И ещё предупреждений: {n}. Подробности — на дашборде.", $"{n} more alert(s). Details on the dashboard.");

    private static string Num(double? v) => v is { } x ? Math.Round(x, 1).ToString(CultureInfo.CurrentCulture) : "?";

    /// <summary>One-line text of a Health Engine alert for the tray. The dashboard has the full explanation.</summary>
    public static string Alert(Monitoring.Core.HealthAlert a, string? subject)
    {
        var who = subject ?? L("Диск", "Drive");
        return a.Type switch
        {
            "smart_critical" => L($"{who}: диск сообщает о неисправности. Сохраните важные данные.", $"{who}: the drive reports a failure. Back up important data."),
            "smart_warning" => L($"{who}: признаки деградации по SMART. Сохраните важные данные.", $"{who}: SMART shows signs of degradation. Back up important data."),
            "media_errors" => L($"{who}: ошибки носителя ({Num(a.Value)}). Сохраните важные данные.", $"{who}: media errors ({Num(a.Value)}). Back up important data."),
            "ssd_wear" => L($"{who}: ресурс записи израсходован на {Num(a.Value)}%.", $"{who}: {Num(a.Value)}% of the rated write endurance used."),
            "interface_errors" => L($"{who}: ошибки передачи данных ({Num(a.Value)}). Проверьте кабель.", $"{who}: data transfer errors ({Num(a.Value)}). Check the cable."),
            "high_temperature" => L($"{who}: температура {Num(a.Value)} °C.", $"{who}: temperature {Num(a.Value)} °C."),
            "critical_disk_space" or "low_disk_space" => L($"На диске {subject ?? "?"} почти нет места: свободно {Num(a.Value)}%.", $"Drive {subject ?? "?"} is almost full: {Num(a.Value)}% free."),
            "battery_wear" => L($"Аккумулятор изношен: осталось {Num(a.Value)}% от паспортной ёмкости.", $"Battery is worn: {Num(a.Value)}% of the design capacity left."),
            _ => L($"{who}: {a.Type}", $"{who}: {a.Type}"),
        };
    }

    public static string SaveFailed(string msg) => L($"Не удалось сохранить: {msg}", $"Could not save: {msg}");
}
