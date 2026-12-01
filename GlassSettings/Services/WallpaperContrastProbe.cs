using System.Collections.Generic;
using System.IO;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace GlassSettings.Services;

/// <summary>
/// Диагностика «акрила не видно»: контраст обоев рабочего стола.
/// <para>
/// Размытие (blur/acrylic) — это свёртка фона. Если за окном ровная заливка (однотонные обои,
/// сплошной цвет, «залипание» слайдшоу на однотонном кадре), свёртка не меняет ни один пиксель:
/// материал <b>физически неотличим</b> от фона. Окно при этом выглядит «просто плотным», хотя
/// accent policy стоит и DWM его композитит. В тёмной теме картинку «оживляет» тинт
/// (<c>#2B2B2B</c> с альфой) — поэтому кажется, что акрил есть; в светлой белый тинт поверх белых
/// обоев не даёт вообще никакой разницы, и «намёка на акрил нет».
/// </para>
/// <para>
/// Поэтому здесь считается разброс яркости по уменьшенной копии обоев: <c>contrast</c> — разница
/// между 90-м и 10-м процентилем яркости (0-255). Практические пороги: &lt; 8 — размытие
/// неразличимо (ровный фон), 8-25 — слабо, &gt; 25 — размытие должно быть видно.
/// </para>
/// </summary>
internal static class WallpaperContrastProbe
{
    private const int SampleWidth = 48;
    private const int SampleHeight = 27;

    /// <summary>Последний результат; считается один раз при старте (не на каждом кадре).</summary>
    private static string? _cached;
    private static bool _running;

    /// <summary>Готовая строка для журнала: <c>wall=none|contrast=..|verdict=..</c>.</summary>
    public static string Describe()
    {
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

    private static async Task MeasureAsync()
    {
        try
        {
            var path = CurrentWallpaperResolver.TryGetDesktopWallpaperPath();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                _cached = "wall=none";
                return;
            }

            var file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenAsync(FileAccessMode.Read);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            // Уменьшенная копия: для разброса яркости 48x27 достаточно, а decode почти бесплатный.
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
            var luma = new List<int>(SampleWidth * SampleHeight);
            for (var i = 0; i + 3 < pixels.Length; i += 4)
            {
                var b = pixels[i];
                var g = pixels[i + 1];
                var r = pixels[i + 2];
                luma.Add((r * 299 + g * 587 + b * 114) / 1000);
            }

            if (luma.Count == 0)
            {
                _cached = "wall=none(pixels)";
                return;
            }

            luma.Sort();
            var low = luma[(int)(luma.Count * 0.10)];
            var high = luma[(int)(luma.Count * 0.90)];
            var contrast = high - low;

            // Ещё один признак «ровного» фона: сколько уникальных уровней яркости после сжатия
            // в 16 ступеней. Однотонные обои дают 1-2 уровня, фото — почти все 16.
            var levels = new HashSet<int>();
            foreach (var value in luma)
                levels.Add(value / 16);

            var verdict = contrast < 8 ? "flat(blur-invisible)"
                : contrast < 25 ? "low"
                : "varied";

            _cached = $"wall={(File.Exists(path) ? "file" : "none")} contrast={contrast} "
                + $"levels={levels.Count} verdict={verdict}";
        }
        catch (Exception ex)
        {
            _cached = $"wall=err({ex.GetType().Name})";
        }
    }
}
