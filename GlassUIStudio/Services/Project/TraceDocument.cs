using System.Text;

namespace GlassUIStudio.Services.Project;

// Заголовок сохранённой трассы (JSON-блок файла .trace). Якорь времени
// (CapturedUtc + CaptureTick64) — тот же TraceLogTimeAnchor, что ставится при
// построении вида: без него колонка времени после загрузки поплывёт.
// CallerModuleBase после перезапуска цели протухает и носит
// диагностический характер; разрешённое имя Caller сохраняется как есть.
public sealed class TraceDocumentHeader
{
    public string Format { get; set; } = TraceDocument.FormatName;
    public int Version { get; set; } = TraceDocument.Version;
    // Режим захвата (TraceStimulusMode: 0 Default, 1 Hover, 2 Scroll, 3 Select, 4 Custom).
    public int CaptureMode { get; set; }
    public string CaptureModeName { get; set; } = "";
    public DateTime CapturedUtc { get; set; }
    public long CaptureTick64 { get; set; }
    // Ветка сбора: "probe" (зонд) или "session" (сессия патчей платформы).
    public string Branch { get; set; } = "";
    public string TargetExe { get; set; } = "";
    public string TargetArch { get; set; } = "";
    public int TargetPid { get; set; }
    public long TargetHwnd { get; set; }
    public string TargetClass { get; set; } = "";
    // Формат v2: авторитетная привязка — WindowId карты окон; WindowPath
    // остался отображаемым путём для диагностики (может устареть).
    public string WindowId { get; set; } = "";
    public string WindowPath { get; set; } = "";
    public ulong ProbeApisMask { get; set; }
    public List<string> ProbeApiNames { get; set; } = [];
    public string StudioVersion { get; set; } = "";
    public int WindowsBuild { get; set; }
    public int EntryCount { get; set; }
    public int ThreadCount { get; set; }
}

// Файл .trace: magic + длина JSON-заголовка + заголовок (UTF-8) + тело.
// Тело: таблица строк (Api/Caller/Text/ThemeClass с дедупликацией), затем записи
// фиксированного размера (148 байт, little-endian; v2 — 144, v1 — 120). JSON на 300 тыс. записей
// Custom-трассы весил бы ~120 МБ; бинарное тело — в 4–5 раз меньше и читается
// без построения промежуточного DOM. Экспорт в JSON остаётся через
// TraceJsonExporter по явной команде пользователя.
public static class TraceDocument
{
    public const string FormatName = "GlassStudio.Trace";
    // v3: запись тела 148 байт — к трём строковым индексам добавился класс темы
    // (четвёртый индекс в таблицу строк); v2 (144 байта) — хвост «до вызова», но
    // без класса; v1 (120 байт) — без хвоста вовсе. Обе старые версии читаются,
    // пишется всегда текущая.
    public const int Version = 3;
    public const int LegacyVersion = 1;
    public const int BeforeThemeVersion = 2;

    private const uint Magic = 0x31545347; // "GST1", little-endian
    private const int MaxHeaderBytes = 1024 * 1024;
    private const int MaxEntryCount = 1_000_000;
    private const int MaxStringCount = 500_000;
    private const int MaxStringBytes = 1024 * 1024;
    private const long MaxStringTableBytes = 256L * 1024 * 1024;

    // Порядок полей записи; RecordSize сверяется тестом сборки ниже.
    private const int RecordSize = 148;
    private const int BeforeThemeRecordSize = 144;
    private const int LegacyRecordSize = 120;

    public static bool TrySave(Stream outStream, TraceDocumentHeader header, IReadOnlyList<TraceRawEntry> entries, out string error)
    {
        error = "";
        if (entries.Count > MaxEntryCount)
        {
            error = $"too many entries: {entries.Count}";
            return false;
        }
        // Загруженный v1-заголовок переписывается текущей версией: тело всегда
        // содержит хвост «до вызова», а валидация сохранения требует текущую.
        header.Version = Version;
        if (!ValidateHeader(header, forSave: true, out error))
            return false;
        try
        {
            header.EntryCount = entries.Count;
            var threads = new HashSet<uint>();
            foreach (var e in entries)
                threads.Add(e.ThreadId);
            header.ThreadCount = threads.Count;

            var headerJson = StudioProjectJson.SerializeHeader(header);
            var headerBytes = Encoding.UTF8.GetBytes(headerJson);

            var table = new Dictionary<string, int>(StringComparer.Ordinal);
            int IndexOf(string s)
            {
                if (!table.TryGetValue(s, out var i))
                {
                    i = table.Count;
                    table[s] = i;
                }
                return i;
            }
            var indexes = new int[entries.Count * 4];
            for (var i = 0; i < entries.Count; i++)
            {
                indexes[i * 4] = IndexOf(entries[i].Api ?? "");
                indexes[i * 4 + 1] = IndexOf(entries[i].Caller ?? "");
                indexes[i * 4 + 2] = IndexOf(entries[i].Text ?? "");
                indexes[i * 4 + 3] = IndexOf(entries[i].ThemeClass ?? "");
            }
            if (table.Count > MaxStringCount)
            {
                error = $"too many unique strings: {table.Count}";
                return false;
            }

            using var writer = new BinaryWriter(outStream, Encoding.UTF8, leaveOpen: true);
            writer.Write(Magic);
            writer.Write(headerBytes.Length);
            writer.Write(headerBytes);
            writer.Write(table.Count);
            var ordered = new string[table.Count];
            foreach (var (s, i) in table)
                ordered[i] = s;
            long tableBytes = 0;
            foreach (var s in ordered)
            {
                var bytes = Encoding.UTF8.GetBytes(s);
                if (bytes.Length > MaxStringBytes)
                {
                    error = "string value is too large";
                    return false;
                }
                tableBytes += bytes.Length;
                if (tableBytes > MaxStringTableBytes)
                {
                    error = "string table is too large";
                    return false;
                }
                writer.Write(bytes.Length);
                writer.Write(bytes);
            }
            writer.Write(entries.Count);
            for (var i = 0; i < entries.Count; i++)
                WriteRecord(writer, entries[i], indexes[i * 4], indexes[i * 4 + 1],
                            indexes[i * 4 + 2], indexes[i * 4 + 3]);
            writer.Flush();
            return true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or EncoderFallbackException)
        {
            error = ex.Message;
            return false;
        }
    }

    // Только заголовок без тела: дешёвый подсчёт записей для флайаута узла.
    public static bool TryReadHeader(Stream inStream, out TraceDocumentHeader? header, out string error)
    {
        header = null;
        error = "";
        try
        {
            using var reader = new BinaryReader(inStream, Encoding.UTF8, leaveOpen: true);
            if (!ReadHeaderBytes(reader, out var headerBytes, out error))
                return false;
            var json = Encoding.UTF8.GetString(headerBytes);
            if (!StudioProjectJson.TryParseHeader(json, out header, out error))
                return false;
            if (!ValidateHeader(header!, forSave: false, out error))
            {
                header = null;
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or DecoderFallbackException)
        {
            error = ex.Message;
            header = null;
            return false;
        }
    }

    public static bool TryLoad(Stream inStream, out TraceDocumentHeader? header, out List<TraceRawEntry>? entries, out string error)
    {
        header = null;
        entries = null;
        error = "";
        try
        {
            using var reader = new BinaryReader(inStream, Encoding.UTF8, leaveOpen: true);
            if (!ReadHeaderBytes(reader, out var headerBytes, out error))
                return false;
            if (!StudioProjectJson.TryParseHeader(Encoding.UTF8.GetString(headerBytes), out header, out error))
                return false;
            if (!ValidateHeader(header!, forSave: false, out error))
            {
                header = null;
                return false;
            }
            var stringCount = reader.ReadInt32();
            if (stringCount < 0 || stringCount > MaxStringCount)
            {
                error = $"bad string count: {stringCount}";
                header = null;
                return false;
            }
            var table = new string[stringCount];
            long tableBytes = 0;
            for (var i = 0; i < stringCount; i++)
            {
                var len = reader.ReadInt32();
                if (len < 0 || len > MaxStringBytes)
                {
                    error = $"bad string length at {i}: {len}";
                    header = null;
                    return false;
                }
                tableBytes += len;
                if (tableBytes > MaxStringTableBytes)
                {
                    error = "string table is too large";
                    header = null;
                    return false;
                }
                var stringBytes = reader.ReadBytes(len);
                if (stringBytes.Length != len)
                {
                    error = "unexpected end of file";
                    header = null;
                    return false;
                }
                table[i] = Encoding.UTF8.GetString(stringBytes);
            }
            var entryCount = reader.ReadInt32();
            if (entryCount < 0 || entryCount > MaxEntryCount || entryCount != header!.EntryCount)
            {
                error = $"entry count mismatch: body={entryCount} header={header!.EntryCount}";
                header = null;
                return false;
            }
            // Размер записи разбирается по версии заголовка: v1 (120 байт) не
            // знает хвоста «до вызова», v2 (144) — класса темы; старые файлы
            // остаются читаемыми.
            var recordSize = header!.Version switch
            {
                LegacyVersion => LegacyRecordSize,
                BeforeThemeVersion => BeforeThemeRecordSize,
                _ => RecordSize,
            };
            // Хвоста после записей быть не должно: файл пишется только нами.
            var rest = inStream.CanSeek ? inStream.Length - inStream.Position : -1;
            if (rest >= 0 && rest != (long)entryCount * recordSize)
            {
                error = $"trailing data: {rest} bytes for {entryCount} entries";
                header = null;
                return false;
            }
            entries = new List<TraceRawEntry>(Math.Min(entryCount, 65536));
            for (var i = 0; i < entryCount; i++)
                entries.Add(ReadRecord(reader, table, recordSize));
            return true;
        }
        catch (EndOfStreamException)
        {
            error = "unexpected end of file";
            header = null;
            entries = null;
            return false;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or DecoderFallbackException)
        {
            error = ex.Message;
            header = null;
            entries = null;
            return false;
        }
    }

    private static bool ReadHeaderBytes(BinaryReader reader, out byte[] headerBytes, out string error)
    {
        headerBytes = [];
        error = "";
        try
        {
            if (reader.ReadUInt32() != Magic)
            {
                error = "not a GlassStudio trace file";
                return false;
            }
            var headerLen = reader.ReadInt32();
            if (headerLen <= 0 || headerLen > MaxHeaderBytes)
            {
                error = $"bad header length: {headerLen}";
                return false;
            }
            headerBytes = reader.ReadBytes(headerLen);
            if (headerBytes.Length != headerLen)
            {
                error = "unexpected end of file";
                return false;
            }
            return true;
        }
        catch (EndOfStreamException)
        {
            error = "unexpected end of file";
            return false;
        }
    }

    private static bool ValidateHeader(TraceDocumentHeader header, bool forSave, out string error)
    {
        error = "";
        if (header.Format != FormatName)
        {
            error = "format must be \"" + FormatName + "\"";
            return false;
        }
        // Сохраняем только текущую версию, читаем все: v1 не знает хвоста «до
        // вызова», v2 — класса темы, но оба остаются открываемыми.
        if (header.Version != Version &&
            (forSave || (header.Version != LegacyVersion && header.Version != BeforeThemeVersion)))
        {
            error = $"unsupported trace version: {header.Version}";
            return false;
        }
        if (header.CaptureMode is < 0 or > 4)
        {
            error = $"capture mode out of range: {header.CaptureMode}";
            return false;
        }
        if (!forSave && (header.EntryCount < 0 || header.EntryCount > MaxEntryCount))
        {
            error = $"entry count out of range: {header.EntryCount}";
            return false;
        }
        if (string.IsNullOrEmpty(header.Branch) || string.IsNullOrEmpty(header.TargetExe))
        {
            error = "branch and target exe are required";
            return false;
        }
        return true;
    }

    private static void WriteRecord(BinaryWriter w, TraceRawEntry e, int api, int caller, int text,
        int themeClass)
    {
        w.Write(api);
        w.Write(caller);
        w.Write(text);
        w.Write(themeClass);
        w.Write(e.Left);
        w.Write(e.Top);
        w.Write(e.Right);
        w.Write(e.Bottom);
        w.Write(e.Color);
        w.Write(e.Part);
        w.Write(e.State);
        w.Write(e.CallerModuleBase);
        w.Write(e.CallerOffset);
        w.Write(e.SessionId);
        w.Write(e.HandledByPlatform);
        w.Write(e.SessionFromGetDc);
        w.Write(e.SessionFromCompatDc);
        w.Write(e.Hwnd);
        w.Write(e.Tick64);
        w.Write(e.Hdc);
        w.Write(e.ReturnValue);
        w.Write(e.CallDepth);
        w.Write(e.HasCallDepth);
        w.Write(e.ThreadId);
        w.Write(e.TextLength);
        w.Write(e.RectPointer);
        w.Write(e.ObjectHandle);
        // v2: снимок аргументов «до вызова» (24 байта).
        w.Write(e.Pre0);
        w.Write(e.Pre1);
        w.Write(e.Arg0);
        w.Write(e.PreFlags);
    }

    // Порядок чтения — строго зеркало WriteRecord: сначала табличные индексы,
    // затем числа в том же порядке. ReadBoolean — один байт. recordSize
    // выбирает хвост: v1 обрывается после objectHandle, v2 знает «до вызова».
    private static TraceRawEntry ReadRecord(BinaryReader r, string[] table, int recordSize)
    {
        var hasPreTail = recordSize != LegacyRecordSize;
        var hasThemeClass = recordSize == RecordSize;
        var api = r.ReadInt32();
        var caller = r.ReadInt32();
        var text = r.ReadInt32();
        var themeClass = hasThemeClass ? r.ReadInt32() : 0;
        if ((uint)api >= (uint)table.Length || (uint)caller >= (uint)table.Length || (uint)text >= (uint)table.Length ||
            (hasThemeClass && (uint)themeClass >= (uint)table.Length))
            throw new InvalidDataException("string index out of range");
        var left = r.ReadInt32();
        var top = r.ReadInt32();
        var right = r.ReadInt32();
        var bottom = r.ReadInt32();
        var color = r.ReadUInt32();
        var part = r.ReadInt32();
        var state = r.ReadInt32();
        var callerBase = r.ReadInt64();
        var callerOffset = r.ReadUInt32();
        var sessionId = r.ReadUInt32();
        var handled = r.ReadBoolean();
        var fromGetDc = r.ReadBoolean();
        var fromCompatDc = r.ReadBoolean();
        var hwnd = r.ReadInt64();
        var tick64 = r.ReadInt64();
        var hdc = r.ReadInt64();
        var ret = r.ReadInt64();
        var depth = r.ReadInt32();
        var hasDepth = r.ReadBoolean();
        var tid = r.ReadUInt32();
        var textLen = r.ReadUInt32();
        var rectPtr = r.ReadUInt64();
        var objHandle = r.ReadUInt64();
        // v1-запись заканчивается здесь: хвоста «до вызова» в ней нет.
        var pre0 = 0ul;
        var pre1 = 0ul;
        var arg0 = 0;
        var preFlags = 0u;
        if (hasPreTail)
        {
            pre0 = r.ReadUInt64();
            pre1 = r.ReadUInt64();
            arg0 = r.ReadInt32();
            preFlags = r.ReadUInt32();
        }
        return new TraceRawEntry(
            table[api],
            left, top, right, bottom,
            color, part, state,
            callerBase, callerOffset,
            sessionId, handled, table[caller], fromGetDc, fromCompatDc,
            hwnd, tick64, hdc, ret,
            depth, hasDepth, tid,
            table[text], textLen,
            rectPtr, objHandle,
            pre0, pre1, arg0, preFlags,
            hasThemeClass ? table[themeClass] : "");
    }
}
