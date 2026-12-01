using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;

namespace GlassSettings.Services;

/// <summary>
/// Диагностика «материала не видно»: контраст обоев рабочего стола.
/// <para>
/// Размытие (blur/acrylic) — это свёртка фона. Если за окном ровная заливка (однотонные обои,
/// сплошной цвет, «залипшее» слайд-шоу), свёртка не меняет ни один пиксель: материал
/// <b>физически неотличим</b> от фона, и окно выглядит «просто плотным» при полностью исправном
/// accent policy. В тёмной теме картинку создаёт тинт (<c>#2B2B2B</c> с альфой) — поэтому кажется,
/// что материал есть; в светлой белый тинт поверх белых обоев не даёт вообще никакой разницы.
/// </para>
/// <para>
/// Поэтому здесь считается разброс яркости по уменьшенной копии обоев: <c>contrast</c> — разница
/// между 90-м и 10-м процентилем (0-255). Пороги: &lt; 8 — размытие неразличимо (ровный фон),
/// 8-25 — слабо, &gt; 25 — размытие должно быть видно.
/// </para>
/// </summary>
internal static class WallpaperContrastProbe
{
    private const uint SampleWidth = 48;
    private const uint SampleHeight = 27;

    /// <summary>Последний результат; считается один раз за процесс (не на каждом кадре).</summary>
    private static string? _cached;
    private static bool _running;

    /// <summary>
    /// Метка фазы, которой результат будет допечатан, когда измерение закончится: фаза
    /// <c>backdrop:revealed</c> печатается один раз (дедуп в <c>WindowBackdropDiagnostics.Trace</c>),
    /// поэтому «wall=pending» в ней иначе осталось бы навсегда и главный ответ потерялся бы.
    /// </summary>
    private static string _pendingPhase = "wall:measured";

    /// <summary>
    /// Готовая строка для журнала: <c>wall=file contrast=.. levels=.. verdict=..</c>.
    /// </summary>
    /// <param name="phase">
    /// Фаза, которой допечатать результат, когда измерение закончится (см. <see cref="Publish"/>).
    /// </param>
    public static string Describe(string phase = "wall:measured")
    {
        if (!string.IsNullOrEmpty(phase))
            _pendingPhase = phase;

        if (_cached is null)
        {
            if (!_running)
            {
                _running = true;
                _ = Task.Run(MeasureAsync);
            }

            return "wall=pending";
        }

        return _cached;
    }

    public static void Reset()
    {
        _cached = null;
        _running = false;
    }

    /// <summary>Допечатать метку с результатом (один раз — когда измерение готово).</summary>
    private static void Publish()
    {
        if (_cached is null || _cached == "wall=pending")
            return;

        StartupPhaseTrace.Mark($"{_pendingPhase} | {_cached}");
    }

    private static async Task MeasureAsync()
    {
        try
        {
            var path = CurrentWallpaperResolver.TryGetDesktopWallpaperPath();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                // Обоев нет (сплошной цвет/«нет фона») — размывать тоже нечего.
                _cached = "wall=none verdict=flat(no-image)";
                Publish();
                return;
            }

            // Читаем физический путь напрямую: обои могут лежать на UNC-шаре
            // (\\SERVER\...\TranscodedWallpaper), а StorageFile.GetFileFromPathAsync такие пути
            // не открывает. FileStream + AsRandomAccessStream работает в обоих случаях.
            // FileShare.ReadWrite: обои читает и Explorer — монопольный File.OpenRead может упасть.
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var decoder = await BitmapDecoder.CreateAsync(stream.AsRandomAccessStream());

            // Уменьшенная копия: для разброса яркости 48x27 достаточно, decode почти бесплатный.
            var transform = new BitmapTransform
            {
                ScaledWidth = SampleWidth,
                ScaledHeight = SampleHeight,
                InterpolationMode = BitmapInterpolationMode.Fant,
            };

            var data = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Ignore,
                transform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage);

            var pixels = data.DetachPixelData();
            var luma = new List<int>((int)(SampleWidth * SampleHeight));
            for (var i = 0; i + 3 < pixels.Length; i += 4)
            {
                var b = pixels[i];
                var g = pixels[i + 1];
                var r = pixels[i + 2];
                luma.Add((r * 299 + g * 587 + b * 114) / 1000);
            }

            if (luma.Count == 0)
            {
                _cached = "wall=file(no-pixels)";
                Publish();
                return;
            }

            var sorted = new List<int>(luma);
            sorted.Sort();
            var low = sorted[(int)(sorted.Count * 0.10)];
            var high = sorted[(int)(sorted.Count * 0.90)];
            var contrast = high - low;

            // Второй признак «ровного» фона: сколько уровней яркости после сжатия в 16 ступеней.
            // Однотонные обои дают 1-2, фото — почти все 16.
            var levels = new HashSet<int>();
            foreach (var value in luma)
                levels.Add(value / 16);

            var verdict = contrast < 8 ? "flat(blur-invisible)"
                : contrast < 25 ? "low"
                : "varied";

            _cached = $"wall=file contrast={contrast} levels={levels.Count} verdict={verdict}";
            Publish();
        }
        catch (Exception ex)
        {
            _cached = $"wall=err({ex.GetType().Name})";
            Publish();
        }
    }
}
