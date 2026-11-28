using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DiskPulse;

/// <summary>
/// Общий документ статистики и история сессий. Формат текста и JSON совпадает
/// с прежней версией DiskPulse, поэтому старые сессии остаются читаемыми.
/// </summary>
public static class StatsStore
{
    private const int MaxSessions = 100;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
    };

    private static readonly Dictionary<string, string> Reasons = new()
    {
        ["exit"] = "выход",
        ["autosave"] = "автосохранение",
        ["manual"] = "вручную",
        ["crash"] = "аварийное завершение",
        ["signal"] = "внешний сигнал",
        ["shutdown"] = "завершение Windows",
    };

    public static string ReasonText(string reason) =>
        Reasons.TryGetValue(reason ?? "", out string text) ? text : (reason ?? "");

    public static List<SessionRecord> LoadSessions()
    {
        try
        {
            if (!File.Exists(SettingsStore.SessionsFile)) return new List<SessionRecord>();
            string json = File.ReadAllText(SettingsStore.SessionsFile, Encoding.UTF8);
            var data = JsonSerializer.Deserialize<List<SessionRecord>>(json, JsonOptions);
            return data ?? new List<SessionRecord>();
        }
        catch
        {
            return new List<SessionRecord>();
        }
    }

    public static void AppendSession(SessionRecord record)
    {
        try
        {
            var sessions = LoadSessions();
            sessions.Insert(0, record);
            if (sessions.Count > MaxSessions) sessions.RemoveRange(MaxSessions, sessions.Count - MaxSessions);
            string temp = SettingsStore.SessionsFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(sessions, JsonOptions),
                              new UTF8Encoding(false));
            File.Move(temp, SettingsStore.SessionsFile, true);
        }
        catch
        {
            // История — не повод падать.
        }
    }

    /// <summary>
    /// Сохраняет сессию в текстовый документ и в историю. Возвращает путь к
    /// документу или null, если сохранять нечего.
    /// </summary>
    public static string Save(string reason, DateTime sessionStart,
                              Dictionary<string, SessionStat> stats,
                              List<FileRow> writeLog,
                              Dictionary<string, List<PlaceRow>> places,
                              string drive,
                              SessionTotals totals = null)
    {
        var apps = stats
            .Where(kv => kv.Value.Written != 0 || kv.Value.Read != 0)
            .OrderByDescending(kv => kv.Value.Written)
            .ToList();
        if (apps.Count == 0) return null;

        DateTime saved = DateTime.Now;
        double minutes = Math.Max(0, (saved - sessionStart).TotalMinutes);
        // Итоги берём из того же источника, что и карточки «Записи»:
        // таблица показывает только топ файлов, а суммы — весь журнал.
        long totalWritten = totals?.Written ?? apps.Sum(kv => kv.Value.Written);
        long totalRead = totals?.Read ?? apps.Sum(kv => kv.Value.Read);

        var lines = new List<string>
        {
            $"Сессия DiskPulse: {sessionStart:dd.MM.yyyy HH:mm:ss} — " +
            $"{saved:dd.MM.yyyy HH:mm:ss}  (длительность {minutes:0} мин, " +
            $"причина сохранения: {ReasonText(reason)})"
        };

        string[] headers = { "Программа", "Записано", "Прочитано", "Путь" };
        var rows = apps.Select(kv => new[]
        {
            kv.Key,
            Format.Bytes(kv.Value.Written),
            Format.Bytes(kv.Value.Read),
            string.IsNullOrEmpty(kv.Value.Exe) ? "—" : kv.Value.Exe,
        }).ToList();
        rows.Add(new[] { "ИТОГО", Format.Bytes(totalWritten), Format.Bytes(totalRead), "" });

        int[] widths = new int[headers.Length];
        for (int i = 0; i < headers.Length; i++)
            widths[i] = Math.Max(headers[i].Length, rows.Max(r => r[i].Length));

        lines.Add(BoxLine("┌", "┬", "┐", widths));
        lines.Add(BoxRow(headers, widths, new[] { 'l', 'l', 'l', 'l' }));
        lines.Add(BoxLine("├", "┼", "┤", widths));
        foreach (var row in rows.Take(rows.Count - 1))
            lines.Add(BoxRow(row, widths, new[] { 'l', 'r', 'r', 'l' }));
        lines.Add(BoxLine("├", "┼", "┤", widths));
        lines.Add(BoxRow(rows[^1], widths, new[] { 'l', 'r', 'r', 'l' }));
        lines.Add(BoxLine("└", "┴", "┘", widths));
        lines.Add("");

        // Детализация «что куда записало» — топ файлов на выбранном диске.
        var fileItems = writeLog.OrderByDescending(r => r.Written).Take(100).ToList();
        if (fileItems.Count > 0)
        {
            lines.Add($"Запись по файлам (диск {drive}, топ {fileItems.Count}):");
            string[] fileHeaders = { "Программа", "Файл", "Записано", "Прочитано" };
            var fileRows = fileItems.Select(r => new[]
            {
                r.Name, r.Path, Format.Bytes(r.Written), Format.Bytes(r.Read),
            }).ToList();
            int[] fileWidths = new int[fileHeaders.Length];
            for (int i = 0; i < fileHeaders.Length; i++)
                fileWidths[i] = Math.Max(fileHeaders[i].Length, fileRows.Max(r => r[i].Length));

            lines.Add(BoxLine("┌", "┬", "┐", fileWidths));
            lines.Add(BoxRow(fileHeaders, fileWidths, new[] { 'l', 'l', 'r', 'r' }));
            lines.Add(BoxLine("├", "┼", "┤", fileWidths));
            foreach (var row in fileRows)
                lines.Add(BoxRow(row, fileWidths, new[] { 'l', 'l', 'r', 'r' }));
            lines.Add(BoxLine("└", "┴", "┘", fileWidths));
            lines.Add("");
        }

        try
        {
            // utf-8-sig: Блокнот корректно открывает кириллицу и рамки.
            File.AppendAllText(SettingsStore.StatsFile, string.Join("\n", lines) + "\n",
                               new UTF8Encoding(true));
        }
        catch
        {
            return null;
        }

        var record = new SessionRecord
        {
            StartIso = sessionStart.ToString("s"),
            EndIso = saved.ToString("s"),
            DurationSec = (long)(saved - sessionStart).TotalSeconds,
            Reason = ReasonText(reason),
            Drive = drive,
            TotalWritten = totalWritten,
            TotalRead = totalRead,
            Apps = apps.Select(kv => new SessionApp
            {
                Name = kv.Key,
                Written = kv.Value.Written,
                Read = kv.Value.Read,
                Exe = kv.Value.Exe,
                Places = places.TryGetValue(kv.Key, out var list)
                    ? list.Select(p => new SessionPlace
                    {
                        Folder = p.Folder, Written = p.Written, Files = p.Files,
                    }).ToList()
                    : new List<SessionPlace>(),
            }).ToList(),
        };
        AppendSession(record);
        return SettingsStore.StatsFile;
    }

    private static string BoxLine(string left, string middle, string right, int[] widths) =>
        left + string.Join(middle, widths.Select(w => new string('─', w + 2))) + right;

    private static string BoxRow(string[] cells, int[] widths, char[] align)
    {
        var parts = new StringBuilder();
        parts.Append('│');
        for (int i = 0; i < cells.Length; i++)
        {
            string text = cells[i] ?? "";
            if (text.Length > widths[i]) text = text.Substring(0, widths[i]);
            parts.Append(' ');
            parts.Append(align[i] == 'l' ? text.PadRight(widths[i]) : text.PadLeft(widths[i]));
            parts.Append(' ');
            parts.Append('│');
        }
        return parts.ToString();
    }
}
