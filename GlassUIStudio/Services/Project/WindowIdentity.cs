using System.Text;

namespace GlassUIStudio.Services.Project;

// Stable window identity for project folders and trace binding. HWNDs die with
// the target process, so a node is addressed by its normalized class plus the
// ordinal among same-class siblings: "Notepad#1/Edit#1". Pure functions, no
// Win32 calls: live code resolves class names first (WindowProbe.ClassNameOf),
// offline code reads them from tree.json.
public static class WindowIdentity
{
    // Зеркало WndCompat::NormalizeWindowClass
    // (WndCompat/Tracker/WindowClassUtils.cpp; работает со строкой, а не с HWND).
    // Расхождение с нативной версией — ошибка: пути в проекте должны совпадать
    // с классификацией платформы.
    public static string NormalizeClass(string? className)
    {
        if (string.IsNullOrEmpty(className))
            return "";
        const string WinFormsPrefix = "WindowsForms10.";
        // WindowsForms10.<RealClass>.<version>.<app>... -> ".<RealClass>".
        // Без второй точки — провалиться дальше, как в C++ (вернуть как есть).
        if (className.StartsWith(WinFormsPrefix, StringComparison.Ordinal))
        {
            var dot = className.IndexOf('.', WinFormsPrefix.Length);
            if (dot >= 0)
                return "." + className.Substring(WinFormsPrefix.Length, dot - WinFormsPrefix.Length);
        }
        if (className.StartsWith("HwndWrapper", StringComparison.Ordinal))
            return "WPF_HwndWrapper";
        if (className.Equals("ApplicationFrameWindow", StringComparison.Ordinal))
            return "WinUI_Frame";
        return className;
    }

    // Сегмент папки: санитизация под файловую систему. '#' тоже заменяется,
    // чтобы TryParseSegment был однозначным (классы с '#' исчезающе редки).
    // Точное совпадение с зарезервированными именами (CON, PRN, ...) невозможно:
    // суффикс #index добавляется всегда.
    public static string SanitizeSegment(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
            builder.Append(c is '"' or '#' or '<' or '>' or '|' or ':' or '*' or '?' or '/' or '\\' || c < (char)0x20 ? '_' : c);
        var result = builder.ToString().Trim().TrimEnd('.', ' ');
        if (result.Length == 0)
            return "node";
        if (result.Length > 64)
        {
            result = result[..64].TrimEnd('.', ' ');
            if (result.Length == 0)
                return "node";
        }
        return result;
    }

    // "Notepad" + 1 -> "Notepad#1". Индекс 1-based: читается человеком.
    public static string FolderSegment(string normalizedClass, int siblingIndex) =>
        SanitizeSegment(normalizedClass) + "#" + Math.Max(1, siblingIndex);

    // Порядковые номера среди сиблингов с тем же нормализованным классом.
    // Порядок — порядок перечисления детей у родителя (BuildTree).
    public static int[] AssignSiblingIndexes(IReadOnlyList<string> normalizedClasses)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var result = new int[normalizedClasses.Count];
        for (var i = 0; i < result.Length; i++)
        {
            var key = normalizedClasses[i] ?? "";
            counts.TryGetValue(key, out var n);
            result[i] = n + 1;
            counts[key] = n + 1;
        }
        return result;
    }

    public static string JoinPath(IEnumerable<string> segments) =>
        string.Join('/', segments);

    public static string[] SplitPath(string path) =>
        path.Split('/', StringSplitOptions.RemoveEmptyEntries);

    // "Edit#12" -> ("Edit", 12). Нужен только для валидации/диагностики:
    // пути сверяются генерацией сегментов, а не разбором.
    public static bool TryParseSegment(string segment, out string className, out int index)
    {
        className = "";
        index = 0;
        var hash = segment.LastIndexOf('#');
        if (hash <= 0 || hash == segment.Length - 1)
            return false;
        if (!int.TryParse(segment[(hash + 1)..], out index) || index < 1)
            return false;
        className = segment[..hash];
        return true;
    }
}
